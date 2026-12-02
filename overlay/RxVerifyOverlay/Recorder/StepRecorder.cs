using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RxVerifyOverlay.Diagnose;

namespace RxVerifyOverlay.Recorder;

/// <summary>
/// Turns raw hook events into recorded steps. NOT thread-safe: one worker thread feeds it
/// (UI Automation is called here, never on a hook thread). Everything that ends up in a step
/// goes through <see cref="DiagnoseSanitizer"/> (process, class, AutomationId, window titles
/// as lengths) or <see cref="RecorderLabelRule"/> (the optional menu/button names), in the
/// same expression that reads the raw string; no raw string is stored in a field.
///
/// Scope: Pioneer's process, windows that a Pioneer window opened (Save As...), common dialogs
/// (class #32770) and Rx Verify itself are recorded in detail. Anything else becomes
/// "activity in another app", and a run of those is one line.
///
/// Typing: each ordinary typed character only bumps a counter; a run of typing into one
/// control is written as one line "typed N chars into &lt;control type&gt; id=&lt;id&gt;".
/// A click, a named key, a window event or a change of focused control ends the run.
/// </summary>
public sealed class StepRecorder
{
    /// <summary>Path of ancestors shown per click (nearest first).</summary>
    public const int MaxPathDepth = 8;

    /// <summary>Ancestors read per target; the label rule looks at all of them, the path shows <see cref="MaxPathDepth"/>.</summary>
    public const int MaxAncestorsRead = 24;

    public const int MaxSteps = 5000;

    public const string OtherAppLine = "activity in another app";
    public const string FileDialogClass = RecorderScope.FileDialogClass;

    /// <summary>A click the worker only reaches this long after it happened is marked "(late)": the screen may have moved on.</summary>
    public const int LateAfterMs = 1000;

    public const string LateMarker = "(late)";
    public const string ClosedMarker = "(target closed)";
    public const string ChangedMarker = "(target changed)";

    /// <summary>Two left clicks this close in time and space are one double click.</summary>
    public const int DoubleClickMs = 500;
    public const int DoubleClickPixels = 4;

    private readonly IRecorderSource _source;
    private readonly IReadOnlyCollection<string> _pioneerProcessNames;
    private readonly bool _includeNames;
    private readonly List<RecordedStep> _steps = new();
    private readonly Dictionary<int, (string Name, bool IsPioneer)> _processes = new();

    private (long Offset, int Count, string ControlType, string Id)? _typing;
    private long? _otherSince;

    // Double-click detection: the previous recorded left click, and how to rebuild its step as "double".
    private (int Index, long Offset, int X, int Y)? _lastLeftClick;
    private Func<string, RecordedStep>? _lastClickBuilder;

    private readonly Func<long, bool> _isIgnoredWindow;
    private readonly Func<long>? _nowMs;

    /// <param name="nowMs">The recording clock (ms since start); with it a click handled long after it happened is marked "(late)".</param>
    public StepRecorder(IRecorderSource source, IReadOnlyCollection<string> pioneerProcessNames, bool includeNames,
        Func<long, bool>? isIgnoredWindow = null, Func<long>? nowMs = null)
    {
        _source = source;
        _pioneerProcessNames = pioneerProcessNames;
        _includeNames = includeNames;
        _isIgnoredWindow = isIgnoredWindow ?? (_ => false);
        _nowMs = nowMs;
    }

    private bool WindowStillThere(long hwnd)
    {
        try { return _source.WindowExists(hwnd); }
        catch { return true; } // unknown: let UI Automation decide
    }

    private bool IsPioneerPid(int pid) => ProcInfo(pid).IsPioneer;

    public bool Capped { get; private set; }

    public bool IncludesNames => _includeNames;

    public int StepCount => _steps.Count;

    /// <summary>Handles one event. Never throws for a failing source: the event just becomes "activity in another app" or is dropped.</summary>
    public void Process(RawEvent e)
    {
        switch (e)
        {
            case RawClick click: OnClick(click); break;
            case RawKey key: OnKey(key); break;
            case RawTyped typed: OnTyped(typed); break;
            case RawWindow window: OnWindow(window); break;
            case RawHookLost lost: OnHookLost(lost); break;
        }
    }

    private void OnHookLost(RawHookLost lost)
    {
        FlushPending();
        _lastLeftClick = null;
        Add(RecordedStep.Plain(lost.OffsetMs, $"(mouse hook stopped by Windows at +{Math.Max(0, lost.OffsetMs) / 1000}s)"));
    }

    /// <summary>Flushes the pending typing/other-app line and returns every step.</summary>
    public IReadOnlyList<RecordedStep> Finish()
    {
        FlushPending();
        return Snapshot();
    }

    /// <summary>
    /// A copy of the steps so far, safe to take from another thread while the worker is still inside
    /// <see cref="Process"/> (used when the drain times out). It does not flush a pending typing/other-app line.
    /// </summary>
    public IReadOnlyList<RecordedStep> Snapshot()
    {
        lock (_steps) return _steps.ToList();
    }

    // ---- clicks ----

