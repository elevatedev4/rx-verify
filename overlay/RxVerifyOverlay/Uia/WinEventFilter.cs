namespace RxVerifyOverlay.Uia;

/// <summary>What a window event means for the overlay — see <see cref="WinEventFilter"/>.</summary>
public enum WinEventKind
{
    /// <summary>A window's title changed (EVENT_OBJECT_NAMECHANGE).</summary>
    NameChange,

    /// <summary>A window was destroyed (EVENT_OBJECT_DESTROY) — the Rx screen closed.</summary>
    Destroy,

    /// <summary>A window was hidden (EVENT_OBJECT_HIDE).</summary>
    Hide,

    /// <summary>Another window became the foreground window (EVENT_SYSTEM_FOREGROUND).</summary>
    Foreground,

    /// <summary>Not one of the events this overlay reacts to.</summary>
    Other
}

/// <summary>
/// Pure decision for which raw WinEvents the overlay reacts to (Will,
/// MSG#1850: boxes must clear the moment the Rx window closes, hides, or
/// another window takes over — not up to 250ms later at the next poll).
/// The OS event constants and the two cheap lookups (is this HWND owned by
/// a PioneerRx process, is it the Rx window we are currently tracking) are
/// resolved by TitleChangeWatcher; this class only decides, so the rules
/// are unit-testable without any Windows API.
///
/// Filtering matters for CPU: EVENT_OBJECT_HIDE/DESTROY fire for EVERY
/// control in EVERY app on the desktop. Only window-level events
/// (idObject == OBJID_WINDOW, idChild == CHILDID_SELF) for the Rx window
/// already being tracked (PioneerRx's by construction; a destroyed
/// window's process can no longer be looked up, so the tracked handle
/// stands in for it) get through. FOREGROUND changes are reacted to when
/// the new foreground window belongs to the PioneerRx process or when
/// focus left the tracked Rx window. NAMECHANGE keeps its pre-existing
/// unfiltered behavior (any process), unchanged.
/// </summary>
public static class WinEventFilter
{
    public const uint EventSystemForeground = 0x0003;
    public const uint EventObjectDestroy = 0x8001;
    public const uint EventObjectHide = 0x8003;
    public const uint EventObjectNameChange = 0x800C;

    public const int ObjidWindow = 0;
    public const int ChildidSelf = 0;

    public static WinEventKind Classify(uint eventType) => eventType switch
    {
        EventObjectNameChange => WinEventKind.NameChange,
        EventObjectDestroy => WinEventKind.Destroy,
        EventObjectHide => WinEventKind.Hide,
        EventSystemForeground => WinEventKind.Foreground,
        _ => WinEventKind.Other
    };

    /// <param name="isPioneerWindow">hwnd's owning process is PioneerRx (false when it cannot be resolved, e.g. already destroyed).</param>
    /// <param name="isTrackedRxWindow">hwnd is the Rx window the overlay is currently attached to.</param>
    /// <param name="hasTrackedRxWindow">The overlay currently tracks some Rx window at all.</param>
    public static bool ShouldReact(WinEventKind kind, int idObject, int idChild, bool hwndIsZero, bool isPioneerWindow, bool isTrackedRxWindow, bool hasTrackedRxWindow)
    {
        if (hwndIsZero) return false;

        switch (kind)
        {
            case WinEventKind.NameChange:
                // Unchanged behavior: any window-level title change, any process.
                return idObject == ObjidWindow && idChild == ChildidSelf;

            case WinEventKind.Destroy:
            case WinEventKind.Hide:
                // Window-level only, and only for the tracked Rx window (which is
                // PioneerRx's by construction). Other PioneerRx windows hiding or
                // closing (menus, tooltips, drop-downs) are frequent and never mean
                // the Rx screen is gone — reacting to them would only cost CPU.
                return idObject == ObjidWindow && idChild == ChildidSelf && isTrackedRxWindow;

            case WinEventKind.Foreground:
                // Foreground events carry OBJID_WINDOW by definition. React when
                // something OTHER than the tracked Rx window took focus: another
                // PioneerRx window (screen switch inside Pioneer) or, while an Rx
                // window is tracked, any other app. Focus returning TO the tracked
                // window needs no hide (the poll tick brings the boxes back).
                return !isTrackedRxWindow && (isPioneerWindow || hasTrackedRxWindow);

            default:
                return false;
        }
    }
}
