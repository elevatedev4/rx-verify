using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using RxVerifyOverlay.Uia;

namespace RxVerifyOverlay.Diagnose;

/// <summary>What a capture produced: report lines (structure only) and a few counts for the preview.</summary>
public sealed record DiagnoseCaptureResult(IReadOnlyList<string> Lines, int WindowCount, int WalkedWindowCount, int NodeCount, bool Stopped);

/// <summary>
/// "Diagnose" capture: Pioneer's window structure at the moment of a problem, with ALL
/// visible text replaced by its length. Lists every visible top-level window (hwnd, class,
/// process, pid, owner, bounds, enabled, foreground) and, for every window in a Pioneer
/// process AND every window owned by a Pioneer window (a Save As dialog, say), walks the
/// full child tree twice: the Win32 child windows and the UI Automation tree (depth cap
/// <see cref="MaxDepth"/>, node cap <see cref="MaxNodes"/> per tree).
///
/// PRIVACY (Will, G-Q9: "I don't want you to be sending patient info anywhere"): the lines
/// built here are the only thing that ever leaves this class. Every raw text read from the
/// desktop goes through <see cref="DiagnoseSanitizer"/> in the same expression, so no raw
/// string is held in a field or a local that lives past that expression, written to a
/// file, or shown. Titles, UIA Name/Value/HelpText/ItemStatus (so also grid cells, edit
/// contents and file paths) become "&lt;hidden, N chars&gt;"; AutomationId is kept only if it
/// is a code-style identifier with no run of 3+ digits.
///
/// Pure (reads through <see cref="IDiagnoseSource"/>), so it is unit tested with fake
/// trees full of fake patient-like strings.
/// </summary>
public sealed class DiagnoseCapture
{
    public const int MaxDepth = 12;
    public const int MaxNodes = 3000;
    private const int MaxOwnerChain = 8;

    private readonly IDiagnoseSource _source;
    private readonly IReadOnlyCollection<string> _pioneerProcessNames;

    /// <summary>pid to (sanitized process name, is it a Pioneer process). Only the sanitized name and a bool are kept.</summary>
    private readonly Dictionary<int, (string Name, bool IsPioneer)> _processes = new();

    private int _nodeTotal;

    /// <summary>
    /// The date controls of PioneerRx's edit panel the engine depends on (C2 written-from-Expire
    /// and Available-for-fill). The Diagnose report states, per id, whether it was found.
    /// uxAvailableDate is a best guess; a run on the work PC shows the real id in DATE-LIKE IDS.
    /// </summary>
    private static readonly string[] DateControlIds =
    {
        FieldMap.EnteredWrittenDateId,
        FieldMap.EnteredExpirationDateId,
        FieldMap.EnteredAvailableDateId,
    };

