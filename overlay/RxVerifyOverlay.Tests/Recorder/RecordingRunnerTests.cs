using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RxVerifyOverlay.Recorder;
using Xunit;

namespace RxVerifyOverlay.Tests.Recorder;

/// <summary>Hook lifetime, the queue/worker split, and the 15 minute auto-stop.</summary>
public class RecordingRunnerTests
{
    private static FakeRecorderSource SourceWithButton()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Button", id: "btnGo", name: "Go");
        return src;
    }

    private static RecordingRunner New(FakeRecorderSource src, IRecorderHooks hooks, bool names = true, Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new(src, hooks, RecFakes.PioneerNames, names, delay ?? ((_, ct) => Task.Delay(Timeout.Infinite, ct)));

    [Fact]
    public void StartInstallsTheHooksAndStopRemovesThemAndReturnsTheSteps()
    {
        var src = SourceWithButton();
        var hooks = new FakeHooks();
        var runner = New(src, hooks);

        runner.Start();
        Assert.True(runner.IsRecording);
        Assert.True(hooks.Installed);

        hooks.Sink!.Post(new RawClick(hooks.Sink.NowMs, 1, 1, RecMouseButton.Left));
        var result = runner.Stop();

        Assert.NotNull(result);
        Assert.False(runner.IsRecording);
        Assert.False(hooks.Installed);
        Assert.Equal(1, hooks.UninstallCalls);
        Assert.Single(result!.Steps);
        Assert.Equal(RecorderStopReason.Manual, result.Reason);
        Assert.False(result.IncompleteDrain);
    }

    [Fact]
    public void StopTwiceUninstallsOnceAndTheSecondStopReturnsNothing()
    {
        var hooks = new FakeHooks();
        var runner = New(SourceWithButton(), hooks);
        runner.Start();

        Assert.NotNull(runner.Stop());
        Assert.Null(runner.Stop());
        Assert.Equal(1, hooks.UninstallCalls);
    }

    [Fact]
    public void ACallbackNeverTouchesTheSourceOnItsOwnThread()
    {
        var src = SourceWithButton();
        var hooks = new FakeHooks();
        var runner = New(src, hooks);
        runner.Start();

        var hookThread = Environment.CurrentManagedThreadId;
        hooks.Sink!.Post(new RawClick(0, 1, 1, RecMouseButton.Left));
        hooks.Sink.Post(new RawTyped(1));
        hooks.Sink.Post(new RawKey(2, "Enter"));
        Assert.NotNull(runner.Stop());

        Assert.True(src.Calls >= 3);
        Assert.DoesNotContain(hookThread, src.ThreadIds); // all UI Automation reads ran on the worker
    }

    [Fact]
    public void AFailedInstallRemovesWhatWasInstalledAndRethrows()
    {
        var hooks = new FakeHooks { ThrowOnInstall = true };
        var runner = New(SourceWithButton(), hooks);

        Assert.Throws<InvalidOperationException>(() => runner.Start());

        Assert.False(hooks.Installed);
        Assert.Equal(1, hooks.UninstallCalls);
        Assert.False(runner.IsRecording);
    }

    [Fact]
    public void ASourceThatThrowsOnEveryEventStillStopsCleanlyAndRemovesTheHooks()
    {
        var src = new FakeRecorderSource { Throw = true };
        var hooks = new FakeHooks();
        var runner = New(src, hooks);
        runner.Start();

        for (var i = 0; i < 20; i++) hooks.Sink!.Post(new RawClick(i, 1, 1, RecMouseButton.Left));
        var result = runner.Stop();

        Assert.NotNull(result);
        Assert.False(hooks.Installed);
        Assert.Equal(1, hooks.UninstallCalls);
    }

    [Fact]
    public void AHookThatThrowsOnUninstallStillLetsStopFinish()
    {
        var hooks = new ThrowingUninstallHooks();
        var runner = New(SourceWithButton(), hooks);
        runner.Start();

        var result = runner.Stop();

        Assert.NotNull(result);
        Assert.Equal(1, hooks.UninstallCalls);
    }

    [Fact]
    public void DisposeRemovesTheHooksOfARunningRecordingAndKeepsNothing()
    {
        var hooks = new FakeHooks();
        var runner = New(SourceWithButton(), hooks);
        runner.Start();

        runner.Dispose();

        Assert.False(hooks.Installed);
        Assert.False(runner.IsRecording);
        Assert.Null(runner.Stop()); // already stopped
    }

    [Fact]
    public void DisposeWithoutStartDoesNothing()
    {
        var hooks = new FakeHooks();
        var runner = New(SourceWithButton(), hooks);

        runner.Dispose();

        Assert.Equal(0, hooks.InstallCalls);
        Assert.Equal(0, hooks.UninstallCalls);
    }

    [Fact]
    public async Task AutoStopFiresAfterFifteenMinutesRemovesTheHooksAndRaisesTheResult()
    {
        var hooks = new FakeHooks();
        var tcs = new TaskCompletionSource();
        TimeSpan? requested = null;
        var runner = New(SourceWithButton(), hooks, delay: (t, _) => { requested = t; return tcs.Task; });
        var raised = new TaskCompletionSource<RecordingResult>();
        runner.AutoStopped += r => raised.TrySetResult(r);
        runner.Start();
        hooks.Sink!.Post(new RawClick(0, 1, 1, RecMouseButton.Left));

        Assert.Equal(TimeSpan.FromMinutes(15), requested);
        Assert.True(runner.IsRecording);

        tcs.SetResult(); // the 15 minutes pass
        var result = await raised.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(RecorderStopReason.AutoStop, result.Reason);
        Assert.Single(result.Steps);
        Assert.False(runner.IsRecording);
        Assert.False(hooks.Installed);
        Assert.Equal(1, hooks.UninstallCalls);
    }

    [Fact]
    public async Task AManualStopCancelsTheAutoStopSoItNeverFiresAfterwards()
    {
        var hooks = new FakeHooks();
        var gate = new TaskCompletionSource();
        CancellationToken seen = default;
        var runner = New(SourceWithButton(), hooks, delay: async (_, ct) => { seen = ct; await gate.Task.WaitAsync(ct); });
        var raised = 0;
        runner.AutoStopped += _ => Interlocked.Increment(ref raised);
        runner.Start();

        Assert.NotNull(runner.Stop());
        gate.TrySetResult();
        await Task.Delay(100);

        Assert.True(seen.IsCancellationRequested);
        Assert.Equal(0, raised);
        Assert.Equal(1, hooks.UninstallCalls);
    }

    [Fact]
    public void TheIgnoredWindowIsNotRecorded()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Text", pid: RecFakes.SelfPid, topHwnd: 0x555);
        var hooks = new FakeHooks();
        var runner = New(src, hooks);
        runner.IgnoreWindow(0x555);
        runner.Start();

        hooks.Sink!.Post(new RawClick(0, 1, 1, RecMouseButton.Left));
        var result = runner.Stop();

        Assert.Empty(result!.Steps);
    }

    [Fact]
    public void WithTheBoxOffTheResultSaysSoAndHoldsNoNames()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("MenuItem", id: "mnuTop", name: "Reports");
        var hooks = new FakeHooks();
        var runner = New(src, hooks, names: false);
        runner.Start();

        hooks.Sink!.Post(new RawClick(0, 1, 1, RecMouseButton.Left));
        var result = runner.Stop()!;

        Assert.False(result.LabelsRecorded);
        Assert.All(result.Steps, s => Assert.Null(s.KeptLabel));
    }

    private sealed class ThrowingUninstallHooks : IRecorderHooks
    {
        public int UninstallCalls;
        public void Install(IRecorderEventSink sink) { }
        public void Uninstall() { UninstallCalls++; throw new InvalidOperationException("boom"); }
    }
}
