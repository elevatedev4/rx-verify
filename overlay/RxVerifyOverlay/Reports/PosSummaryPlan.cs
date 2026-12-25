using System;
using System.Collections.Generic;
using System.Linq;

namespace RxVerifyOverlay.Reports;

// POS Summary, read off Will's macro ("POS sales.mex", loop "Run POS reports").
// Will (HQ W-Q9, 2026-11-11): "The macro file has all the keystrokes and
// clicks that are used." The loop has NO navigation before its first key:
// it types straight away, and its last step waits for a window titled
// "Search Drawers" before the next day. So the start screen is the
// "Search Drawers" window, already open. Per day:
//   <ALT> <TAB> <TAB> <date> <TAB> <date> <ALT>o <ARROW DOWN> <ENTER>
//   -> a Save As appears ("Save as"): file name POS_<mm-dd-yy>, Save,
//      "Confirm Save As" -> overwrite, then the "Sales Summary Report"
//      window is closed (<ALT><F4>) and "Search Drawers" is waited for.
// Everything here is pure (no UIA / Win32) and unit tested.

public enum PosKey
{
    Alt,
    Tab,
    TypeDate,
    AltO,
    ArrowDown,
    Enter
}

/// <summary>Which window must be the OS foreground window right before a key is sent.</summary>
public enum PosForegroundRule
{
    /// <summary>The verified "Search Drawers" window itself (title re-checked).</summary>
    SearchDrawersWindow,

    /// <summary>
    /// The Search Drawers window, OR a NEW Pioneer window (not in the
    /// baseline taken before Alt+o) that is not Pioneer's main window - the
    /// menu popup Alt+o opens. Never the main window, never a window that
    /// was already there.
    /// </summary>
    SearchDrawersOrNewPioneerWindow
}

/// <summary>Why a window was accepted as "Search Drawers" (W-T98): its own pid is Pioneer's, it is owned by a Pioneer window, or its process has Pioneer's executable name.</summary>
public enum SearchDrawersMatchRule
{
    Pid,
    Owner,
    ProcessName
}

public readonly record struct SearchDrawersMatch(SaveAsCandidate Window, SearchDrawersMatchRule Rule);

public readonly record struct PosKeyStep(PosKey Key, string? Text, PosForegroundRule Rule, int SettleMs);

public static class PosSummaryPlan
{
    public const string SearchDrawersTitle = "Search Drawers";
    public const string ReportWindowTitle = "Sales Summary Report";

    /// <summary>What the user is told when the start screen is not open. Plain words, no window titles from the machine.</summary>
    public const string OpenSearchDrawersMessage =
        "POS Summary starts on Pioneer's Search Drawers screen. Open Search Drawers and leave it in front, then run again. Nothing was sent to Pioneer.";

    /// <summary>
    /// W-T98: the pre-run message when POS Summary is ticked and Search
    /// Drawers is not open. Shown in a dialog on the Reports window and logged;
    /// it is a request, not a failure (nothing was sent, no day counted).
    /// </summary>
    public const string OpenSearchDrawersFirstMessage =
        "Open Pioneer's Search Drawers screen, then click Run daily.";

    /// <summary>The log line that goes with the dialog.</summary>
    public const string OpenSearchDrawersFirstLogLine =
        "POS Summary starts on Pioneer's Search Drawers screen and it is not open. Open Search Drawers, then click Run daily again. Nothing was sent to Pioneer; this is not counted as a failure.";

    /// <summary>
    /// One log line describing Pioneer's visible top-level windows by class and
    /// title LENGTH only (never a title), so a "Search Drawers not found" can
    /// be diagnosed from the log: which windows existed and how long their
    /// titles were (the title "Search Drawers" is <see cref="SearchDrawersTitle"/>.Length characters).
    /// </summary>
    public static string DescribePioneerWindows(IReadOnlyList<SaveAsCandidate> all, int pioneerProcessId, IntPtr foregroundHandle)
    {
        var mine = all
            .Where(c => c.IsVisible && c.Handle != IntPtr.Zero && SaveAsDialogMatcher.BelongsToPioneer(c, pioneerProcessId))
            .ToList();
        if (mine.Count == 0) return "Search Drawers check: no visible Pioneer window found at all.";

        var parts = mine.Select(c => $"class='{c.ClassName}' title_len={c.Title?.Length ?? 0}{(c.Handle == foregroundHandle ? " (foreground)" : string.Empty)}");
        return $"Search Drawers check: no Pioneer window titled like it ({SearchDrawersTitle.Length}-character title expected). Pioneer windows: {string.Join("; ", parts)}.";
    }

