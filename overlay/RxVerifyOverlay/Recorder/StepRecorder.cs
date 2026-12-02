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
    public const string FileDialogClass = "#32770";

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

    public StepRecorder(IRecorderSource source, IReadOnlyCollection<string> pioneerProcessNames, bool includeNames, Func<long, bool>? isIgnoredWindow = null)
    {
        _source = source;
        _pioneerProcessNames = pioneerProcessNames;
        _includeNames = includeNames;
        _isIgnoredWindow = isIgnoredWindow ?? (_ => false);
    }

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
        }
    }

    /// <summary>Flushes the pending typing/other-app line and returns every step.</summary>
    public IReadOnlyList<RecordedStep> Finish()
    {
        FlushPending();
        return _steps.ToList();
    }

    // ---- clicks ----

    private void OnClick(RawClick click)
    {
        var target = Safe(() => _source.TargetAt(click.X, click.Y));
        if (target is not null && IsOwnRecordingControl(target))
        {
            // The click that stops the recording is not part of the recording.
            return;
        }

        if (target is null || !InScope(target))
        {
            MarkOther(click.OffsetMs);
            _lastLeftClick = null;
            return;
        }

        FlushPending();

        // The step is built here, from the raw target, and only its sanitized parts are kept.
        var builder = BuildClickStep(click.OffsetMs, target);
        var word = click.Button == RecMouseButton.Right ? "right" : "left";

        if (click.Button == RecMouseButton.Left &&
            _lastLeftClick is { } last &&
            last.Index == _steps.Count - 1 &&
            click.OffsetMs - last.Offset <= DoubleClickMs &&
            Math.Abs(click.X - last.X) <= DoubleClickPixels &&
            Math.Abs(click.Y - last.Y) <= DoubleClickPixels &&
            _lastClickBuilder is not null)
        {
            _steps[last.Index] = _lastClickBuilder("double");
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
    private Func<string, RecordedStep> BuildClickStep(long offset, RecTarget t)
    {
        var proc = ProcInfo(t.Pid).Name;
        var win = DiagnoseSanitizer.ClassName(t.TopClass);
        var type = DiagnoseSanitizer.EnumName(t.ControlType);
        var cls = DiagnoseSanitizer.ClassName(t.ClassName);
        var id = DiagnoseSanitizer.AutomationId(t.AutomationId);
        var path = AncestorPath(t.Ancestors);

        // The label rule runs on the raw name right here; only the kept name (if any) and the length survive.
        var kept = RecorderLabelRule.Keep(_includeNames, t.ControlType, t.Ancestors, t.Name);
        var labelLength = t.Name?.Length ?? 0;

        return word => new RecordedStep(
            offset,
            $"click {word} proc={proc} win={win} {type} class={cls} id={id} path={path}",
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
        if (_steps.Count >= MaxSteps)
        {
            Capped = true;
            return false;
        }
        _steps.Add(step);
        return true;
    }

    private bool InScope(RecTarget t) => InScope(t.Pid, t.OwnerPids, t.TopClass);

    private bool InScope(int pid, IReadOnlyList<int> ownerPids, string? topClass)
    {
        if (pid != 0 && pid == _source.SelfPid) return true;
        if (ProcInfo(pid).IsPioneer) return true;
        foreach (var ownerPid in ownerPids)
        {
            if (ProcInfo(ownerPid).IsPioneer) return true;
        }
        return string.Equals(topClass, FileDialogClass, StringComparison.Ordinal);
    }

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
