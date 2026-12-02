using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;

namespace RxVerifyOverlay.Recorder;

/// <summary>
/// The real desktop behind <see cref="IRecorderSource"/>: UI Automation (FromPoint,
/// FocusedElement, parents) for controls, Win32 for windows. Windows only; every decision about
/// what may be written is made by <see cref="StepRecorder"/> and tested with a fake source.
///
/// Read-only: it only reads properties. It never invokes a pattern, sets focus, or sends input.
/// It is called from the recorder's worker thread (never a hook callback); the UIA client is
/// created lazily on that thread. Strings it returns are RAW and are not cached or logged here.
/// </summary>
public sealed class WindowsRecorderSource : IRecorderSource, IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<int, string?> _processNames = new();
    private UIA3Automation? _automation;
    private ITreeWalker? _walker;

    public int SelfPid { get; } = Environment.ProcessId;

    public void Dispose()
    {
        lock (_gate)
        {
            try { _automation?.Dispose(); } catch { /* best effort */ }
            _automation = null;
            _walker = null;
        }
    }

    private (UIA3Automation Automation, ITreeWalker Walker) Uia()
    {
        lock (_gate)
        {
            _automation ??= new UIA3Automation();
            _walker ??= _automation.TreeWalkerFactory.GetControlViewWalker();
            return (_automation, _walker);
        }
    }

    // ---- Win32 ----

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, StringBuilder name, int maxCount);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);

    private const uint GA_ROOT = 2;
    private const uint GW_OWNER = 4;
    private const uint WM_GETTEXTLENGTH = 0x000E;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const int MaxOwnerChain = 8;

    private static string? ClassOf(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        return GetClassNameW(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : null;
    }

    private static int PidOf(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return (int)pid;
    }

    private static List<int> OwnerPids(IntPtr hwnd)
    {
        var pids = new List<int>();
        var owner = GetWindow(hwnd, GW_OWNER);
        for (var i = 0; owner != IntPtr.Zero && i < MaxOwnerChain; i++)
        {
            pids.Add(PidOf(owner));
            var next = GetWindow(owner, GW_OWNER);
            if (next == owner) break;
            owner = next;
        }
        return pids;
    }

    public RecWindowInfo? Window(long hwnd)
    {
        var h = new IntPtr(hwnd);
        if (!IsWindow(h)) return null;
        var owner = GetWindow(h, GW_OWNER);
        int titleLength = 0;
        // Length only: the caption text is never fetched.
        var ok = SendMessageTimeout(h, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, 250, out var length);
        if (ok != IntPtr.Zero) titleLength = (int)Math.Max(0, length.ToInt64());
        return new RecWindowInfo(PidOf(h), ClassOf(h), owner == IntPtr.Zero ? null : ClassOf(owner), owner != IntPtr.Zero, titleLength, OwnerPids(h));
    }

    public string? ProcessName(int pid)
    {
        if (_processNames.TryGetValue(pid, out var cached)) return cached;
        string? name = null;
        try
        {
            using var process = Process.GetProcessById(pid);
            name = process.ProcessName;
        }
        catch
        {
            // Process gone or not readable: unknown.
        }
        _processNames[pid] = name;
        return name;
    }

    // ---- UI Automation ----

    public RecTarget? TargetAt(int x, int y)
    {
        var (automation, walker) = Uia();
        var element = automation.FromPoint(new System.Drawing.Point(x, y));
        return element is null ? null : Describe(element, walker);
    }

    public RecTarget? FocusedTarget()
    {
        try
        {
            var (automation, walker) = Uia();
            var element = automation.FocusedElement();
            if (element is not null) return Describe(element, walker);
        }
        catch
        {
            // Fall back to the foreground window below.
        }

        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return null;
        return new RecTarget { Pid = PidOf(fg), TopHwnd = fg.ToInt64(), TopClass = ClassOf(fg), OwnerPids = OwnerPids(fg) };
    }

    private static RecTarget Describe(AutomationElement element, ITreeWalker walker)
    {
        var pid = Safe(() => element.Properties.ProcessId.ValueOrDefault, 0);
        var ancestors = new List<RecAncestor>();
        var topHwnd = IntPtr.Zero;

        var own = Safe(() => element.Properties.NativeWindowHandle.ValueOrDefault, IntPtr.Zero);
        if (own != IntPtr.Zero) topHwnd = own;

        AutomationElement? parent = Safe<AutomationElement?>(() => walker.GetParent(element), null);
        for (var i = 0; parent is not null && i < StepRecorder.MaxAncestorsRead; i++)
        {
            var p = parent;
            ancestors.Add(new RecAncestor(
                Safe(() => p.Properties.ControlType.ValueOrDefault.ToString(), null),
                Safe(() => p.Properties.ClassName.ValueOrDefault, null),
                Safe(() => p.Properties.AutomationId.ValueOrDefault, null)));
            var handle = Safe(() => p.Properties.NativeWindowHandle.ValueOrDefault, IntPtr.Zero);
            if (handle != IntPtr.Zero) topHwnd = handle;
            parent = Safe<AutomationElement?>(() => walker.GetParent(p), null);
        }

        long top = 0;
        string? topClass = null;
        var owners = new List<int>();
        if (topHwnd != IntPtr.Zero)
        {
            var root = GetAncestor(topHwnd, GA_ROOT);
            if (root == IntPtr.Zero) root = topHwnd;
            top = root.ToInt64();
            topClass = ClassOf(root);
            owners = OwnerPids(root);
            if (pid == 0) pid = PidOf(root);
        }

        return new RecTarget
        {
            Pid = pid,
            TopHwnd = top,
            TopClass = topClass,
            OwnerPids = owners,
            ControlType = Safe(() => element.Properties.ControlType.ValueOrDefault.ToString(), null),
            ClassName = Safe(() => element.Properties.ClassName.ValueOrDefault, null),
            AutomationId = Safe(() => element.Properties.AutomationId.ValueOrDefault, null),
            Name = Safe(() => element.Properties.Name.ValueOrDefault, null),
            Ancestors = ancestors
        };
    }

    private static T Safe<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch { return fallback; }
    }
}
