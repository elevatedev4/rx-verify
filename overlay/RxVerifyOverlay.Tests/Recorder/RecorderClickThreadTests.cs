using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RxVerifyOverlay.Recorder;
using Xunit;

namespace RxVerifyOverlay.Tests.Recorder;

/// <summary>The hook only queues; a separate click thread asks "which window is under the point"; the UIA worker never does.</summary>
public class RecorderClickThreadTests
{
    private static RecordingRunner NewRunner(FakeRecorderSource src, FakeHooks hooks, TimeSpan? drain = null) =>
        new(src, hooks, RecFakes.PioneerNames, true, (_, ct) => Task.Delay(Timeout.Infinite, ct), drain);

    [Fact]
    public void TheWindowUnderTheClickIsFoundOnItsOwnThreadAndGivesTheStepItsProcessAndClass()
    {
        var src = new FakeRecorderSource();
        src.Hits[(1, 1)] = new ClickWindow(0x777, RecFakes.PioneerPid, "WindowsForms10.BUTTON.app.0.141b42a_r6_ad1");
        src.GoneWindows.Add(0x777); // by the time the worker looks, it is gone
        src.Hits[(2, 2)] = new ClickWindow(0x778, RecFakes.PioneerPid, "WindowsForms10.BUTTON.app.0.141b42a_r6_ad1");
        src.Targets[(2, 2)] = RecFakes.Target("Button", id: "btnGo", name: "Go");
        var hooks = new FakeHooks();
        var runner = NewRunner(src, hooks);
        runner.Start();

        var hookThread = Environment.CurrentManagedThreadId;
        hooks.Sink!.Post(new RawClick(0, 1, 1, RecMouseButton.Left, 0x999)); // the hook only knew the foreground window
        hooks.Sink.Post(new RawClick(10, 2, 2, RecMouseButton.Right, 0x999));
        var result = runner.Stop()!;

        Assert.Equal(2, result.Steps.Count);
        Assert.Equal("[00:00.0] click left proc=Pioneer win=WindowsForms10.BUTTON.app.0.141b42a_r6_ad1 (target closed)", result.Steps[0].Render(true));
        Assert.Contains("class=WindowsForms10.BUTTON.app.0.141b42a_r6_ad1 id=btnGo", result.Steps[1].Render(true));
        Assert.Equal(2, src.WindowAtCalls);
        Assert.DoesNotContain(hookThread, src.WindowAtThreadIds);          // never inside the hook
        Assert.Empty(src.WindowAtThreadIds.Intersect(src.ThreadIds));      // and not on the UI Automation worker either
    }

    [Fact]
    public void WhenNothingIsFoundUnderThePointTheHooksForegroundWindowIsKept()
    {
        var src = new FakeRecorderSource();
        src.Targets[(3, 3)] = RecFakes.Target("Button", id: "btnGo", name: "Go");
        var hooks = new FakeHooks();
        var runner = NewRunner(src, hooks);
        runner.Start();

        hooks.Sink!.Post(new RawClick(0, 3, 3, RecMouseButton.Left, 0x999));
        var result = runner.Stop()!;

        Assert.Single(result.Steps);
        Assert.Contains("id=btnGo", result.Steps[0].Render(true));
    }

    [Fact]
    public void ClicksKeysAndWindowsKeepTheirOrderThroughTheClickThread()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Button", id: "btnA", name: "A");
        src.Focused = RecFakes.Target("Edit", id: "txtQ");
        src.Windows[0x300] = new RecWindowInfo(RecFakes.PioneerPid, "WindowsForms10.Window.8.app.0.141b42a_r6_ad1", null, false, 7, Array.Empty<int>());
        var hooks = new FakeHooks();
        var runner = NewRunner(src, hooks);
        runner.Start();

        hooks.Sink!.Post(new RawClick(100, 1, 1, RecMouseButton.Right, 0x999));
        hooks.Sink.Post(new RawKey(200, "Enter"));
        hooks.Sink.Post(new RawWindow(300, RecWindowChange.Opened, 0x300));
        hooks.Sink.Post(new RawClick(400, 1, 1, RecMouseButton.Right, 0x999));
        var result = runner.Stop()!;

        var order = result.Steps.Select(s => s.OffsetMs).ToArray();
        Assert.Equal(new long[] { 100, 200, 300, 400 }, order);
    }

    [Fact]
    public void AHungWindowLookupNeverBlocksTheHookAndTheStopKeepsTheCount()
    {
        var src = new FakeRecorderSource();
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        src.OnWindowAt = () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(30)); };
        var hooks = new FakeHooks();
        var runner = NewRunner(src, hooks, TimeSpan.FromMilliseconds(200));
        runner.Start();

        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 5; i++) hooks.Sink!.Post(new RawClick(i, 1, 1, RecMouseButton.Left, 0x999));
        Assert.True(clock.ElapsedMilliseconds < 5000, "Post must return at once even while a window lookup is stuck");
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        var result = runner.Stop();
        release.Set();

        Assert.NotNull(result);
        Assert.True(result!.IncompleteDrain);
        Assert.Empty(result.Steps);
        Assert.Equal(5, result.UnprocessedEvents);
        Assert.False(hooks.Installed);
        Assert.Contains("(5 later events not processed)", string.Join("\n", RecordingMessageBuilder.BodyLines(result, true)));
    }

    // ---- the mouse hook watchdog ----

    [Fact]
    public void AMovingCursorWithASilentHookIsReportedOnceAfterTwoChecks()
    {
        var dog = new RecorderHookWatchdog();

        Assert.False(dog.Check(0, 0, 10));   // baseline
        Assert.False(dog.Check(5, 5, 10));   // moved, hook silent: one strike
        Assert.True(dog.Check(9, 9, 10));    // two in a row
        Assert.False(dog.Check(20, 20, 10)); // only reported once
    }

    [Fact]
    public void ABusyHookOrAnIdleMouseIsNeverReported()
    {
        var dog = new RecorderHookWatchdog();

        Assert.False(dog.Check(0, 0, 0));
        Assert.False(dog.Check(5, 5, 40));   // moved and the hook saw it
        Assert.False(dog.Check(5, 5, 40));   // not moved, nothing seen: just idle
        Assert.False(dog.Check(5, 5, 40));
        Assert.False(dog.Check(9, 9, 80));
        Assert.False(dog.Check(12, 12, 80)); // one silent strike...
        Assert.False(dog.Check(12, 12, 90)); // ...cleared by activity
        Assert.False(dog.Check(15, 15, 90)); // a new single strike is still not enough
    }

    [Fact]
    public void AHookLostEventBecomesOneNoteLine()
    {
        var src = new FakeRecorderSource();
        var rec = new StepRecorder(src, RecFakes.PioneerNames, true);

        rec.Process(new RawHookLost(12345));

        var line = Assert.Single(rec.Finish());
        Assert.Equal("[00:12.3] (mouse hook stopped by Windows at +12s)", line.Render(true));
    }
}
