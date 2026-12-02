using System.Collections.Generic;

namespace RxVerifyOverlay.Diagnose;

/// <summary>A screen rectangle (no System.Drawing/WPF dependency, so the capture logic runs in plain unit tests).</summary>
public readonly record struct DiagRect(int X, int Y, int Width, int Height)
{
    public override string ToString() => $"{X},{Y},{Width}x{Height}";
}

/// <summary>
/// Where <see cref="DiagnoseCapture"/> reads the desktop from. The real implementation
/// (<see cref="WindowsDiagnoseSource"/>) uses Win32 + UI Automation; tests use a fake tree.
///
/// A text-bearing method (WindowTitle, WindowClass, the node text properties) returns the
/// RAW string, and the capture turns it into its length / allowlisted form in the same
/// expression (see <see cref="DiagnoseSanitizer"/>): implementations must not cache, log
/// or keep those strings.
/// </summary>
public interface IDiagnoseSource
{
    /// <summary>Every visible top-level window, in z-order (top first).</summary>
    IReadOnlyList<long> VisibleTopLevelWindows();

    string? WindowClass(long hwnd);
    /// <summary>The LENGTH of the window caption. The caption text itself is never read (WM_GETTEXTLENGTH only).</summary>
    int WindowTitleLength(long hwnd);
    int WindowPid(long hwnd);

    /// <summary>The owner window (a dialog's owner), 0 when none.</summary>
    long WindowOwner(long hwnd);

    DiagRect WindowBounds(long hwnd);
    bool WindowEnabled(long hwnd);
    bool WindowVisible(long hwnd);
    bool IsForeground(long hwnd);

    /// <summary>The executable name without path or extension; null when unreadable.</summary>
    string? ProcessName(int pid);

    /// <summary>Direct Win32 child windows.</summary>
    IReadOnlyList<long> ChildWindows(long hwnd);

    /// <summary>The UI Automation element for the window, or null if UIA cannot provide one.</summary>
    IDiagnoseUiaNode? UiaRoot(long hwnd);
}

/// <summary>One UI Automation element. Text properties are RAW (see <see cref="IDiagnoseSource"/>); the capture hides them.</summary>
public interface IDiagnoseUiaNode
{
    string? ControlType { get; }
    string? ClassName { get; }
    string? AutomationId { get; }
    string? Name { get; }
    string? Value { get; }
    string? HelpText { get; }
    string? ItemStatus { get; }
    bool Enabled { get; }
    bool Offscreen { get; }
    DiagRect Bounds { get; }

    /// <summary>Names of supported patterns (Invoke, Value, Selection...). Names only; never pattern contents.</summary>
    IReadOnlyList<string> Patterns { get; }

    IReadOnlyList<IDiagnoseUiaNode> Children();
}