    private void OnClick(RawClick click)
    {
        // The pill is a window of ours: a click on it (seen by its handle, no UI Automation needed) is never recorded.
        if (click.Hwnd != 0 && _isIgnoredWindow(click.Hwnd)) return;

        var late = _nowMs is not null && _nowMs() - click.OffsetMs > LateAfterMs;

        // Resolve what was clicked. The hook noted the window under the point at click time; if that window
        // is gone (or another process sits under the point now) we must not describe whatever is there now.
        string? lost = null;
        RecTarget? target = null;
        if (click.Hwnd != 0 && !WindowStillThere(click.Hwnd))
        {
            lost = ClosedMarker;
        }
        else
        {
            target = Safe(() => _source.TargetAt(click.X, click.Y));
            if (target is not null && IsOwnRecordingControl(target))
            {
                // The click that stops the recording is not part of the recording.
                return;
            }
            if (target is not null && click.Pid != 0 && target.Pid != 0 && target.Pid != click.Pid)
            {
                target = null;
                lost = ChangedMarker;
            }
        }

        var suffix = late ? " " + LateMarker : "";
        Func<string, RecordedStep> builder;
        if (lost is not null)
        {
            // Scope from what the hook saw (process id, window class): a closed Pioneer window is still Pioneer activity.
            if (!RecorderScope.InScope(click.Pid, Array.Empty<int>(), click.WindowClass, _source.SelfPid, IsPioneerPid))
            {
                MarkOther(click.OffsetMs);
                _lastLeftClick = null;
                return;
            }
            FlushPending();
            var proc = ProcInfo(click.Pid).Name;
            var cls = DiagnoseSanitizer.ClassName(click.WindowClass);
            var offset = click.OffsetMs;
            builder = w => RecordedStep.Plain(offset, $"click {w} proc={proc} win={cls} {lost}{suffix}");
        }
        else
        {
            if (target is null || !InScope(target))
            {
                MarkOther(click.OffsetMs);
                _lastLeftClick = null;
                return;
            }

            FlushPending();

            // The step is built here, from the raw target, and only its sanitized parts are kept.
            builder = BuildClickStep(click.OffsetMs, target, suffix);
        }
        var word = click.Button == RecMouseButton.Right ? "right" : "left";

        if (click.Button == RecMouseButton.Left &&
            _lastLeftClick is { } last &&
            last.Index == _steps.Count - 1 &&
            click.OffsetMs - last.Offset <= DoubleClickMs &&
            Math.Abs(click.X - last.X) <= DoubleClickPixels &&
            Math.Abs(click.Y - last.Y) <= DoubleClickPixels &&
            _lastClickBuilder is not null)
        {
            lock (_steps) _steps[last.Index] = _lastClickBuilder("double");
            _lastLeftClick = null;
            _lastClickBuilder = null;
            return;
        }

        if (!Add(builder(word))) return;
        if (click.Button == RecMouseButton.Left)
        {
            _lastLeftClick = (_steps.Count - 1, click.OffsetMs, click.X, click.Y);
            _lastClickBuilder = builder;
        }
        else
        {
            _lastLeftClick = null;
            _lastClickBuilder = null;
        }
    }

    /// <summary>Rx Verify's own stop controls (the red pill window, the Record/Stop buttons): never part of the recording.</summary>
    private bool IsOwnRecordingControl(RecTarget t) =>
        (t.TopHwnd != 0 && _isIgnoredWindow(t.TopHwnd)) ||
        t.AutomationId == RecorderIds.Pill || t.AutomationId == RecorderIds.RecordButton;

    /// <summary>Returns a function that makes the click step for a given button word ("left", "right", "double").</summary>
    private Func<string, RecordedStep> BuildClickStep(long offset, RecTarget t, string suffix)
    {
        var proc = ProcInfo(t.Pid).Name;
        var win = DiagnoseSanitizer.ClassName(t.TopClass);
        var type = DiagnoseSanitizer.EnumName(t.ControlType);
        var cls = DiagnoseSanitizer.ClassName(t.ClassName);
        var id = DiagnoseSanitizer.AutomationId(t.AutomationId);
        var path = AncestorPath(t.Ancestors);

        // The label rule runs on the raw name right here; only the kept name (if any) and the length survive.
        // Names are only ever kept for Pioneer's own controls: not another app, not Rx Verify, not a common dialog (#32770).
        var pioneerControl = ProcInfo(t.Pid).IsPioneer &&
            !string.Equals(t.TopClass, RecorderScope.FileDialogClass, StringComparison.Ordinal);
        var kept = RecorderLabelRule.Keep(_includeNames, pioneerControl, t.ControlType, t.Ancestors, t.Name);
        var labelLength = t.Name?.Length ?? 0;

        return word => new RecordedStep(
            offset,
            $"click {word} proc={proc} win={win} {type} class={cls} id={id} path={path}{suffix}",
            kept,
            labelLength);
    }

