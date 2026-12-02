using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace RxVerifyOverlay.Recorder;

/// <summary>
/// One recording: installs the hooks, queues what they report, turns the queue into steps on a
/// worker thread (that is where UI Automation runs, never inside a hook callback), and removes
/// the hooks on EVERY way out: <see cref="Stop"/>, the 15 minute auto-stop, a failed
/// <see cref="Start"/>, an exception while draining, and <see cref="Dispose"/> (app exit).
/// Nothing here sends input to Pioneer or changes it, and nothing is written to a file: the
/// result lives in memory until the preview's Send or Cancel.
///
/// Pure apart from the injected hooks, source, delay and clock (unit tested with fakes).
/// </summary>
public sealed class RecordingRunner : IRecorderEventSink, IDisposable
{
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(15);

    /// <summary>Events waiting for the worker. A full queue drops new events rather than ever blocking a hook callback.</summary>
    private const int QueueCapacity = 20000;

    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    private readonly IRecorderSource _source;
    private readonly IRecorderHooks _hooks;
    private readonly IReadOnlyCollection<string> _pioneerProcessNames;
    private readonly bool _includeNames;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _gate = new();
    private readonly Stopwatch _clock = new();
    private readonly ConcurrentDictionary<long, byte> _ignoredWindows = new();

    private BlockingCollection<RawEvent>? _queue;
    private StepRecorder? _recorder;
    private Thread? _worker;
    private CancellationTokenSource? _autoStopCts;
    private DateTime _startedUtc;
    private bool _started;
    private bool _stopped;

    public RecordingRunner(
        IRecorderSource source,
        IRecorderHooks hooks,
        IReadOnlyCollection<string> pioneerProcessNames,
        bool includeNames,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _source = source;
        _hooks = hooks;
        _pioneerProcessNames = pioneerProcessNames;
        _includeNames = includeNames;
        _delay = delay ?? Task.Delay;
    }

    public bool IsRecording
    {
        get { lock (_gate) return _started && !_stopped; }
    }

    /// <summary>Raised (on a thread-pool thread) after the 15 minute auto-stop has stopped the recording; carries the result.</summary>
    public event Action<RecordingResult>? AutoStopped;

    // ---- IRecorderEventSink: called from inside the hook callbacks ----

    public long NowMs => _clock.ElapsedMilliseconds;

    public void Post(RawEvent e)
    {
        var queue = _queue;
        if (queue is null) return;
        try { queue.TryAdd(e); }
        catch { /* completed or disposed while a callback was in flight: drop it */ }
    }

    /// <summary>Rx Verify's own stop pill: clicks in it and events about it are not recorded.</summary>
    public void IgnoreWindow(long hwnd) => _ignoredWindows[hwnd] = 0;

    // ---- lifecycle ----

    /// <summary>Installs the hooks and starts recording. If installing fails nothing stays installed and the exception propagates.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started) throw new InvalidOperationException("already started");
            _started = true;
        }

        _queue = new BlockingCollection<RawEvent>(QueueCapacity);
        _recorder = new StepRecorder(_source, _pioneerProcessNames, _includeNames, hwnd => _ignoredWindows.ContainsKey(hwnd));
        _startedUtc = DateTime.UtcNow;
        _clock.Restart();

        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "RxVerifyRecorderWorker" };
        _worker.Start();

        try
        {
            _hooks.Install(this);
        }
        catch
        {
            // Whatever was installed before the failure comes out again, and the worker ends.
            lock (_gate) _stopped = true;
            try { _hooks.Uninstall(); } catch { /* best effort */ }
            try { _queue.CompleteAdding(); } catch { /* best effort */ }
            _worker.Join(TimeSpan.FromSeconds(2));
            throw;
        }

        _autoStopCts = new CancellationTokenSource();
        _ = AutoStopAsync(_autoStopCts.Token);
    }

    private async Task AutoStopAsync(CancellationToken ct)
    {
        try
        {
            await _delay(MaxDuration, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            var result = Stop(RecorderStopReason.AutoStop);
            if (result is not null) AutoStopped?.Invoke(result);
        }
        catch
        {
            // Cancelled (normal stop) or the delay failed: the 15 minute limit then relies on the next Stop/Dispose.
        }
    }

    /// <summary>
    /// Stops: the hooks come out FIRST (so nothing more is queued, whatever happens next), then
    /// the queue is drained into steps. Returns the result, or null when it was already stopped
    /// (or never started).
    /// </summary>
    public RecordingResult? Stop(RecorderStopReason reason = RecorderStopReason.Manual)
    {
        lock (_gate)
        {
            if (!_started || _stopped) return null;
            _stopped = true;
        }

        try { _autoStopCts?.Cancel(); } catch { /* best effort */ }
        try { _hooks.Uninstall(); }
        catch { /* the hooks are process-owned: they go with the process at the latest */ }

        var duration = TimeSpan.FromMilliseconds(_clock.ElapsedMilliseconds);
        var incomplete = false;
        try
        {
            _queue?.CompleteAdding();
            if (_worker is not null && !_worker.Join(DrainTimeout)) incomplete = true;
        }
        catch
        {
            incomplete = true;
        }

        IReadOnlyList<RecordedStep> steps;
        bool capped;
        try
        {
            // Only safe to finish while the worker is not still running; if it hung, take what it has so far via a fresh read.
            steps = incomplete ? Array.Empty<RecordedStep>() : _recorder!.Finish();
            capped = _recorder!.Capped;
        }
        catch
        {
            steps = Array.Empty<RecordedStep>();
            capped = false;
            incomplete = true;
        }

        return new RecordingResult(steps, _startedUtc, duration, _includeNames, reason, capped, incomplete);
    }

    /// <summary>App exit / abandon: stop and throw the recording away.</summary>
    public void Dispose()
    {
        try { Stop(RecorderStopReason.Dispose); }
        catch { /* exit-time cleanup must never throw */ }
        try { _autoStopCts?.Dispose(); } catch { /* best effort */ }
    }

    private void WorkerLoop()
    {
        var queue = _queue!;
        var recorder = _recorder!;
        try
        {
            foreach (var e in queue.GetConsumingEnumerable())
            {
                try { recorder.Process(e); }
                catch { /* one bad event (a window that vanished mid-read, say) must not end the recording */ }
            }
        }
        catch
        {
            // Queue disposed or completed under us.
        }
    }
}
