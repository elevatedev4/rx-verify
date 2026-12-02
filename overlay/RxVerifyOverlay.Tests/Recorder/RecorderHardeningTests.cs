using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RxVerifyOverlay.Recorder;
using Xunit;

namespace RxVerifyOverlay.Tests.Recorder;

/// <summary>Fix round 1: drain timeout keeps the steps, click-time targets, the tightened label rule, a second Start, dropped events.</summary>
public class RecorderHardeningTests
{
    private static StepRecorder New(FakeRecorderSource src, Func<long>? now = null, Func<long, bool>? ignored = null) =>
        new(src, RecFakes.PioneerNames, true, ignored, now);

    private static List<string> Lines(StepRecorder rec) => rec.Finish().Select(s => s.Render(true)).ToList();

    // ---- 3: click-time target ----

    [Fact]
    public void AClickWhoseWindowIsGoneIsMarkedTargetClosedAndNothingIsReadFromTheScreen()
    {
        var src = new FakeRecorderSource();
        src.GoneWindows.Add(0x777);
        src.Targets[(5, 5)] = RecFakes.Target("Button", id: "btnWrong", name: "Wrong"); // what is under the point NOW
        var rec = New(src);

        rec.Process(new RawClick(2000, 5, 5, RecMouseButton.Left, 0x777, RecFakes.PioneerPid, "WindowsForms10.BUTTON.app.0.141b42a_r6_ad1"));

        var line = Assert.Single(Lines(rec));
        Assert.Equal("[00:02.0] click left proc=Pioneer win=WindowsForms10.BUTTON.app.0.141b42a_r6_ad1 (target closed)", line);
        Assert.Equal(0, src.Calls); // no UI Automation read for a window that is gone
        Assert.DoesNotContain("Wrong", line);
        Assert.DoesNotContain("btnWrong", line);
    }

    [Fact]
    public void AClosedWindowOfAnotherAppIsOtherAppActivity()
    {
        var src = new FakeRecorderSource();
        src.GoneWindows.Add(0x778);
        var rec = New(src);

        rec.Process(new RawClick(2000, 5, 5, RecMouseButton.Left, 0x778, RecFakes.OtherPid, "Chrome_WidgetWin_1"));

        Assert.Equal(new[] { "[00:02.0] activity in another app" }, Lines(rec));
    }

    [Fact]
    public void AnotherProcessUnderThePointNowIsMarkedTargetChangedNotDescribed()
    {
        var src = new FakeRecorderSource();
        src.Targets[(5, 5)] = RecFakes.Target("Button", id: "btnNow", name: "Now", pid: RecFakes.SelfPid);
        var rec = New(src);

        rec.Process(new RawClick(2000, 5, 5, RecMouseButton.Left, 0x100, RecFakes.PioneerPid, "WindowsForms10.BUTTON.app.0.141b42a_r6_ad1"));

        var line = Assert.Single(Lines(rec));
        Assert.EndsWith("(target changed)", line);
        Assert.DoesNotContain("btnNow", line);
    }

    [Fact]
    public void AClickHandledMoreThanASecondLateIsMarkedLateAndOnTimeIsNot()
    {
        var src = new FakeRecorderSource();
        src.Targets[(5, 5)] = RecFakes.Target("Button", id: "btnGo", name: "Go");
        long now = 0;
        var rec = New(src, () => now);

        now = 1000;
        rec.Process(new RawClick(0, 5, 5, RecMouseButton.Left)); // exactly 1000 ms behind: still on time
        now = 6001;
        rec.Process(new RawClick(5000, 5, 5, RecMouseButton.Right)); // 1001 ms behind

        var lines = Lines(rec);
        Assert.Equal(2, lines.Count);
        Assert.DoesNotContain("(late)", lines[0]);
        Assert.Contains("(late) label=\"Go\"", lines[1]);
    }

