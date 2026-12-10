using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace RxVerifyOverlay.Uia;

/// <summary>
/// EVENT-DRIVEN half of detection (latency fix — field report: PioneerRx
/// opening a new "Pre-Check Rx - &lt;number&gt; - ..." window wasn't
/// noticed as fast as it should be). Wraps SetWinEventHook to fire
/// almost immediately whenever ANY top-level window's title changes,
/// instead of waiting for the next 250ms poll tick
/// (MainWindow.xaml.cs's _autoRefreshTimer) to notice.
///
/// NOT A REPLACEMENT FOR THE POLL: SetWinEventHook is not a documented
/// guarantee that every title change is observed (some apps update a
/// title through a path that doesn't raise the accessibility
/// notification a screen reader would rely on), and installing the hook
/// itself can fail (e.g. a locked-down security context). TryStart()
/// returning false — or the hook simply never firing — must degrade to
/// exactly the poll-only behavior this app already had; see
/// MainWindow.xaml.cs, which starts the 250ms poll timer unconditionally
/// regardless of whether this hook installs.
///
/// DELEGATE ROOTING: SetWinEventHook only receives a native function
/// pointer marshaled from a managed delegate — nothing keeps the managed
/// delegate OBJECT itself alive afterward. Without holding a reference
/// to it ourselves, the GC could collect it at any point, after which
/// the OS would be calling into freed memory the next time the event
/// fires. _procDelegate exists solely to root it for this watcher's
/// whole lifetime.
/// </summary>
public sealed class TitleChangeWatcher : IDisposable
{
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002; // don't react to this overlay's own window retitling itself (e.g. UpdateMethodBadge) — it's never a PioneerRx transition

    private delegate void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    // See class doc "DELEGATE ROOTING" — must be a field, not a local,
    // and must be assigned exactly once (the same instance passed to
    // SetWinEventHook must be the one still referenced when the OS calls
    // it later).
    private readonly WinEventProc _procDelegate;

    private readonly DispatcherTimer _debounceTimer;
    private readonly Action _onTitleChanged;
    private readonly Action<WinEventKind, long>? _onImmediate;

    // Extra hooks (Will, MSG#1850: clear the boxes the moment the Rx
    // window closes, hides, or another window takes over). Optional — if
    // any fails to install, the name-change hook plus the 250ms poll still
    // behave exactly as before.
    private IntPtr _hook = IntPtr.Zero;
    private IntPtr _hookDestroy = IntPtr.Zero;
    private IntPtr _hookHide = IntPtr.Zero;
    private IntPtr _hookForeground = IntPtr.Zero;
    private long? _lastImmediateMs;
    private bool _disposed;

    // TRAILING re-check: an event swallowed by the leading-edge throttle
    // (EventThrottle) still gets ONE immediate check right after the gap,
    // so e.g. a foreground change landing 10ms after a hide event is not
    // left to the 250ms poll. One-shot timer, restarted-never (the first
    // swallowed event of a burst arms it; later ones just keep it armed).
    private readonly DispatcherTimer _trailingTimer;
    private bool _trailingPending;
    private WinEventKind _trailingKind;
    private long _trailingEventMs;

    /// <param name="onTitleChanged">
    /// Invoked on the Dispatcher (UI) thread, at most once per ~50ms
    /// burst of title-change notifications (see "DEBOUNCE" below).
    /// Callers should pass the SAME change-detection path the poll timer
    /// already uses (MainWindow.xaml.cs SafeWatchAsync ->
    /// OverlayViewModel.WatchAsync) so a hook-triggered check and a
    /// poll-triggered check can never behave differently — this class
    /// only decides WHEN to check, never what "changed" means.
    /// </param>
    /// <param name="onImmediate">
    /// Optional. Invoked on the Dispatcher thread WITHOUT the 50ms
    /// debounce, leading-edge throttled (<see cref="EventThrottle"/>), for
    /// events that mean "the Rx screen may be gone/changed": the tracked
    /// Rx window closing or hiding, PioneerRx or another app taking the
    /// foreground. The callback must be cheap and must only HIDE boxes
    /// (never start an OCR refresh) — the debounced
    /// <paramref name="onTitleChanged"/> still follows for the full check.
    /// </param>
    public TitleChangeWatcher(Action onTitleChanged, Action<WinEventKind, long>? onImmediate = null)
    {
        _onTitleChanged = onTitleChanged;
        _onImmediate = onImmediate;
        _procDelegate = OnWinEvent;

        // DEBOUNCE: a single real transition (e.g. PioneerRx opening a
        // new Pre-Check window) commonly raises SEVERAL
        // EVENT_OBJECT_NAMECHANGE notifications in quick succession as
        // the window is constructed/retitled/populated. Restarting this
        // one-shot timer on every notification and acting only once
        // things go quiet for ~50ms collapses a whole burst into a
        // single signature check, instead of hammering
        // PioneerRxWindow.GetScreenSignature() once per notification.
        _trailingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(EventThrottle.MinGapMs) };
        _trailingTimer.Tick += (_, _) =>
        {
            _trailingTimer.Stop();
            if (_disposed || !_trailingPending || _onImmediate is null) return;
            _trailingPending = false;

            var now = Diagnostics.CheckSpeedTracker.NowMs();
            _lastImmediateMs = now;
            try { _onImmediate(_trailingKind, Math.Max(0, now - _trailingEventMs)); }
            catch { /* a failing hide check must never take down the timer */ }
        };

