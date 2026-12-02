using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace RxVerifyOverlay.Recorder;

/// <summary>
/// The real OS hooks behind <see cref="IRecorderHooks"/>: a low-level mouse hook, a low-level
/// keyboard hook and WinEvent hooks (foreground change, window shown/hidden), all installed on
/// ONE dedicated thread that runs a message loop (low-level hooks need one). Windows only.
///
/// Callbacks do almost nothing, so Windows never times the hook out: read a few integers,
/// classify the key (<see cref="KeyClassifier"/>), copy an event into the recorder's queue,
/// call the next hook. No UI Automation, no allocation beyond the event record, no locking.
/// They never swallow or alter input: the recorder only watches.
///
/// PRIVACY: for an ordinary typed character the keyboard callback posts a bare
/// <see cref="RawTyped"/>; the virtual-key code is dropped right there.
/// </summary>
public sealed class WindowsRecorderHooks : IRecorderHooks
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const uint WM_QUIT = 0x0012;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint EVENT_OBJECT_HIDE = 0x8003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const int OBJID_WINDOW = 0;
    private const uint GA_PARENT = 1;
    private const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;

    [StructLayout(LayoutKind.Sequential)]
    private struct Pt { public int X; public int Y; }

    private delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);
    private delegate void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint idEventThread, uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public IntPtr Hwnd; public uint Message; public UIntPtr WParam; public IntPtr LParam; public uint Time; public int PtX; public int PtY; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hWinEventHook);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Pt point);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Msg msg, IntPtr hWnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Msg msg);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostThreadMessage(uint idThread, uint msg, UIntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);

    private readonly object _gate = new();
    private Thread? _thread;
    private uint _threadId;
    private IRecorderEventSink? _sink;
    private long _mouseMessages; // every mouse message the hook saw: the watchdog compares it with the cursor moving
    private RecorderHookWatchdog? _watchdog;
    private Timer? _watchdogTimer;

    // Held in fields so the delegates are not garbage collected while Windows can still call them.
    private LowLevelProc? _mouseProc;
    private LowLevelProc? _keyProc;
    private WinEventProc? _winEventProc;

    public void Install(IRecorderEventSink sink)
    {
        lock (_gate)
        {
            if (_thread is not null) throw new InvalidOperationException("hooks already installed");
            _sink = sink;

            using var ready = new ManualResetEventSlim(false);
            var ok = false;
            var thread = new Thread(() => HookThread(ready, v => ok = v)) { IsBackground = true, Name = "RxVerifyRecorderHooks" };
            thread.SetApartmentState(ApartmentState.STA);
            _thread = thread;
            thread.Start();

            if (!ready.Wait(TimeSpan.FromSeconds(5)) || !ok)
            {
                StopThread();
                throw new InvalidOperationException("could not install the recording hooks");
            }
        }
    }

    public void Uninstall()
    {
        lock (_gate) StopThread();
    }

    /// <summary>Ends the hook thread (it unhooks everything itself on the way out). Call inside the lock.</summary>
    private void StopThread()
    {
        var thread = _thread;
        _thread = null;
        _sink = null;
        if (thread is null) return;
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, UIntPtr.Zero, IntPtr.Zero);
        if (!thread.Join(TimeSpan.FromSeconds(3)))
        {
            // The message loop did not end; the thread is a background thread and dies with the process, which also removes its hooks.
        }
        _threadId = 0;
    }

    private void HookThread(ManualResetEventSlim ready, Action<bool> report)
    {
        IntPtr mouse = IntPtr.Zero, keyboard = IntPtr.Zero, foreground = IntPtr.Zero, showHide = IntPtr.Zero;
        try
        {
            _threadId = GetCurrentThreadId();
            _mouseProc = MouseCallback;
            _keyProc = KeyboardCallback;
            _winEventProc = WinEventCallback;
            var module = GetModuleHandle(null);

            _watchdog = new RecorderHookWatchdog();
            mouse = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, module, 0);
            keyboard = SetWindowsHookEx(WH_KEYBOARD_LL, _keyProc, module, 0);
            foreground = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT);
            showHide = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_HIDE, IntPtr.Zero, _winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT);

            var all = mouse != IntPtr.Zero && keyboard != IntPtr.Zero && foreground != IntPtr.Zero && showHide != IntPtr.Zero;
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // creates this thread's message queue so PostThreadMessage(WM_QUIT) works from now on
            report(all);
            ready.Set();
            if (!all) return; // the finally block removes whatever did install
            _watchdogTimer = new Timer(_ => WatchdogTick(), null, 2000, 2000);

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch
        {
            report(false);
            ready.Set();
        }
        finally
        {
            // Always removed here, on the thread that installed them.
            try { _watchdogTimer?.Dispose(); } catch { /* best effort */ }
            _watchdogTimer = null;
            if (mouse != IntPtr.Zero) UnhookWindowsHookEx(mouse);
            if (keyboard != IntPtr.Zero) UnhookWindowsHookEx(keyboard);
            if (foreground != IntPtr.Zero) UnhookWinEvent(foreground);
            if (showHide != IntPtr.Zero) UnhookWinEvent(showHide);
        }
    }

    /// <summary>Every 2 s: the cursor moved but the mouse hook saw nothing twice in a row = Windows dropped the hook.</summary>
    private void WatchdogTick()
    {
        try
        {
            var sink = _sink;
            var watchdog = _watchdog;
            if (sink is null || watchdog is null || !GetCursorPos(out var p)) return;
            bool lost;
            lock (watchdog) lost = watchdog.Check(p.X, p.Y, Interlocked.Read(ref _mouseMessages));
            if (lost) sink.Post(new RawHookLost(sink.NowMs));
        }
        catch
        {
            // A timer callback must never throw.
        }
    }

    // ---- callbacks (keep them tiny) ----

    private IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            var sink = _sink;
            if (nCode >= 0 && sink is not null)
            {
                var msg = wParam.ToInt32();
                Interlocked.Increment(ref _mouseMessages);
                if (msg == WM_LBUTTONDOWN || msg == WM_RBUTTONDOWN)
                {
                    var x = Marshal.ReadInt32(lParam, 0);
                    var y = Marshal.ReadInt32(lParam, 4);
                    // Only the point, the button, the time and the foreground window (GetForegroundWindow never waits on
                    // another app). WindowFromPoint can wait on a hung app and stall every mouse in the system, so the
                    // click thread does that, not this callback.
                    sink.Post(new RawClick(sink.NowMs, x, y, msg == WM_LBUTTONDOWN ? RecMouseButton.Left : RecMouseButton.Right, GetForegroundWindow().ToInt64()));
                }
            }
        }
        catch
        {
            // A hook callback must never throw.
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            var sink = _sink;
            if (nCode >= 0 && sink is not null)
            {
                var msg = wParam.ToInt32();
                if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                {
                    var vk = Marshal.ReadInt32(lParam, 0);
                    var ctrl = Down(VK_CONTROL);
                    var alt = Down(VK_MENU);
                    var shift = Down(VK_SHIFT);
                    var win = Down(VK_LWIN) || Down(VK_RWIN);
                    var verdict = KeyClassifier.Classify(vk, ctrl, alt, shift, win);
                    if (verdict.Kind == KeyClassKind.Named) sink.Post(new RawKey(sink.NowMs, verdict.Name!));
                    else if (verdict.Kind == KeyClassKind.Typed) sink.Post(new RawTyped(sink.NowMs)); // vk is dropped here
                }
            }
        }
        catch
        {
            // A hook callback must never throw.
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private void WinEventCallback(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        try
        {
            var sink = _sink;
            if (sink is null || hwnd == IntPtr.Zero || idObject != OBJID_WINDOW || idChild != 0) return;

            // Top-level windows only (also owned dialogs): their parent is the desktop.
            if (eventType != EVENT_SYSTEM_FOREGROUND && GetAncestor(hwnd, GA_PARENT) != GetDesktopWindow()) return;

            var change = eventType switch
            {
                EVENT_SYSTEM_FOREGROUND => RecWindowChange.Foreground,
                EVENT_OBJECT_SHOW => RecWindowChange.Opened,
                _ => RecWindowChange.Closed
            };
            sink.Post(new RawWindow(sink.NowMs, change, hwnd.ToInt64()));
        }
        catch
        {
            // A hook callback must never throw.
        }
    }
}
