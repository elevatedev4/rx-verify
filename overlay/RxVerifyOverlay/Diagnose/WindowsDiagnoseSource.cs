using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;

namespace RxVerifyOverlay.Diagnose;

/// <summary>
/// The real desktop behind <see cref="IDiagnoseSource"/>: Win32 for the window list and the
/// child windows, FlaUI/UI Automation (raw view) for the control tree. Windows only; the
/// capture logic that decides what may be written lives in <see cref="DiagnoseCapture"/>
/// and is tested with a fake source.
///
/// PRIVACY: window captions are measured with WM_GETTEXTLENGTH (the text is never fetched).
/// UIA Name/Value/HelpText/ItemStatus have to be fetched to be counted; the string is
/// handed straight to the capture, which keeps only its length, and this class stores none
/// of it. Nothing here writes, logs or caches text.
/// </summary>
public sealed class WindowsDiagnoseSource : IDiagnoseSource, IDisposable
{
    private readonly UIA3Automation _automation = new();
    private readonly ITreeWalker _walker;
    private readonly Dictionary<int, string?> _processNames = new();

    public WindowsDiagnoseSource()
    {
        _walker = _automation.TreeWalkerFactory.GetRawViewWalker();
    }

    public void Dispose()
    {
        try { _automation.Dispose(); } catch { /* best effort */ }
    }

    // ---- Win32 ----

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, StringBuilder name, int maxCount);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    private const uint GW_HWNDNEXT = 2;
    private const uint GW_CHILD = 5;
    private const uint GW_OWNER = 4;
    private const uint WM_GETTEXTLENGTH = 0x000E;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint LengthTimeoutMs = 250;

    private static IntPtr H(long hwnd) => new(hwnd);

    public IReadOnlyList<long> VisibleTopLevelWindows()
    {
        var result = new List<long>();
        EnumWindows((hWnd, _) =>
        {
            if (IsWindowVisible(hWnd)) result.Add(hWnd.ToInt64());
            return true;
        }, IntPtr.Zero);
        return result;
    }

    public string? WindowClass(long hwnd)
    {
        var sb = new StringBuilder(256);
        return GetClassNameW(H(hwnd), sb, sb.Capacity) > 0 ? sb.ToString() : null;
    }

    public int WindowTitleLength(long hwnd)
    {
        // Length only: the caption text is never fetched.
        var ok = SendMessageTimeout(H(hwnd), WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, LengthTimeoutMs, out var length);
        return ok == IntPtr.Zero ? 0 : (int)Math.Max(0, length.ToInt64());
    }

    public int WindowPid(long hwnd)
    {
        GetWindowThreadProcessId(H(hwnd), out var pid);
        return (int)pid;
    }

    public long WindowOwner(long hwnd) => GetWindow(H(hwnd), GW_OWNER).ToInt64();

    public DiagRect WindowBounds(long hwnd) =>
        GetWindowRect(H(hwnd), out var r) ? new DiagRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top) : default;

    public bool WindowEnabled(long hwnd) => IsWindowEnabled(H(hwnd));

    public bool WindowVisible(long hwnd) => IsWindowVisible(H(hwnd));

    public bool IsForeground(long hwnd) => GetForegroundWindow() == H(hwnd);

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

    public IReadOnlyList<long> ChildWindows(long hwnd)
    {
        var result = new List<long>();
        var child = GetWindow(H(hwnd), GW_CHILD);
        // Bounded: a window never has this many direct children; this only guards a broken sibling chain.
        for (var i = 0; child != IntPtr.Zero && i < 5000; i++)
        {
            result.Add(child.ToInt64());
            child = GetWindow(child, GW_HWNDNEXT);
        }
        return result;
    }

    // ---- UI Automation ----

    public IDiagnoseUiaNode? UiaRoot(long hwnd)
    {
        var element = _automation.FromHandle(H(hwnd));
        return element is null ? null : new UiaNode(element, _walker);
    }

    private sealed class UiaNode : IDiagnoseUiaNode
    {
        private readonly AutomationElement _element;
        private readonly ITreeWalker _walker;

        public UiaNode(AutomationElement element, ITreeWalker walker)
        {
            _element = element;
            _walker = walker;
        }

        public string? ControlType => _element.Properties.ControlType.ValueOrDefault.ToString();
        public string? ClassName => _element.Properties.ClassName.ValueOrDefault;
        public string? AutomationId => _element.Properties.AutomationId.ValueOrDefault;
        public string? Name => _element.Properties.Name.ValueOrDefault;
        public string? HelpText => _element.Properties.HelpText.ValueOrDefault;
        public string? ItemStatus => _element.Properties.ItemStatus.ValueOrDefault;

        public string? Value
        {
            get
            {
                if (!_element.Patterns.Value.IsSupported) return null;
                return _element.Patterns.Value.Pattern.Value.ValueOrDefault;
            }
        }

        public bool Enabled => _element.Properties.IsEnabled.ValueOrDefault;
        public bool Offscreen => _element.Properties.IsOffscreen.ValueOrDefault;

        public DiagRect Bounds
        {
            get
            {
                var r = _element.Properties.BoundingRectangle.ValueOrDefault;
                return new DiagRect(r.X, r.Y, r.Width, r.Height);
            }
        }

        public IReadOnlyList<string> Patterns
        {
            get
            {
                var supported = new List<string>();
                Probe(() => _element.Patterns.Invoke.IsSupported, "Invoke", supported);
                Probe(() => _element.Patterns.Value.IsSupported, "Value", supported);
                Probe(() => _element.Patterns.Selection.IsSupported, "Selection", supported);
                Probe(() => _element.Patterns.SelectionItem.IsSupported, "SelectionItem", supported);
                Probe(() => _element.Patterns.ExpandCollapse.IsSupported, "ExpandCollapse", supported);
                Probe(() => _element.Patterns.Toggle.IsSupported, "Toggle", supported);
                Probe(() => _element.Patterns.Scroll.IsSupported, "Scroll", supported);
                Probe(() => _element.Patterns.ScrollItem.IsSupported, "ScrollItem", supported);
                Probe(() => _element.Patterns.Text.IsSupported, "Text", supported);
                Probe(() => _element.Patterns.Window.IsSupported, "Window", supported);
                Probe(() => _element.Patterns.Grid.IsSupported, "Grid", supported);
                Probe(() => _element.Patterns.Table.IsSupported, "Table", supported);
                Probe(() => _element.Patterns.RangeValue.IsSupported, "RangeValue", supported);
                Probe(() => _element.Patterns.LegacyIAccessible.IsSupported, "LegacyIAccessible", supported);
                return supported;
            }
        }

        private static void Probe(Func<bool> isSupported, string name, List<string> into)
        {
            try { if (isSupported()) into.Add(name); }
            catch { /* best effort */ }
        }

        public IReadOnlyList<IDiagnoseUiaNode> Children()
        {
            var result = new List<IDiagnoseUiaNode>();
            AutomationElement? child;
            try { child = _walker.GetFirstChild(_element); }
            catch { return result; }

            // Bounded: guards a broken sibling chain and a huge list; the capture caps nodes at this number anyway.
            for (var i = 0; child is not null && i < DiagnoseCapture.MaxNodes; i++)
            {
                result.Add(new UiaNode(child, _walker));
                try { child = _walker.GetNextSibling(child); }
                catch { break; }
            }
            return result;
        }
    }
}
