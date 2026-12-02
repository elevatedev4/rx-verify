using System;
using System.Collections.Generic;

namespace RxVerifyOverlay.Recorder;

/// <summary>Fixed automation ids of Rx Verify's own recording controls; a click on one of them is the "stop" click and is never recorded.</summary>
public static class RecorderIds
{
    public const string Pill = "RxVerifyRecordingPill";
    public const string RecordButton = "RecordStepsButton";
}

public enum RecMouseButton { Left, Right }

public enum RecWindowChange { Opened, Closed, Foreground }

/// <summary>
/// What the OS hooks hand to the recorder. DELIBERATELY carries no text: a click is a point,
/// a named key is one of the fixed names from <see cref="KeyClassifier"/>, and an ordinary
/// typed character is only "a character was typed" (<see cref="RawTyped"/>) - the key itself
/// is dropped inside the hook callback, so it can never reach a list, a log or the preview.
/// </summary>
public abstract record RawEvent(long OffsetMs);

/// <summary>
/// A mouse press. The HOOK only knows the point, the button, the time and the foreground window (Hwnd, the
/// only Win32 call it makes that cannot block on another app). A dedicated click thread then asks which
/// window is under the point (WindowFromPoint can wait on a hung app, so never in the hook) and fills in
/// Hwnd, Pid and WindowClass. If that window is gone, or a different process now sits under the point, by
/// the time the worker gets to the click, the step says "(target closed)" / "(target changed)" instead of
/// describing whatever is there now.
/// </summary>
public sealed record RawClick(long OffsetMs, int X, int Y, RecMouseButton Button, long Hwnd = 0, int Pid = 0, string? WindowClass = null) : RawEvent(OffsetMs);

public sealed record RawKey(long OffsetMs, string Name) : RawEvent(OffsetMs);

public sealed record RawTyped(long OffsetMs) : RawEvent(OffsetMs);

public sealed record RawWindow(long OffsetMs, RecWindowChange Change, long Hwnd) : RawEvent(OffsetMs);

/// <summary>The hook watchdog saw the mouse move while the mouse hook delivered nothing: Windows removed the hook.</summary>
public sealed record RawHookLost(long OffsetMs) : RawEvent(OffsetMs);

/// <summary>The window under a point, as plain Win32 reports it (no UI Automation).</summary>
public sealed record ClickWindow(long Hwnd, int Pid, string? Class);

/// <summary>One ancestor of a control (nearest first in <see cref="RecTarget.Ancestors"/>). Raw strings; the recorder sanitizes them.</summary>
public sealed record RecAncestor(string? ControlType, string? ClassName, string? AutomationId);

/// <summary>
/// The control under a click, or the control that has the keyboard focus, as read from UI Automation.
/// RAW strings (Name especially): they exist only for the duration of one call to
/// <see cref="StepRecorder"/>'s processing, which keeps nothing but the sanitized form. Implementations
/// must not cache or log them.
/// </summary>
public sealed class RecTarget
{
    public int Pid { get; init; }

    /// <summary>The top-level window the control is in (0 when unknown).</summary>
    public long TopHwnd { get; init; }

    public string? TopClass { get; init; }

    /// <summary>Process ids of the top-level window's owner chain, nearest owner first (a Save As dialog is owned by the Pioneer window that opened it).</summary>
    public IReadOnlyList<int> OwnerPids { get; init; } = Array.Empty<int>();

    public string? ControlType { get; init; }
    public string? ClassName { get; init; }
    public string? AutomationId { get; init; }

    /// <summary>RAW visible name. Used only by the label rule, in the same expression that decides what to keep.</summary>
    public string? Name { get; init; }

    /// <summary>Ancestors of the control, nearest first, up to <see cref="StepRecorder.MaxAncestorsRead"/>.</summary>
    public IReadOnlyList<RecAncestor> Ancestors { get; init; } = Array.Empty<RecAncestor>();
}

/// <summary>A top-level window named by a window event. Titles are length only.</summary>
public sealed record RecWindowInfo(int Pid, string? Class, string? OwnerClass, bool HasOwner, int TitleLength, IReadOnlyList<int> OwnerPids);

