using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RxVerifyOverlay.Diagnose;
using RxVerifyOverlay.Models;
using RxVerifyOverlay.Reporting;
using Xunit;

namespace RxVerifyOverlay.Tests.Diagnose;

/// <summary>Preview/Send/Cancel behaviour: nothing is sent without Send; Cancel sends nothing; failures resume. Synthetic data only.</summary>
public class DiagnoseSessionTests
{
    private sealed class FakeSender : IDiagnosePartSender
    {
        public bool IsConfigured { get; set; } = true;
        public List<string> Sent { get; } = new();
        public int FailNext { get; set; }
        public int Attempts { get; private set; }

        public Task<bool> SendAsync(string message, CancellationToken ct)
        {
            Attempts++;
            if (FailNext > 0) { FailNext--; return Task.FromResult(false); }
            Sent.Add(message);
            return Task.FromResult(true);
        }
    }

    private static (Func<TimeSpan, CancellationToken, Task> delay, List<TimeSpan> waits) FakeDelay()
    {
        var waits = new List<TimeSpan>();
        return ((t, _) => { waits.Add(t); return Task.CompletedTask; }, waits);
    }

    private static IReadOnlyList<string> ThreeParts() => new[] { "first\npart 1 of 3\na", "first\npart 2 of 3\nb", "first\npart 3 of 3\nc" };

    [Fact]
    public void CreatingASessionAndShowingThePreviewSendsNothing()
    {
        var sender = new FakeSender();
        var session = new DiagnoseSession(ThreeParts());

        Assert.Equal(DiagnoseSessionState.Previewing, session.State);
        Assert.Equal(0, session.SentCount);
        Assert.Empty(sender.Sent);
        Assert.Equal(0, sender.Attempts);
    }

    [Fact]
    public async Task CancelSendsNothingAndDiscardsTheText()
    {
        var sender = new FakeSender();
        var session = new DiagnoseSession(ThreeParts());

        session.Cancel();
        var result = await session.SendAsync(sender);

        Assert.Equal(DiagnoseSessionState.Cancelled, session.State);
        Assert.Equal(0, sender.Attempts);
        Assert.Empty(sender.Sent);
        Assert.Empty(session.Parts);
        Assert.Equal("", session.PreviewText);
        Assert.Equal("Cancelled - nothing was sent.", result);
    }

    [Fact]
    public async Task SendPostsEveryPartInOrderSpacedForTheRateLimit()
    {
        var sender = new FakeSender();
        var (delay, waits) = FakeDelay();
        var session = new DiagnoseSession(ThreeParts(), delay);
        var progress = new List<string>();

        var result = await session.SendAsync(sender, new Progress<string>(progress.Add));

        Assert.Equal(ThreeParts(), sender.Sent);
        Assert.Equal(new[] { DiagnoseSession.PartSpacing, DiagnoseSession.PartSpacing }, waits);
        Assert.Equal(DiagnoseSessionState.Sent, session.State);
        Assert.Equal("Sent (3 messages).", result);
        Assert.Equal(3, session.SentCount);
    }

    [Fact]
    public async Task ASingleMessageIsReportedAsSent()
    {
        var sender = new FakeSender();
        var session = new DiagnoseSession(new[] { "only" }, FakeDelay().delay);

        Assert.Equal("Sent.", await session.SendAsync(sender));
        Assert.Equal(new[] { "only" }, sender.Sent);
    }

    [Fact]
    public async Task APartThatFailsOnceIsRetriedAfterAWait()
    {
        var sender = new FakeSender { FailNext = 1 };
        var (delay, waits) = FakeDelay();
        var session = new DiagnoseSession(new[] { "only" }, delay);

        var result = await session.SendAsync(sender);

        Assert.Equal("Sent.", result);
        Assert.Equal(new[] { DiagnoseSession.RetryWait }, waits);
        Assert.Equal(2, sender.Attempts);
    }

    [Fact]
    public async Task AFailedSendStopsAndResumesWithoutResendingDeliveredParts()
    {
        var sender = new FakeSender();
        var session = new DiagnoseSession(ThreeParts(), FakeDelay().delay);

        // part 1 ok, part 2 fails twice (attempt + retry)
        sender.FailNext = 0;
        var flaky = new SequenceSender(true, false, false);
        var first = await session.SendAsync(flaky);

        Assert.StartsWith("Not all sent: 1 of 3", first);
        Assert.Equal(DiagnoseSessionState.Previewing, session.State);
        Assert.Equal(1, session.SentCount);

        var second = await session.SendAsync(sender);

        Assert.Equal("Sent (3 messages).", second);
        Assert.Equal(new[] { ThreeParts()[1], ThreeParts()[2] }, sender.Sent); // parts 2 and 3 only
        Assert.Single(flaky.Delivered);
    }

    [Fact]
    public async Task WithoutAReportKeyNothingIsSent()
    {
        var sender = new FakeSender { IsConfigured = false };
        var session = new DiagnoseSession(ThreeParts(), FakeDelay().delay);

        var result = await session.SendAsync(sender);

        Assert.StartsWith("Not sent - no report key", result);
        Assert.Equal(0, sender.Attempts);
        Assert.Equal(DiagnoseSessionState.Previewing, session.State);
    }

