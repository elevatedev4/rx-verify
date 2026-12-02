using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RxVerifyOverlay.Diagnose;
using RxVerifyOverlay.Recorder;
using Xunit;

namespace RxVerifyOverlay.Tests.Recorder;

/// <summary>The message Send posts: first line, body, no patient-like text, Cancel sends nothing, Diagnose untouched.</summary>
public class RecordingMessageBuilderTests
{
    private const string Build = "Rx Verify build abc1234 2026-12-02 10:00:00 UTC";

    private sealed class FakeSender : IDiagnosePartSender
    {
        public bool IsConfigured => true;
        public List<string> Sent { get; } = new();
        public Task<bool> SendAsync(string message, CancellationToken ct) { Sent.Add(message); return Task.FromResult(true); }
    }

    private static RecordingResult Result(bool names, params RecordedStep[] steps) =>
        new(steps, new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc), TimeSpan.FromSeconds(95), names, RecorderStopReason.Manual, false, false);

    private static RecordedStep Click(long ms, string label, bool kept, bool names) =>
        new(ms, "click left proc=Pioneer win=Frm Button class=C id=btn path=Window", names && kept ? label : null, label.Length);

    [Fact]
    public void FirstLineNamesTheBuildAndTheStepCount()
    {
        var result = Result(true, RecordedStep.Plain(1000, "key Enter proc=Pioneer win=Frm in Edit id=-"), RecordedStep.Plain(2000, "activity in another app"));

        var parts = RecordingMessageBuilder.BuildParts(Build, result, true);

        var single = Assert.Single(parts);
        Assert.Equal($"Recorded steps — {Build} — 2 steps", single.Split('\n')[0]);
        Assert.Contains("[00:01.0] key Enter", single);
        Assert.Contains("[00:02.0] activity in another app", single);
    }

    [Fact]
    public void TheBodyHasNoPieceOfFakePatientText()
    {
        var result = Result(true,
            RecordedStep.Plain(1000, "typed 13 chars into Edit id=<hidden id, 13 chars>"),
            Click(2000, "Print", true, true));

        var body = RecordingMessageBuilder.BodyLines(result, true);

        RecFakes.AssertNoLeak(string.Join("\n", body), "message body");
    }

    [Fact]
    public void SwitchingNamesOffInThePreviewHidesThemAndSwitchingOnShowsThemAgainOnlyIfRecorded()
    {
        var recordedWithNames = Result(true, Click(1000, "Reports", true, true));
        var recordedWithout = Result(false, Click(1000, "Reports", true, false));

        Assert.Contains("label=\"Reports\"", string.Join("\n", RecordingMessageBuilder.BodyLines(recordedWithNames, true)));
        Assert.DoesNotContain("Reports", string.Join("\n", RecordingMessageBuilder.BodyLines(recordedWithNames, false)));
        Assert.Contains("label=<hidden, 7 chars>", string.Join("\n", RecordingMessageBuilder.BodyLines(recordedWithNames, false)));
        Assert.DoesNotContain("Reports", string.Join("\n", RecordingMessageBuilder.BodyLines(recordedWithout, true)));
    }

    [Fact]
    public void ALongRecordingIsSplitIntoNumberedPartsThatEachStartWithTheFirstLine()
    {
        var steps = Enumerable.Range(0, 200).Select(i => RecordedStep.Plain(i * 1000L, "key Enter proc=Pioneer win=WindowsForms10.Window.8.app.0.141b42a_r6_ad1 in Edit id=txtSearch")).ToArray();
        var result = Result(true, steps);

        var parts = RecordingMessageBuilder.BuildParts(Build, result, true);

        Assert.True(parts.Count > 1);
        var first = $"Recorded steps — {Build} — 200 steps";
        Assert.All(parts, p => Assert.Equal(first, p.Split('\n')[0]));
        Assert.All(parts, p => Assert.True(p.Length <= DiagnoseMessageBuilder.MaxMessageChars));
        Assert.Equal($"part 1 of {parts.Count}", parts[0].Split('\n')[1]);
    }

    [Fact]
    public void ThePreviewShowsLineCountAndSizeAndNothingIsSentUntilSend()
    {
        var result = Result(true, RecordedStep.Plain(1000, "key Enter proc=Pioneer win=Frm in Edit id=-"));
        var parts = RecordingMessageBuilder.BuildParts(Build, result, true);
        var sender = new FakeSender();

        var session = new DiagnoseSession(parts);

        Assert.Equal(DiagnoseSessionState.Previewing, session.State);
        Assert.Contains("lines", session.SizeSummary);
        Assert.Contains("characters", session.SizeSummary);
        Assert.StartsWith("Recorded steps — ", session.PreviewText);
        Assert.Empty(sender.Sent);
    }

    [Fact]
    public async Task CancelSendsNothing()
    {
        var result = Result(true, RecordedStep.Plain(1000, "key Enter proc=Pioneer win=Frm in Edit id=-"));
        var session = new DiagnoseSession(RecordingMessageBuilder.BuildParts(Build, result, true));
        var sender = new FakeSender();

        session.Cancel();
        var outcome = await session.SendAsync(sender);

        Assert.Equal(DiagnoseSessionState.Cancelled, session.State);
        Assert.Empty(sender.Sent);
        Assert.Contains("nothing was sent", outcome);
        Assert.Equal("", session.PreviewText);
    }

    [Fact]
    public async Task SendPostsExactlyThePreviewedText()
    {
        var result = Result(true, RecordedStep.Plain(1000, "key Enter proc=Pioneer win=Frm in Edit id=-"));
        var session = new DiagnoseSession(RecordingMessageBuilder.BuildParts(Build, result, true));
        var sender = new FakeSender();

        var previewed = session.PreviewText;
        await session.SendAsync(sender);

        Assert.Equal(new[] { previewed }, sender.Sent);
    }

    [Fact]
    public void DiagnoseFirstLineAndPartsAreUnchanged()
    {
        var body = new List<string> { "line one", "line two" };

        var parts = DiagnoseMessageBuilder.BuildParts(Build, body);

        Assert.Equal($"Diagnose capture — {Build}\nline one\nline two", Assert.Single(parts));
    }

    [Fact]
    public void ARecordingThatHitTheCapOrCouldNotBeFullyReadSaysSo()
    {
        var result = new RecordingResult(Array.Empty<RecordedStep>(), DateTime.UtcNow, TimeSpan.FromMinutes(15), true, RecorderStopReason.AutoStop, true, true);

        var body = string.Join("\n", RecordingMessageBuilder.BodyLines(result, true));

        Assert.Contains("15 minute limit", body);
        Assert.Contains("later steps are not listed", body);
        Assert.DoesNotContain("last steps", body);
        Assert.Contains("every event was processed", body);
    }
}