/// <summary>Where the recorder reads the desktop from. The real one is <see cref="WindowsRecorderSource"/> (Windows only); tests use a fake.</summary>
public interface IRecorderSource
{
    /// <summary>Rx Verify's own process id.</summary>
    int SelfPid { get; }

    /// <summary>The control under a screen point, or null.</summary>
    RecTarget? TargetAt(int x, int y);

    /// <summary>
    /// The control with keyboard focus (falls back to the foreground window), or null. CHEAP: process, top-level
    /// window, control type and AutomationId only - no ancestor walk and no name - because it runs per keystroke.
    /// </summary>
    RecTarget? FocusedTarget();

    RecWindowInfo? Window(long hwnd);

    /// <summary>
    /// The window under a screen point (WindowFromPoint, its process and class), or null. Plain Win32 and it can
    /// wait on a hung app, so it is called only from the click thread, never from a hook callback.
    /// </summary>
    ClickWindow? WindowAt(int x, int y);

    /// <summary>True while the window handle still names a window.</summary>
    bool WindowExists(long hwnd);

    /// <summary>Executable name without path or extension; null when unreadable.</summary>
    string? ProcessName(int pid);
}

/// <summary>Receives raw events from the hooks. Post must return immediately (it runs inside a low-level hook callback).</summary>
public interface IRecorderEventSink
{
    /// <summary>Milliseconds since the recording started.</summary>
    long NowMs { get; }

    void Post(RawEvent e);
}

/// <summary>Installs and removes the OS hooks. The real one is <see cref="WindowsRecorderHooks"/>; tests use a fake.</summary>
public interface IRecorderHooks
{
    /// <summary>Installs every hook or none: on failure it removes whatever it installed and throws.</summary>
    void Install(IRecorderEventSink sink);

    /// <summary>Removes every hook. Safe to call more than once, and when nothing is installed.</summary>
    void Uninstall();
}

/// <summary>
/// One recorded step. Holds only sanitized text. The one optional exception is
/// <see cref="KeptLabel"/>: a menu/button/tab name that already passed <see cref="RecorderLabelRule"/>
/// (and only when "Include menu and button names" was on while recording). It is kept so the
/// preview checkbox can switch names off again; a recording made with the box off holds no name at all.
/// </summary>
public sealed record RecordedStep(long OffsetMs, string Body, string? KeptLabel, int LabelLength)
{
    /// <summary>True for a click step that has a label part.</summary>
    public bool HasLabel => LabelLength >= 0;

    public static RecordedStep Plain(long offsetMs, string body) => new(offsetMs, body, null, -1);

    /// <summary>"[mm:ss.f] body", with the label part when this step has one.</summary>
    public string Render(bool includeLabels)
    {
        var text = Body;
        if (HasLabel)
        {
            string label;
            if (includeLabels && KeptLabel is not null) label = "\"" + KeptLabel + "\"";
            else if (LabelLength == 0) label = "-";
            else label = $"<hidden, {LabelLength} chars>";
            text += " label=" + label;
        }
        return $"[{FormatOffset(OffsetMs)}] {text}";
    }

    public static string FormatOffset(long ms)
    {
        if (ms < 0) ms = 0;
        var minutes = ms / 60000;
        var seconds = (ms / 1000) % 60;
        var tenths = (ms / 100) % 10;
        return $"{minutes:00}:{seconds:00}.{tenths}";
    }
}

public enum RecorderStopReason { Manual, AutoStop, Dispose }

/// <summary>What a finished recording holds. In memory only: it is never written to a file.</summary>
public sealed record RecordingResult(
    IReadOnlyList<RecordedStep> Steps,
    DateTime StartedUtc,
    TimeSpan Duration,
    bool LabelsRecorded,
    RecorderStopReason Reason,
    bool CappedAtMaxSteps,
    bool IncompleteDrain,
    int DroppedEvents = 0,
    int UnprocessedEvents = 0);