    [Fact]
    public void AClickOnOneOfOurOwnWindowsIsIgnoredWithoutAnyScreenRead()
    {
        var src = new FakeRecorderSource();
        var rec = New(src, ignored: h => h == 0x555);

        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left, 0x555, RecFakes.SelfPid, "HwndWrapper"));

        Assert.Empty(rec.Finish());
        Assert.Equal(0, src.Calls);
    }

    [Fact]
    public void ADoubleClickOnAClosedTargetStillMergesIntoOneStep()
    {
        var src = new FakeRecorderSource();
        src.GoneWindows.Add(0x777);
        var rec = New(src);

        rec.Process(new RawClick(1000, 5, 5, RecMouseButton.Left, 0x777, RecFakes.PioneerPid, "X"));
        rec.Process(new RawClick(1200, 5, 5, RecMouseButton.Left, 0x777, RecFakes.PioneerPid, "X"));

        var line = Assert.Single(Lines(rec));
        Assert.Contains("click double", line);
    }

    // ---- 4: labels only for Pioneer's own controls ----

    [Fact]
    public void ANameInRxVerifyItselfIsHidden()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Button", id: "btnDiag", name: "Diagnose", pid: RecFakes.SelfPid);

        var rec = New(src);
        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));

        var line = Assert.Single(Lines(rec));
        Assert.EndsWith("label=<hidden, 8 chars>", line);
        Assert.DoesNotContain("Diagnose", line);
    }

    [Fact]
    public void ANameInACommonDialogIsHiddenEvenInPioneersProcess()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Button", id: "1", name: "Save", topClass: "#32770");

        var rec = New(src);
        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));

        var line = Assert.Single(Lines(rec));
        Assert.EndsWith("label=<hidden, 4 chars>", line);
    }

    [Fact]
    public void ANameInAFileDialogOfAnotherProcessOwnedByPioneerIsHidden()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Button", id: "1", name: "Save", pid: RecFakes.OtherPid, topClass: "#32770",
            ownerPids: new[] { RecFakes.PioneerPid });

        var rec = New(src);
        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));

        var line = Assert.Single(Lines(rec));
        Assert.EndsWith("label=<hidden, 4 chars>", line);
    }

    [Fact]
    public void APioneerButtonStillKeepsItsName()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Button", id: "btnRun", name: "Run");

        var rec = New(src);
        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));

        Assert.EndsWith("label=\"Run\"", Assert.Single(Lines(rec)));
    }

    [Fact]
    public void TheRuleItselfNeverKeepsAnythingOutsidePioneer()
    {
        Assert.Equal("Run", RecorderLabelRule.Keep(true, true, "Button", Array.Empty<RecAncestor>(), "Run"));
        Assert.Null(RecorderLabelRule.Keep(true, false, "Button", Array.Empty<RecAncestor>(), "Run"));
    }

    [Theory]
    [InlineData("Pane", "grdPatients", null)]
    [InlineData("Pane", null, "WindowsForms10.SysListView32.app.0.141b42a")]
    [InlineData("Group", "dgvOrders", null)]
    [InlineData("Pane", "DGVQueue", null)]
    [InlineData("Pane", "treeNav", null)]
    [InlineData("Custom", "myGrid", null)]
    [InlineData("Pane", null, "DevExpress.XtraGrid.GridControl")]
    [InlineData("Pane", "OrderLIST", null)]
    public void AnAncestorWhoseIdOrClassLooksLikeAGridListOrTreeHidesTheName(string type, string? id, string? cls)
    {
        var ancestors = new[] { RecFakes.Anc("Window", "frmMain"), RecFakes.Anc(type, id, cls) };
        Assert.Null(RecorderLabelRule.Keep(true, true, "Button", ancestors, "Run"));
    }

    [Fact]
    public void AnOrdinaryToolbarAncestorStillAllowsTheName()
    {
        var ancestors = new[] { RecFakes.Anc("ToolBar", "tbMain", "WindowsForms10.ToolStrip"), RecFakes.Anc("Window", "frmMain") };
        Assert.Equal("Run", RecorderLabelRule.Keep(true, true, "Button", ancestors, "Run"));
    }

    [Theory]
    [InlineData("Page ٣٤٥")]            // Arabic-Indic digits
    [InlineData("Rx １２３")]              // full-width digits
    [InlineData("١/٢")]                      // date-like with non-ASCII digits
    public void NonAsciiDigitsCountAsDigits(string name)
    {
        Assert.Null(RecorderLabelRule.Keep(true, true, "Button", Array.Empty<RecAncestor>(), name));
    }

    // ---- 5: scope rule shared with the Windows source ----

    [Fact]
    public void ScopeIsSelfPioneerOwnedByPioneerOrCommonDialogOnly()
    {
        bool Pio(int p) => p == RecFakes.PioneerPid;
        var none = Array.Empty<int>();
        Assert.True(RecorderScope.InScope(RecFakes.SelfPid, none, null, RecFakes.SelfPid, Pio));
        Assert.True(RecorderScope.InScope(RecFakes.PioneerPid, none, "x", RecFakes.SelfPid, Pio));
        Assert.True(RecorderScope.InScope(RecFakes.OtherPid, new[] { RecFakes.PioneerPid }, "x", RecFakes.SelfPid, Pio));
        Assert.True(RecorderScope.InScope(RecFakes.OtherPid, none, "#32770", RecFakes.SelfPid, Pio));
        Assert.False(RecorderScope.InScope(RecFakes.OtherPid, none, "Chrome_WidgetWin_1", RecFakes.SelfPid, Pio));
        Assert.False(RecorderScope.InScope(0, none, null, RecFakes.SelfPid, Pio));
    }

    // ---- 1 and 6: the stop's drain ----

    private sealed class Blocker
    {
        public readonly ManualResetEventSlim Entered = new(false);
        public readonly ManualResetEventSlim Release = new(false);
        private int _calls;

        /// <summary>The first screen read passes; the second blocks until released (a hung app inside UI Automation).</summary>
        public void OnTargetAt()
        {
            if (Interlocked.Increment(ref _calls) == 2)
            {
                Entered.Set();
                Release.Wait(TimeSpan.FromSeconds(30));
            }
        }
    }

    private static (RecordingRunner runner, FakeHooks hooks, Blocker blocker) Hung(TimeSpan drainTimeout)
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Button", id: "btnGo", name: "Go");
        var blocker = new Blocker();
        src.OnTargetAt = blocker.OnTargetAt;
        var hooks = new FakeHooks();
        var runner = new RecordingRunner(src, hooks, RecFakes.PioneerNames, true, (_, ct) => Task.Delay(Timeout.Infinite, ct), drainTimeout);
        return (runner, hooks, blocker);
    }

    [Fact]
    public void ADrainTimeoutKeepsTheStepsAlreadyRecordedAndCountsTheRest()
    {
        var (runner, hooks, blocker) = Hung(TimeSpan.FromMilliseconds(200));
        runner.Start();
        for (var i = 0; i < 4; i++) hooks.Sink!.Post(new RawClick(i * 100L, 1, 1, RecMouseButton.Right));
        Assert.True(blocker.Entered.Wait(TimeSpan.FromSeconds(10)));

        var result = runner.Stop();
        blocker.Release.Set();

        Assert.NotNull(result);
        Assert.True(result!.IncompleteDrain);
        Assert.Single(result.Steps);                  // the first click was finished before the app hung
        Assert.Equal(3, result.UnprocessedEvents);    // the one in flight and the two behind it
        Assert.False(hooks.Installed);

        var body = string.Join("\n", RecordingMessageBuilder.BodyLines(result, true));
        Assert.Contains("(3 later events not processed)", body);
        Assert.DoesNotContain("last steps", body);
        Assert.DoesNotContain("could not be read in time", body);
        var first = RecordingMessageBuilder.BuildParts("b", result, true)[0].Split('\n')[0];
        Assert.EndsWith("— 1 steps", first);
    }

    [Fact]
    public async Task AStoppedRecordingCannotBeStartedAgainWhileItsDrainIsStillRunning()
    {
        var (runner, hooks, blocker) = Hung(TimeSpan.FromSeconds(20));
        runner.Start();
        for (var i = 0; i < 3; i++) hooks.Sink!.Post(new RawClick(i * 100L, 1, 1, RecMouseButton.Right));
        Assert.True(blocker.Entered.Wait(TimeSpan.FromSeconds(10)));

        var stopping = Task.Run(() => runner.Stop(RecorderStopReason.AutoStop));
        SpinWait.SpinUntil(() => runner.IsStopping, TimeSpan.FromSeconds(10));

        Assert.True(runner.IsStopping);
        Assert.False(runner.IsRecording);
        Assert.False(runner.CanStart);
        Assert.Throws<InvalidOperationException>(() => runner.Start());
        Assert.Equal(1, hooks.InstallCalls); // the refused Start installed nothing

        blocker.Release.Set();
        var result = await stopping.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotNull(result);
        Assert.False(result!.IncompleteDrain);
        Assert.False(runner.IsStopping);
        Assert.False(runner.CanStart); // single use: a finished runner never starts again either
    }

    [Fact]
    public void EventsThatDidNotFitTheQueueAreCountedAndTheResultSaysSo()
    {
        var (runner, hooks, blocker) = Hung(TimeSpan.FromMilliseconds(100));
        runner.Start();
        hooks.Sink!.Post(new RawClick(0, 1, 1, RecMouseButton.Left));
        hooks.Sink.Post(new RawClick(1, 1, 1, RecMouseButton.Right)); // the worker blocks inside this one
        Assert.True(blocker.Entered.Wait(TimeSpan.FromSeconds(10)));

        const int capacity = 20000;
        const int extra = 50;
        for (var i = 0; i < capacity + extra; i++) hooks.Sink.Post(new RawKey(2 + i, "Enter"));
        var result = runner.Stop();
        blocker.Release.Set();

        Assert.NotNull(result);
        Assert.Equal(extra, result!.DroppedEvents);
        var body = string.Join("\n", RecordingMessageBuilder.BodyLines(result, true));
        Assert.Contains($"({extra} events dropped)", body);
    }

    [Fact]
    public void ARecordingWithNothingDroppedOrLeftSaysNothingAboutIt()
    {
        var result = new RecordingResult(Array.Empty<RecordedStep>(), DateTime.UtcNow, TimeSpan.FromSeconds(5), true, RecorderStopReason.Manual, false, false);

        var body = string.Join("\n", RecordingMessageBuilder.BodyLines(result, true));

        Assert.DoesNotContain("dropped", body);
        Assert.DoesNotContain("not processed", body);
    }
}