    /// <summary>Sanitized (code-style) AutomationIds that look like a date control. Ids only, never text.</summary>
    private static readonly Regex DateLikeId = new("(?<!up)date|expir|avail|written|dnf", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>Distinct sanitized AutomationIds seen in the UIA walks that match <see cref="DateLikeId"/>.</summary>
    private readonly SortedSet<string> _dateLikeIds = new(StringComparer.Ordinal);

    /// <summary>Sanitized (code-style) AutomationIds that look like an NDC/UPC control, so the entered NDC can be wired later. Ids only.</summary>
    private static readonly Regex NdcLikeId = new("ndc|upc", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>Distinct sanitized AutomationIds seen in the UIA walks that match <see cref="NdcLikeId"/>.</summary>
    private readonly SortedSet<string> _ndcLikeIds = new(StringComparer.Ordinal);

    public DiagnoseCapture(IDiagnoseSource source, IReadOnlyCollection<string> pioneerProcessNames)
    {
        _source = source;
        _pioneerProcessNames = pioneerProcessNames;
    }

    public DiagnoseCaptureResult Run(CancellationToken ct = default)
    {
        var lines = new List<string>();
        _nodeTotal = 0;
        _dateLikeIds.Clear();
        _ndcLikeIds.Clear();
        var stopped = false;

        IReadOnlyList<long> windows;
        try { windows = _source.VisibleTopLevelWindows(); }
        catch { windows = Array.Empty<long>(); }

        // 1. Every visible top-level window.
        var walk = new List<(long Hwnd, bool Foreground, bool OwnedByPioneer, int Order)>();
        var windowLines = new List<string>();
        for (var i = 0; i < windows.Count; i++)
        {
            var hwnd = windows[i];
            var pid = Safe(() => _source.WindowPid(hwnd), 0);
            var (procName, isPioneer) = Process(pid);
            var owner = Safe(() => _source.WindowOwner(hwnd), 0L);
            var ownerPid = owner != 0 ? Safe(() => _source.WindowPid(owner), 0) : 0;
            var foreground = Safe(() => _source.IsForeground(hwnd), false);
            var ownedByPioneer = !isPioneer && IsOwnedByPioneer(owner);
            var willWalk = isPioneer || ownedByPioneer;

            windowLines.Add(
                $"W {Hex(hwnd)} class={DiagnoseSanitizer.ClassName(Safe(() => _source.WindowClass(hwnd), null))} proc={procName} pid={pid}" +
                $" belongsTo={(owner == 0 ? "none" : $"{Hex(owner)} pid={ownerPid}")}" +
                $" title={DiagnoseSanitizer.HiddenLength(Safe(() => _source.WindowTitleLength(hwnd), 0))}" +
                $" bounds={Safe(() => _source.WindowBounds(hwnd), default)}" +
                $" enabled={YesNo(Safe(() => _source.WindowEnabled(hwnd), true))} fg={YesNo(foreground)} walk={YesNo(willWalk)}");

            if (willWalk) walk.Add((hwnd, foreground, ownedByPioneer, i));
        }

        lines.Add($"WINDOWS: {windows.Count} visible top-level, {walk.Count} walked (Pioneer process, or opened by a Pioneer window)");
        lines.AddRange(windowLines);

        // The date-control summary is filled in after the walks but sits here, ahead of the
        // trees, so trimming a very large capture from the end never drops it.
        var summaryAt = lines.Count;

        // 2. Trees. The foreground window and Pioneer-owned dialogs come first: if a very
        //    large capture has to be trimmed to fit, the end of the report is what goes.
        foreach (var w in walk.OrderBy(w => w.Foreground ? 0 : 1).ThenBy(w => w.OwnedByPioneer ? 0 : 1).ThenBy(w => w.Order))
        {
            if (ct.IsCancellationRequested) { stopped = true; break; }

            lines.Add($"TREE {Hex(w.Hwnd)}");
            lines.Add("WIN32 depth class hwnd title bounds [dis] [hid] kids");
            if (WalkWin32(w.Hwnd, 0, lines, ct, new Counter())) stopped = true;

            lines.Add("UIA depth ControlType class id bounds [dis] [off] kids [pat] [name/value/help/status]");
            IDiagnoseUiaNode? root = null;
            try { root = _source.UiaRoot(w.Hwnd); } catch { /* UIA unavailable for this window */ }
            if (root is null) lines.Add("(UIA: no element for this window)");
            else if (WalkUia(root, 0, lines, ct, new Counter())) stopped = true;

            if (stopped) break;
        }

        lines.InsertRange(summaryAt, DateControlSummary(walk.Count));

        if (stopped) lines.Add("(capture stopped early: time budget reached; the rest is not listed)");
        return new DiagnoseCaptureResult(lines, windows.Count, walk.Count, _nodeTotal, stopped);
    }

    private sealed class Counter { public int Nodes; public bool CapNoted; }

    /// <summary>Id-only summary of the edit panel's date controls: found / NOT FOUND per expected id, plus every date-like id seen.</summary>
    private IEnumerable<string> DateControlSummary(int walkedWindows)
    {
        var parts = DateControlIds.Select(id => $"{id}={(_dateLikeIds.Contains(id) ? "found" : "NOT FOUND")}");
        yield return $"DATE CONTROLS (AutomationIds only, from {walkedWindows} walked window(s), {_nodeTotal} nodes; a node cap can hide a control): {string.Join(" ", parts)}";
        yield return "DATE-LIKE IDS: " + (_dateLikeIds.Count == 0 ? "(none)" : string.Join(" ", _dateLikeIds));
        yield return "NDC CONTROLS (AutomationIds only): " + (_ndcLikeIds.Count == 0 ? "none found" : $"found {string.Join(" ", _ndcLikeIds)}");
    }

    /// <summary>Returns true when the walk was cut short by cancellation.</summary>
    private bool WalkWin32(long hwnd, int depth, List<string> lines, CancellationToken ct, Counter counter)
    {
        if (ct.IsCancellationRequested) return true;
        if (counter.Nodes >= MaxNodes) return NoteCap(lines, counter);

        // The tree root is the window itself (already described in the window list); list its children.
        IReadOnlyList<long> kids;
        try { kids = _source.ChildWindows(hwnd); }
        catch { kids = Array.Empty<long>(); }

        if (depth == 0 && kids.Count == 0) { lines.Add("(no Win32 child windows)"); return false; }

        foreach (var child in kids)
        {
            if (ct.IsCancellationRequested) return true;
            if (counter.Nodes >= MaxNodes) return NoteCap(lines, counter);
            counter.Nodes++;
            _nodeTotal++;

            IReadOnlyList<long> grandKids;
            try { grandKids = _source.ChildWindows(child); }
            catch { grandKids = Array.Empty<long>(); }

            var line =
                $"{depth + 1} {DiagnoseSanitizer.ClassName(Safe(() => _source.WindowClass(child), null))} {Hex(child)}" +
                $" title={DiagnoseSanitizer.HiddenLength(Safe(() => _source.WindowTitleLength(child), 0))}" +
                $" b={Safe(() => _source.WindowBounds(child), default)}" +
                (Safe(() => _source.WindowEnabled(child), true) ? "" : " dis") +
                (Safe(() => _source.WindowVisible(child), true) ? "" : " hid") +
                $" kids={grandKids.Count}";
            if (depth + 1 >= MaxDepth && grandKids.Count > 0) line += " (depth cap)";
            lines.Add(line);

            if (depth + 1 < MaxDepth && grandKids.Count > 0 && WalkWin32(child, depth + 1, lines, ct, counter)) return true;
        }
        return false;
    }

    /// <summary>Returns true when the walk was cut short by cancellation.</summary>
    private bool WalkUia(IDiagnoseUiaNode node, int depth, List<string> lines, CancellationToken ct, Counter counter)
    {
        if (ct.IsCancellationRequested) return true;
        if (counter.Nodes >= MaxNodes) return NoteCap(lines, counter);
        counter.Nodes++;
        _nodeTotal++;

        IReadOnlyList<IDiagnoseUiaNode> kids;
        try { kids = node.Children(); }
        catch { kids = Array.Empty<IDiagnoseUiaNode>(); }

        var patterns = Safe(() => node.Patterns, Array.Empty<string>());
        var sanitizedId = DiagnoseSanitizer.AutomationId(Safe(() => node.AutomationId, null));
        if (sanitizedId.Length > 0 && sanitizedId[0] != '<' && sanitizedId != "-")
        {
            if (DateLikeId.IsMatch(sanitizedId)) _dateLikeIds.Add(sanitizedId);
            if (NdcLikeId.IsMatch(sanitizedId)) _ndcLikeIds.Add(sanitizedId);
        }
        var line =
            $"{depth} {DiagnoseSanitizer.EnumName(Safe(() => node.ControlType, null))}" +
            $" class={DiagnoseSanitizer.ClassName(Safe(() => node.ClassName, null))}" +
            $" id={sanitizedId}" +
            $" b={Safe(() => node.Bounds, default)}" +
            (Safe(() => node.Enabled, true) ? "" : " dis") +
            (Safe(() => node.Offscreen, false) ? " off" : "") +
            $" kids={kids.Count}";
        if (depth >= MaxDepth && kids.Count > 0) line += " (depth cap)";
        if (patterns.Count > 0) line += " pat=" + string.Join(",", patterns.Select(DiagnoseSanitizer.EnumName));
        line += DiagnoseSanitizer.HiddenProperty("name", Safe(() => node.Name, null));
        line += DiagnoseSanitizer.HiddenProperty("value", Safe(() => node.Value, null));
        line += DiagnoseSanitizer.HiddenProperty("help", Safe(() => node.HelpText, null));
        line += DiagnoseSanitizer.HiddenProperty("status", Safe(() => node.ItemStatus, null));
        lines.Add(line);

        if (depth >= MaxDepth) return false;
        foreach (var child in kids)
        {
            if (WalkUia(child, depth + 1, lines, ct, counter)) return true;
        }
        return false;
    }

    private static bool NoteCap(List<string> lines, Counter counter)
    {
        if (!counter.CapNoted)
        {
            counter.CapNoted = true;
            lines.Add($"(node cap {MaxNodes} reached; remaining nodes of this tree not listed)");
        }
        return false;
    }

    private (string Name, bool IsPioneer) Process(int pid)
    {
        if (pid == 0) return ("-", false);
        if (_processes.TryGetValue(pid, out var known)) return known;

        // The raw name is compared and sanitized right here; only the sanitized form and the verdict are kept.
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

    private bool IsOwnedByPioneer(long owner)
    {
        for (var i = 0; owner != 0 && i < MaxOwnerChain; i++)
        {
            var ownerPid = Safe(() => _source.WindowPid(owner), 0);
            if (Process(ownerPid).IsPioneer) return true;
            var next = Safe(() => _source.WindowOwner(owner), 0L);
            if (next == owner) break;
            owner = next;
        }
        return false;
    }

    private static T Safe<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch { return fallback; }
    }

    private static string Hex(long hwnd) => $"0x{hwnd:X}";

    private static string YesNo(bool value) => value ? "yes" : "no";
}