        _debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _debounceTimer.Tick += (_, _) =>
        {
            _debounceTimer.Stop();
            if (!_disposed) _onTitleChanged();
        };
    }

    /// <summary>
    /// Installs the hook. Never throws — returns false on any failure,
    /// which callers should treat as "fall back to poll-only" (see class
    /// doc "NOT A REPLACEMENT FOR THE POLL"), not as an error to surface
    /// to the pharmacist.
    /// </summary>
    public bool TryStart()
    {
        try
        {
            _hook = SetWinEventHook(
                WinEventFilter.EventObjectNameChange, WinEventFilter.EventObjectNameChange,
                IntPtr.Zero, _procDelegate,
                idProcess: 0, idThread: 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            if (_hook == IntPtr.Zero) return false;

            // Optional extras — only worth installing when something
            // consumes them. Failure of any one is silently ignored.
            if (_onImmediate is not null)
            {
                _hookDestroy = TryInstall(WinEventFilter.EventObjectDestroy);
                _hookHide = TryInstall(WinEventFilter.EventObjectHide);
                _hookForeground = TryInstall(WinEventFilter.EventSystemForeground);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private IntPtr TryInstall(uint eventType)
    {
        try
        {
            return SetWinEventHook(
                eventType, eventType,
                IntPtr.Zero, _procDelegate,
                idProcess: 0, idThread: 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        // Only react to a WINDOW's own title changing (idObject ==
        // OBJID_WINDOW, idChild == CHILDID_SELF). EVENT_OBJECT_NAMECHANGE
        // is also raised for a CONTROL's accessible name changing inside
        // some window (e.g. a text field's name updating on every
        // keystroke) — without this filter, typing anywhere on the
        // desktop would debounce-trigger a signature check, turning this
        // into a poll faster than the 250ms one it's meant to improve on.
        var kind = WinEventFilter.Classify(eventType);
        if (kind == WinEventKind.Other) return;

        // Cheap native lookups only (no UIA) — this runs for every window
        // event of these kinds on the whole desktop. NAMECHANGE only needs
        // the tracked-handle compare (its own filter is unchanged: any
        // process); the process-id lookup is for the other kinds.
        var tracked = PioneerRxWindow.TrackedWindowHandle;
        var hasTracked = tracked != IntPtr.Zero;
        var isTracked = hasTracked && hwnd == tracked;
        var isPioneer = isTracked;
        if (kind == WinEventKind.Foreground && !isTracked)
        {
            var pioneerPid = PioneerRxWindow.LastPioneerProcessId;
            isPioneer = pioneerPid != 0 && PioneerRxWindow.ProcessIdOf(hwnd) == pioneerPid;
        }

        if (!WinEventFilter.ShouldReact(kind, idObject, idChild, hwnd == IntPtr.Zero, isPioneer, isTracked, hasTracked)) return;

        // Which events also get the immediate (no debounce) hide check:
        // everything that passed the filter EXCEPT a title change of some
        // window that is not the tracked Rx window (those only get the
        // debounced check, exactly as before).
        var immediate = kind != WinEventKind.NameChange || isTracked;

        // MARSHAL TO THE DISPATCHER: this callback arrives via the
        // message loop of whatever thread called SetWinEventHook (the UI
        // thread, in practice — so this is very likely already running
        // on the Dispatcher thread), but that's an implementation detail
        // of WINEVENT_OUTOFCONTEXT's delivery mechanism, not a
        // documented guarantee this code should rely on.
        // _onTitleChanged ultimately touches OverlayViewModel/UI state,
        // which must only ever happen on the UI thread — so this always
        // goes through the Dispatcher explicitly rather than assuming
        // the calling thread is already safe.
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;

        if (dispatcher.CheckAccess())
        {
            Handle(immediate, kind, dwmsEventTime);
        }
        else
        {
            dispatcher.BeginInvoke(() => Handle(immediate, kind, dwmsEventTime));
        }
    }

    /// <summary>
    /// Milliseconds since the OS raised the event (same GetTickCount clock
    /// as dwmsEventTime, which wraps at 32 bits — hence the uint math). A
    /// nonsense value (clock quirk) is treated as 0 rather than trusted.
    /// </summary>
    private static long EventAgeMs(uint dwmsEventTime)
    {
        var age = unchecked((uint)Environment.TickCount - dwmsEventTime);
        return age > 60_000 ? 0 : age;
    }

    private void Handle(bool immediate, WinEventKind kind, uint dwmsEventTime)
    {
        if (_disposed) return;

        // Immediate, leading-edge-throttled hide path for events that mean
        // the Rx screen may be gone or changed (see OnWinEvent's
        // `immediate`).
        if (_onImmediate is not null && immediate)
        {
            var now = Diagnostics.CheckSpeedTracker.NowMs();
            if (EventThrottle.ShouldRunNow(_lastImmediateMs, now))
            {
                _lastImmediateMs = now;
                try { _onImmediate(kind, EventAgeMs(dwmsEventTime)); }
                catch { /* a failing hide check must never take down the hook callback */ }
            }
            else if (!_trailingPending)
            {
                // Throttled: re-check once when the gap has passed.
                _trailingPending = true;
                _trailingKind = kind;
                _trailingEventMs = now - EventAgeMs(dwmsEventTime);
                _trailingTimer.Interval = TimeSpan.FromMilliseconds(EventThrottle.TrailingDelayMs(_lastImmediateMs, now));
                _trailingTimer.Stop();
                _trailingTimer.Start();
            }
        }

        RestartDebounce();
    }

    private void RestartDebounce()
    {
        if (_disposed) return;
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _debounceTimer.Stop();
        _trailingTimer.Stop();

        foreach (var hook in new[] { _hook, _hookDestroy, _hookHide, _hookForeground })
        {
            if (hook != IntPtr.Zero) UnhookWinEvent(hook);
        }

        _hook = _hookDestroy = _hookHide = _hookForeground = IntPtr.Zero;
    }
}