    private static string AncestorPath(IReadOnlyList<RecAncestor> ancestors)
    {
        if (ancestors.Count == 0) return "-";
        var nearest = ancestors.Take(MaxPathDepth).Reverse().ToList(); // outermost first
        var sb = new StringBuilder();
        if (ancestors.Count > MaxPathDepth) sb.Append("…/");
        for (var i = 0; i < nearest.Count; i++)
        {
            if (i > 0) sb.Append('/');
            sb.Append(DiagnoseSanitizer.EnumName(nearest[i].ControlType));
            var id = DiagnoseSanitizer.AutomationId(nearest[i].AutomationId);
            if (id != "-") sb.Append('#').Append(id);
        }
        return sb.ToString();
    }

    // ---- keys ----

    private void OnKey(RawKey key)
    {
        var target = Safe(() => _source.FocusedTarget());
        if (target is null || !InScope(target))
        {
            MarkOther(key.OffsetMs);
            return;
        }
        if (IsOwnRecordingControl(target)) return;

        FlushPending();
        _lastLeftClick = null;
        var proc = ProcInfo(target.Pid).Name;
        var win = DiagnoseSanitizer.ClassName(target.TopClass);
        var type = DiagnoseSanitizer.EnumName(target.ControlType);
        var id = DiagnoseSanitizer.AutomationId(target.AutomationId);
        Add(RecordedStep.Plain(key.OffsetMs, $"key {SafeKeyName(key.Name)} proc={proc} win={win} in {type} id={id}"));
    }

    /// <summary>Key names are made by <see cref="KeyClassifier"/> from a fixed list; anything else is dropped to "?".</summary>
    private static string SafeKeyName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 40) return "?";
        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '+')) return "?";
        }
        return name;
    }

    // ---- typing ----

    private void OnTyped(RawTyped typed)
    {
        var target = Safe(() => _source.FocusedTarget());
        if (target is null || !InScope(target))
        {
            MarkOther(typed.OffsetMs);
            return;
        }
        if (IsOwnRecordingControl(target)) return;

        var type = DiagnoseSanitizer.EnumName(target.ControlType);
        var id = DiagnoseSanitizer.AutomationId(target.AutomationId);

        if (_typing is { } run && run.ControlType == type && run.Id == id)
        {
            _typing = (run.Offset, run.Count + 1, type, id);
            return;
        }

        FlushPending();
        _lastLeftClick = null;
        _typing = (typed.OffsetMs, 1, type, id);
    }

    // ---- windows ----

    private void OnWindow(RawWindow w)
    {
        if (_isIgnoredWindow(w.Hwnd)) return;
        var info = Safe(() => _source.Window(w.Hwnd));
        if (info is null)
        {
            // A window that is already gone (it closed before it could be read): nothing to say about it.
            return;
        }
        if (!InScope(info.Pid, info.OwnerPids, info.Class))
        {
            MarkOther(w.OffsetMs);
            return;
        }

        FlushPending();
        _lastLeftClick = null;
        var change = w.Change switch
        {
            RecWindowChange.Opened => "opened",
            RecWindowChange.Closed => "closed",
            _ => "foreground"
        };
        var owner = info.HasOwner ? DiagnoseSanitizer.ClassName(info.OwnerClass) : "none";
        Add(RecordedStep.Plain(w.OffsetMs,
            $"window {change} proc={ProcInfo(info.Pid).Name} class={DiagnoseSanitizer.ClassName(info.Class)}" +
            $" belongsTo={owner} title={DiagnoseSanitizer.HiddenLength(info.TitleLength)}"));
    }

    // ---- shared ----

    private void MarkOther(long offset)
    {
        _lastLeftClick = null;
        if (_typing is not null) FlushPending();
        _otherSince ??= offset;
    }

    private void FlushPending()
    {
        if (_typing is { } run)
        {
            _typing = null;
            Add(RecordedStep.Plain(run.Offset, $"typed {run.Count} chars into {run.ControlType} id={run.Id}"));
        }
        if (_otherSince is { } since)
        {
            _otherSince = null;
            Add(RecordedStep.Plain(since, OtherAppLine));
        }
    }

    private bool Add(RecordedStep step)
    {
        lock (_steps)
        {
            if (_steps.Count >= MaxSteps)
            {
                Capped = true;
                return false;
            }
            _steps.Add(step);
            return true;
        }
    }

    private bool InScope(RecTarget t) => InScope(t.Pid, t.OwnerPids, t.TopClass);

    private bool InScope(int pid, IReadOnlyList<int> ownerPids, string? topClass) =>
        RecorderScope.InScope(pid, ownerPids, topClass, _source.SelfPid, IsPioneerPid);

    private (string Name, bool IsPioneer) ProcInfo(int pid)
    {
        if (pid == 0) return ("-", false);
        if (_processes.TryGetValue(pid, out var known)) return known;

        (string Name, bool IsPioneer) entry;
        try
        {
            var raw = _source.ProcessName(pid);
            entry = (DiagnoseSanitizer.ProcessName(raw),
                !string.IsNullOrEmpty(raw) && _pioneerProcessNames.Any(n => string.Equals(n, raw, StringComparison.OrdinalIgnoreCase)));
        }
        catch
        {
            entry = ("-", false);
        }
        _processes[pid] = entry;
        return entry;
    }

    private static T? Safe<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch { return null; }
    }
}