    [Fact]
    public async Task CancelAfterSentKeepsTheSentState()
    {
        var session = new DiagnoseSession(new[] { "only" }, FakeDelay().delay);
        await session.SendAsync(new FakeSender());

        session.Cancel();

        Assert.Equal(DiagnoseSessionState.Sent, session.State);
    }

    [Fact]
    public async Task ASecondSendAfterSentDoesNotResend()
    {
        var sender = new FakeSender();
        var session = new DiagnoseSession(new[] { "only" }, FakeDelay().delay);
        await session.SendAsync(sender);

        var again = await session.SendAsync(sender);

        Assert.Equal("Already sent.", again);
        Assert.Single(sender.Sent);
    }

    [Fact]
    public void TheSizeSummaryCountsLinesCharactersAndMessages()
    {
        var one = new DiagnoseSession(new[] { "a\nb\nc" });
        Assert.Equal("3 lines, 5 characters, 1 message", one.SizeSummary);

        var many = new DiagnoseSession(ThreeParts());
        Assert.Equal(3, many.PartCount);
        Assert.Contains("sent as 3 messages", many.SizeSummary);
        Assert.Equal(many.PreviewText.Length, many.CharCount);
    }

    [Fact]
    public async Task TheRealSenderPostsEachPartToHqAsAppRxVerifyWithNothingElse()
    {
        var capture = new DiagnoseCapture(FakeSource.Build(), FakeSource.PioneerNames).Run(default);
        var body = DiagnoseMessageBuilder.BodyLines(new DateTime(2026, 12, 2, 10, 15, 30, DateTimeKind.Utc), "button", capture);
        // Pad so the capture really needs several messages.
        for (var i = 0; i < 400; i++) body.Add("pad " + new string((char)(97 + i % 26), 40));
        var parts = DiagnoseMessageBuilder.BuildParts("RxVerify build deadbeef 2026-12-02T10:15Z", body);
        Assert.True(parts.Count > 1);

        var handler = new RecordingHandler();
        var submitter = new FeedbackSubmitter(new OverlaySettings { RxVerifyReportKey = "test-key" }, handler, "http://localhost/x");
        var sender = new FeedbackPartSender(submitter, hasReportKey: true, commit: "deadbeef");
        var session = new DiagnoseSession(parts, FakeDelay().delay);

        var result = await session.SendAsync(sender);

        Assert.Equal($"Sent ({parts.Count} messages).", result);
        Assert.Equal(parts.Count, handler.Bodies.Count);
        for (var i = 0; i < parts.Count; i++)
        {
            using var doc = JsonDocument.Parse(handler.Bodies[i]);
            Assert.Equal("rx-verify", doc.RootElement.GetProperty("app").GetString());
            Assert.Equal(parts[i], doc.RootElement.GetProperty("message").GetString());
            Assert.Equal("deadbeef", doc.RootElement.GetProperty("commit").GetString());
            // Leak-check only the fields built from the capture. createdAt is the real clock (digits that can
            // coincide with a fake string), so it is only checked to be a valid timestamp.
            foreach (var name in new[] { "message", "app", "commit" })
                Fakes.AssertNoLeak(doc.RootElement.GetProperty(name).ToString(), "HTTP payload " + name);
            Assert.True(DateTime.TryParse(doc.RootElement.GetProperty("createdAt").GetString(), out _));
        }
    }

    [Fact]
    public async Task TheRealSenderSendsNothingWhenCancelled()
    {
        var handler = new RecordingHandler();
        var submitter = new FeedbackSubmitter(new OverlaySettings { RxVerifyReportKey = "test-key" }, handler, "http://localhost/x");
        var sender = new FeedbackPartSender(submitter, true, "deadbeef");
        var session = new DiagnoseSession(ThreeParts(), FakeDelay().delay);

        session.Cancel();
        await session.SendAsync(sender);

        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task TheRealSenderReportsFailureWhenHqRefuses()
    {
        var handler = new RecordingHandler { Status = HttpStatusCode.TooManyRequests };
        var submitter = new FeedbackSubmitter(new OverlaySettings { RxVerifyReportKey = "test-key" }, handler, "http://localhost/x");
        var sender = new FeedbackPartSender(submitter, true, null);
        var session = new DiagnoseSession(new[] { "only" }, FakeDelay().delay);

        var result = await session.SendAsync(sender);

        Assert.StartsWith("Not all sent: 0 of 1", result);
        Assert.Equal(DiagnoseSessionState.Previewing, session.State);
    }

    private sealed class SequenceSender : IDiagnosePartSender
    {
        private readonly Queue<bool> _results;
        public List<string> Delivered { get; } = new();
        public SequenceSender(params bool[] results) { _results = new Queue<bool>(results); }
        public bool IsConfigured => true;
        public Task<bool> SendAsync(string message, CancellationToken ct)
        {
            var ok = _results.Count > 0 && _results.Dequeue();
            if (ok) Delivered.Add(message);
            return Task.FromResult(ok);
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Status == HttpStatusCode.OK && request.Content != null) Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(Status);
        }
    }
}
