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

    private static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(10);
    private readonly TimeSpan _drainTimeout;

    private readonly IRecorderSource _source;
    private readonly IRecorderHooks _hooks;
    private readonly IReadOnlyCollection<string> _pioneerProcessNames;
    private readonly bool _includeNames;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _gate = new();
    private readonly Stopwatch _clock = new();
    private readonly ConcurrentDictionary<long, byte> _ignoredWindows = new();

    private BlockingCollection<RawEvent>? _front; // hook -> click thread
    private Thread? _frontThread;
    private BlockingCollection<RawEvent>? _queue; // click thread -> UIA worker
    private StepRecorder? _recorder;
    private Thread? _worker;
    private CancellationTokenSource? _autoStopCts;
    private DateTime _startedUtc;
    private bool _started;
    private bool _stopped;
    private bool _finished;
    private volatile bool _abort;
    private int _enqueued;
    private int _processed;
    private int _droppedFront;
    private int _droppedMain;

    public RecordingRunner(
        IRecorderSource source,
        IRecorderHooks hooks,
        IReadOnlyCollection<string> pioneerProcessNames,
        bool includeNames,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeSpan? drainTimeout = null)
    {
        _source = source;
        _hooks = hooks;
        _pioneerProcessNames = pioneerProcessNames;
        _includeNames = includeNames;
        _delay = delay ?? Task.Delay;
        _drainTimeout = drainTimeout ?? DefaultDrainTimeout;
    }

    public bool IsRecording
    {
        get { lock (_gate) return _started && !_stopped; }
    }

    /// <summary>True from the moment Stop begins until its result is returned (hooks out, queue still being turned into steps).</summary>
    public bool IsStopping
    {
        get { lock (_gate) return _stopped && !_finished; }
    }

    /// <summary>A runner is single use: it can start once, and a second Start (also while a stop is still draining) throws.</summary>
    public bool CanStart
    {
        get { lock (_gate) return !_started; }
    }

    /// <summary>Raised (on a thread-pool thread) after the 15 minute auto-stop has stopped the recording; carries the result.</summary>
    public event Action<RecordingResult>? AutoStopped;

    // ---- IRecorderEventSink: called from inside the hook callbacks ----

    public long NowMs => _clock.ElapsedMilliseconds;

    public void Post(RawEvent e)
    {
        var queue = _front;
        if (queue is null) return;
        try
        {
            if (queue.TryAdd(e)) Interlocked.Increment(ref _enqueued);
            else Interlocked.Increment(ref _droppedFront); // queue full: counted, and the result says so
        }
        catch
        {
            // Completed or disposed while a callback was in flight (a stop is under way): not a loss worth reporting.
        }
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

        _front = new BlockingCollection<RawEvent>(QueueCapacity);
        _queue = new BlockingCollection<RawEvent>(QueueCapacity);
        _recorder = new StepRecorder(_source, _pioneerProcessNames, _includeNames, hwnd => _ignoredWindows.ContainsKey(hwnd), () => _clock.ElapsedMilliseconds);
        _startedUtc = DateTime.UtcNow;
        _clock.Restart();

        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "RxVerifyRecorderWorker" };
        _worker.Start();
        _frontThread = new Thread(FrontLoop) { IsBackground = true, Name = "RxVerifyRecorderClicks", Priority = ThreadPriority.AboveNormal };
        _frontThread.Start();

        try
        {
            _hooks.Install(this);
        }
        catch
        {
            // Whatever was installed before the failure comes out again, and the worker ends.
            lock (_gate) { _stopped = true; _finished = true; }
            _abort = true;
            try { _hooks.Uninstall(); } catch { /* best effort */ }
            try { _front!.CompleteAdding(); } catch { /* best effort */ }
            try { _queue.CompleteAdding(); } catch { /* best effort */ }
            _frontThread.Join(TimeSpan.FromSeconds(2));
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
            // Hooks are out, so nothing new arrives. The click thread forwards what it holds (in order), then the worker finishes the rest.
            _front?.CompleteAdding();
            if (_frontThread is not null && !_frontThread.Join(_drainTimeout)) incomplete = true;
            _queue?.CompleteAdding();
            if (_worker is not null && !_worker.Join(_drainTimeout)) incomplete = true;
        }
        catch
        {
            incomplete = true;
        }

        // If the worker is stuck (a hung app inside a UI Automation read), tell it to take no further events;
        // the steps it has finished so far are still ours to keep.
        if (incomplete) _abort = true;

        IReadOnlyList<RecordedStep> steps;
        bool capped;
        try
        {
            // Finish() flushes the pending typing/other-app line, which is only safe once the worker has ended;
            // a snapshot is safe at any time.
            steps = incomplete ? _recorder!.Snapshot() : _recorder!.Finish();
            capped = _recorder!.Capped;
        }
        catch
        {
            steps = Array.Empty<RecordedStep>();
            capped = false;
            incomplete = true;
        }

        var unprocessed = incomplete ? Math.Max(0, Volatile.Read(ref _enqueued) - Volatile.Read(ref _processed) - Volatile.Read(ref _droppedMain)) : 0;
        lock (_gate) _finished = true;
        return new RecordingResult(steps, _startedUtc, duration, _includeNames, reason, capped, incomplete,
            Volatile.Read(ref _droppedFront) + Volatile.Read(ref _droppedMain), unprocessed);
    }

    /// <summary>App exit / abandon: stop and throw the recording away.</summary>
    public void Dispose()
    {
        try { Stop(RecorderStopReason.Dispose); }
        catch { /* exit-time cleanup must never throw */ }
        try { _autoStopCts?.Dispose(); } catch { /* best effort */ }
    }

    /// <summary>
    /// The click thread: takes every event the hooks queued, in order, straight away. For a click it asks
    /// Windows which window is under the point (that can wait on a hung app, which is why it is not done
    /// inside the hook, and why it is not on the UI Automation worker either: a slow UIA read must not delay
    /// it). Then it hands the event on to the worker unchanged otherwise.
    /// </summary>
    private void FrontLoop()
    {
        var front = _front!;
        var queue = _queue!;
        try
        {
            foreach (var e in front.GetConsumingEnumerable())
            {
                if (_abort) break;
                var next = e;
                if (e is RawClick click)
                {
                    try
                    {
                        var hit = _source.WindowAt(click.X, click.Y);
                        if (hit is not null) next = click with { Hwnd = hit.Hwnd, Pid = hit.Pid, WindowClass = hit.Class };
                    }
                    catch { /* keep the hook's foreground window only */ }
                }

                try
                {
                    if (!queue.TryAdd(next)) Interlocked.Increment(ref _droppedMain);
                }
                catch
                {
                    // The stop gave up waiting and completed the worker's queue: this event stays counted as not processed.
                }
            }
        }
        catch
        {
            // Queue disposed or completed under us.
        }
    }

    private void WorkerLoop()
    {
        var queue = _queue!;
        var recorder = _recorder!;
        try
        {
            foreach (var e in queue.GetConsumingEnumerable())
            {
                if (_abort) break; // the stop gave up waiting: leave the rest unprocessed (they are counted)
                try { recorder.Process(e); }
                catch { /* one bad event (a window that vanished mid-read, say) must not end the recording */ }
                finally { Interlocked.Increment(ref _processed); }
            }
        }
        catch
        {
            // Queue disposed or completed under us.
        }
    }
}