    /// <summary>The macro's keys for one day, in order, with its 100 ms waits after each date.</summary>
    public static IReadOnlyList<PosKeyStep> BuildKeys(DateTime day)
    {
        var date = DailySalesPlan.DateText(day);
        return new[]
        {
            new PosKeyStep(PosKey.Alt, null, PosForegroundRule.SearchDrawersWindow, 100),
            new PosKeyStep(PosKey.Tab, null, PosForegroundRule.SearchDrawersWindow, 100),
            new PosKeyStep(PosKey.Tab, null, PosForegroundRule.SearchDrawersWindow, 100),
            new PosKeyStep(PosKey.TypeDate, date, PosForegroundRule.SearchDrawersWindow, 100),
            new PosKeyStep(PosKey.Tab, null, PosForegroundRule.SearchDrawersWindow, 100),
            new PosKeyStep(PosKey.TypeDate, date, PosForegroundRule.SearchDrawersWindow, 100),
            new PosKeyStep(PosKey.AltO, null, PosForegroundRule.SearchDrawersWindow, 100),
            new PosKeyStep(PosKey.ArrowDown, null, PosForegroundRule.SearchDrawersOrNewPioneerWindow, 100),
            new PosKeyStep(PosKey.Enter, null, PosForegroundRule.SearchDrawersOrNewPioneerWindow, 100)
        };
    }

    /// <summary>
    /// May a key be sent right now? <paramref name="foreground"/> is the OS
    /// foreground window (null when unknown/invisible). The Search Drawers
    /// window qualifies only while its title still reads "Search Drawers"
    /// (<paramref name="drawersTitleStillMatches"/>) - so even when that
    /// screen IS Pioneer's main window, no key goes to it once the screen
    /// has changed. For the menu keys a NEW non-main Pioneer window (the
    /// popup Alt+o opened) also qualifies. Pioneer's main window never
    /// qualifies on any other basis.
    /// </summary>
    public static bool KeyTargetAllowed(
        PosForegroundRule rule, SaveAsCandidate? foreground, IntPtr drawersHandle, bool drawersTitleStillMatches,
        IntPtr mainHandle, int pioneerProcessId, IReadOnlyCollection<IntPtr>? baselineHandles)
    {
        if (foreground is null) return false;
        var fg = foreground.Value;
        if (fg.Handle == IntPtr.Zero || !fg.IsVisible) return false;

        if (drawersHandle != IntPtr.Zero && fg.Handle == drawersHandle) return drawersTitleStillMatches;
        if (rule == PosForegroundRule.SearchDrawersWindow) return false;

        if (!SaveAsDialogMatcher.BelongsToPioneer(fg, pioneerProcessId)) return false;
        if (mainHandle != IntPtr.Zero && fg.Handle == mainHandle) return false;
        return baselineHandles is not null && !baselineHandles.Contains(fg.Handle);
    }

