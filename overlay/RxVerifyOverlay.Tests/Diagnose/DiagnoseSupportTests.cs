using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using RxVerifyOverlay.Diagnose;
using RxVerifyOverlay.Models;
using RxVerifyOverlay.Reporting;
using Xunit;

namespace RxVerifyOverlay.Tests.Diagnose;

/// <summary>Fix round 1: no exception escapes a Diagnose entry point, the hotkey-unavailable wording, and Cancel stopping an in-flight HTTP part. Synthetic data only.</summary>
public class DiagnoseSupportTests
{
    private sealed class BoomException : Exception
    {
        public BoomException(string message) : base(message) { }
    }

    [Fact]
    public async Task AnAsyncFailureIsSwallowedAndReportedAsTheTypeNameOnly()
    {
        var reported = new List<string>();

        await DiagnoseSafe.RunAsync(async () =>
        {
            await Task.Yield();
            throw new BoomException(Fakes.FakeName + " " + Fakes.FakeRx + " " + Fakes.FakePath);
        }, reported.Add);

        var line = Assert.Single(reported);
        Assert.Equal("BoomException", line);
        Fakes.AssertNoLeak(line, "failure line");
    }

    [Fact]
    public async Task AFailureThrownBeforeTheFirstAwaitIsAlsoCaught()
    {
        var reported = new List<string>();

        await DiagnoseSafe.RunAsync(() => throw new InvalidOperationException(Fakes.FakeDob), reported.Add);

        Assert.Equal(new[] { "InvalidOperationException" }, reported);
    }

    [Fact]
    public async Task AFailureInTheFailureReporterDoesNotEscapeEither()
    {
        await DiagnoseSafe.RunAsync(() => throw new BoomException("x"), _ => throw new InvalidOperationException("reporter"));
    }

    [Fact]
    public async Task ASuccessfulStepReportsNothing()
    {
        var reported = new List<string>();
        var ran = false;

        await DiagnoseSafe.RunAsync(() => { ran = true; return Task.CompletedTask; }, reported.Add);

        Assert.True(ran);
        Assert.Empty(reported);
    }

    [Fact]
    public void FailureNameIsTheTypeNameNeverTheMessage()
    {
        var name = DiagnoseText.FailureName(new BoomException(Fakes.FakeName));
        Assert.Equal("BoomException", name);
    }

    [Fact]
    public void TheTooltipSaysWhenCtrlAltDIsUnavailable()
    {
        var unavailable = DiagnoseText.ButtonTooltip(hotkeyRegistered: false);

        Assert.Equal("Ctrl+Alt+D unavailable (another app uses it) — use the Diagnose button", DiagnoseText.HotkeyUnavailable);
        Assert.Contains(DiagnoseText.HotkeyUnavailable, unavailable);
        Assert.DoesNotContain("captures immediately", unavailable);
    }

    [Fact]
    public void TheTooltipMentionsTheHotkeyWhenItIsRegistered()
    {
        var ok = DiagnoseText.ButtonTooltip(hotkeyRegistered: true);

        Assert.Contains("Ctrl+Alt+D captures immediately", ok);
        Assert.DoesNotContain("unavailable", ok);
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        public int Calls;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken); // only the token can end this request
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task CancelStopsAnInFlightPartWithoutARetry()
    {
        var handler = new HangingHandler();
        var submitter = new FeedbackSubmitter(new OverlaySettings { RxVerifyReportKey = "test-key" }, handler, "http://localhost/x");
        var sender = new FeedbackPartSender(submitter, true, "deadbeef");
        var delays = new List<TimeSpan>();
        var session = new DiagnoseSession(new[] { "part a", "part b" }, (t, _) => { delays.Add(t); return Task.CompletedTask; });
        using var cts = new CancellationTokenSource();

        var send = session.SendAsync(sender, null, cts.Token);
        await handler.Started.Task;
        cts.Cancel();
        var result = await send.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.StartsWith("Send stopped: 0 of 2", result);
        Assert.Equal(1, handler.Calls);          // no retry after the cancel
        Assert.Empty(delays);                    // never reached the retry wait
        Assert.Equal(DiagnoseSessionState.Previewing, session.State);
        Assert.Equal(0, session.SentCount);
    }
}