    public static bool TitleContains(string? title, string needle) =>
        !string.IsNullOrEmpty(title) && title.Contains(needle, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The "Search Drawers" window: visible, Pioneer pid or owner, title
    /// contains "Search Drawers". The foreground one wins, then enumeration
    /// order. Null when it is not open. The title is only compared, never logged.
    /// </summary>
    public static SaveAsCandidate? FindSearchDrawers(IReadOnlyList<SaveAsCandidate> all, int pioneerProcessId, IntPtr foregroundHandle) =>
        FindSearchDrawersMatch(all, pioneerProcessId, foregroundHandle)?.Window;

    /// <summary>
    /// W-T98: same search as <see cref="FindSearchDrawers"/>, plus the rule that
    /// matched. The window may live in a different process than the one
    /// FindMainWindow picked (Will's log: Pioneer pid 27712, Search Drawers
    /// pid 24036), so a window whose process is neither Pioneer's pid nor
    /// owned by a Pioneer window still qualifies when its process has the
    /// SAME executable name as Pioneer's. Preference: Pioneer pid / owner
    /// (the foreground one first) over the process-name rule; a window from
    /// any other app is never matched, whatever its title.
    /// </summary>
    public static SearchDrawersMatch? FindSearchDrawersMatch(IReadOnlyList<SaveAsCandidate> all, int pioneerProcessId, IntPtr foregroundHandle)
    {
        var pioneerName = PioneerProcessName(all, pioneerProcessId);

        var matches = new List<SearchDrawersMatch>();
        foreach (var c in all)
        {
            if (!c.IsVisible || c.Handle == IntPtr.Zero || !TitleContains(c.Title, SearchDrawersTitle)) continue;

            SearchDrawersMatchRule? rule = null;
            if (pioneerProcessId != 0 && c.ProcessId == pioneerProcessId) rule = SearchDrawersMatchRule.Pid;
            else if (SaveAsDialogMatcher.BelongsToPioneer(c, pioneerProcessId)) rule = SearchDrawersMatchRule.Owner;
            else if (pioneerName is not null && string.Equals(c.ProcessName, pioneerName, StringComparison.OrdinalIgnoreCase)) rule = SearchDrawersMatchRule.ProcessName;

            if (rule is { } r) matches.Add(new SearchDrawersMatch(c, r));
        }

        if (matches.Count == 0) return null;

        // Pioneer-owned (pid / owner) beats the process-name rule; within a tier the foreground window wins, then enumeration order.
        var tier = matches.Any(m => m.Rule != SearchDrawersMatchRule.ProcessName)
            ? matches.Where(m => m.Rule != SearchDrawersMatchRule.ProcessName).ToList()
            : matches;
        foreach (var m in tier)
        {
            if (foregroundHandle != IntPtr.Zero && m.Window.Handle == foregroundHandle) return m;
        }

        return tier[0];
    }

    /// <summary>The executable name of Pioneer's own process, read off any enumerated window of that pid (null when unknown).</summary>
    private static string? PioneerProcessName(IReadOnlyList<SaveAsCandidate> all, int pioneerProcessId)
    {
        if (pioneerProcessId == 0) return null;
        foreach (var c in all)
        {
            if (c.ProcessId == pioneerProcessId && !string.IsNullOrWhiteSpace(c.ProcessName)) return c.ProcessName;
        }

        return null;
    }

    /// <summary>Log text for the rule that matched, e.g. "rule=process-name".</summary>
    public static string DescribeRule(SearchDrawersMatchRule rule) => rule switch
    {
        SearchDrawersMatchRule.Pid => "pid",
        SearchDrawersMatchRule.Owner => "owner",
        _ => "process-name"
    };

    /// <summary>
    /// The "Sales Summary Report" window that the POS export left behind:
    /// visible, Pioneer pid or owner, title contains the report name, NEW
    /// since the baseline, and not one of the excluded handles (main window,
    /// Search Drawers). The window the macro closes with Alt+F4.
    /// </summary>
    public static SaveAsCandidate? FindReportWindow(
        IReadOnlyList<SaveAsCandidate> all, int pioneerProcessId,
        IReadOnlyCollection<IntPtr>? baselineHandles, IReadOnlyCollection<IntPtr>? excludedHandles)
    {
        foreach (var c in all)
        {
            if (!c.IsVisible || c.Handle == IntPtr.Zero) continue;
            if (!SaveAsDialogMatcher.BelongsToPioneer(c, pioneerProcessId)) continue;
            if (excludedHandles is not null && excludedHandles.Contains(c.Handle)) continue;
            if (baselineHandles is null || baselineHandles.Contains(c.Handle)) continue;
            if (!TitleContains(c.Title, ReportWindowTitle)) continue;
            return c;
        }

        return null;
    }
}
