using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace RxVerifyOverlay.Reports;

// W-T92 round 8 (Will, 2026-10-20, verbatim: "It successfully ran the
// report and made it to the save as screen. It just neeeded to write a
// filename and save it, then close the report."). Everything in this
// file is the PURE half of the Save As step - plain data in, plain
// decision out, no FlaUI/UIA/Win32 - so it can be unit tested on any OS
// (RxVerifyOverlay.Tests/Reports/SaveAsDialogTests.cs). The impure half
// (EnumWindows, UIA descendants, SetValue/WM_SETTEXT, clicking Save)
// lives in PioneerReportDriver.SaveAsAndVerify.
/// <summary>
/// One enumerated top-level window, built from raw Win32 EnumWindows (NOT
/// the FlaUI desktop-children list: owned dialogs are not reliably listed
/// there - the same gap round 6 found for the Report Parameters popup).
/// <paramref name="OwnerHandle"/>/<paramref name="OwnerProcessId"/> are the
/// GW_OWNER window and its process, so a dialog that lives in another
/// process but is OWNED by a Pioneer window still counts as Pioneer's.
/// <paramref name="ProcessName"/> is the executable name of <paramref name="ProcessId"/>
/// (no path, no extension) when the enumerator could read it, else null; only
/// the Search Drawers detector uses it (W-T98).
/// </summary>
public readonly record struct SaveAsCandidate(
    string Title,
    string ClassName,
    int ProcessId,
    IntPtr Handle,
    IntPtr OwnerHandle,
    int OwnerProcessId,
    bool IsVisible,
    string? ProcessName = null);

/// <summary>How strongly a window looks like the Save As dialog. Lower is better.</summary>
public enum SaveAsMatchTier
{
    /// <summary>Not a candidate at all (invisible, or not Pioneer's by pid/owner, or no title/class evidence).</summary>
    None = 0,

    /// <summary>Standard dialog class (#32770) AND a title containing "Save" or "Export".</summary>
    Strong = 1,

    /// <summary>Standard dialog class (#32770) with any other title (localized, empty) - only usable once a File name edit is confirmed inside it.</summary>
    DialogClass = 2,

    /// <summary>A non-#32770 window whose title contains "Save" or "Export" - last resort, again only usable once a File name edit is confirmed.</summary>
    TitleOnly = 3
}

public static class SaveAsDialogMatcher
{
    /// <summary>The window class of every standard Windows dialog, including the common Save/Open dialogs and MessageBox.</summary>
    public const string DialogClassName = "#32770";

    public static bool TitleLooksLikeSaveDialog(string? title)
    {
        if (string.IsNullOrEmpty(title)) return false;
        return title.Contains("Save", StringComparison.OrdinalIgnoreCase)
            || title.Contains("Export", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the window's own process OR its owner window's process is Pioneer's. The guard against other apps' dialogs: neither means "not ours", whatever the title says.</summary>
    public static bool BelongsToPioneer(SaveAsCandidate candidate, int pioneerProcessId)
    {
        if (pioneerProcessId == 0) return false;
        return candidate.ProcessId == pioneerProcessId || candidate.OwnerProcessId == pioneerProcessId;
    }

    public static bool IsDialogClass(string? className) =>
        string.Equals(className, DialogClassName, StringComparison.Ordinal);

    public static SaveAsMatchTier Classify(SaveAsCandidate candidate, int pioneerProcessId)
    {
        if (!candidate.IsVisible) return SaveAsMatchTier.None;
        if (candidate.Handle == IntPtr.Zero) return SaveAsMatchTier.None;
        if (!BelongsToPioneer(candidate, pioneerProcessId)) return SaveAsMatchTier.None;

        var titleMatches = TitleLooksLikeSaveDialog(candidate.Title);
        var dialogClass = IsDialogClass(candidate.ClassName);

        if (dialogClass && titleMatches) return SaveAsMatchTier.Strong;
        if (dialogClass) return SaveAsMatchTier.DialogClass;
        if (titleMatches) return SaveAsMatchTier.TitleOnly;
        return SaveAsMatchTier.None;
    }

    /// <summary>
    /// Pioneer-owned candidates worth probing for a File name box, best
    /// first: tier (Strong before DialogClass before TitleOnly), then the OS
    /// foreground window, then enumeration (z-order) order. Never includes
    /// anything Classify says None for (in particular another application's
    /// "Save As"), nor any handle in <paramref name="excludedHandles"/> -
    /// the caller passes Pioneer's main window and the report preview, which
    /// must never be mistaken for the dialog. Every returned candidate
    /// still has to prove itself by containing an identified File name box
    /// (SaveAsFileNameFieldMatcher.MinimumAcceptedScore) before anything is
    /// typed into it.
    /// </summary>
    public static IReadOnlyList<SaveAsCandidate> Rank(
        IReadOnlyList<SaveAsCandidate> candidates, int pioneerProcessId, IntPtr foregroundHandle,
        IReadOnlyCollection<IntPtr>? excludedHandles = null)
    {
        return candidates
            .Where(c => excludedHandles is null || !excludedHandles.Contains(c.Handle))
            .Select((candidate, index) => (candidate, index, tier: Classify(candidate, pioneerProcessId)))
            .Where(x => x.tier != SaveAsMatchTier.None)
            .OrderBy(x => (int)x.tier)
            .ThenBy(x => x.candidate.Handle == foregroundHandle && foregroundHandle != IntPtr.Zero ? 0 : 1)
            .ThenBy(x => x.index)
            .Select(x => x.candidate)
            .ToList();
    }

    /// <summary>
    /// A Pioneer-owned standard dialog other than the Save As dialog
    /// itself that is tied to it: OWNED by the Save As dialog, or titled
    /// "Confirm Save As" (class #32770). An unrelated Pioneer prompt that
    /// merely says "already exists" is never a candidate. The caller still
    /// requires a "Yes" button and IsReplacePrompt before pressing anything.
    /// </summary>
    public static bool IsPossibleOverwritePrompt(SaveAsCandidate candidate, int pioneerProcessId, IntPtr saveAsHandle)
    {
        if (!candidate.IsVisible || candidate.Handle == IntPtr.Zero) return false;
        if (candidate.Handle == saveAsHandle) return false;
        if (!IsDialogClass(candidate.ClassName)) return false;

        // Owned by the confirmed Save As dialog is the strongest tie there is, whichever process that dialog lives in;
        // otherwise the prompt must be Pioneer's (by pid or owner) AND titled "Confirm Save As".
        var ownedBySaveAs = saveAsHandle != IntPtr.Zero && candidate.OwnerHandle == saveAsHandle;
        if (!ownedBySaveAs && !BelongsToPioneer(candidate, pioneerProcessId)) return false;

        return IsTiedToSaveAs(candidate, saveAsHandle);
    }

    /// <summary>Owned by the Save As dialog, or titled exactly "Confirm Save As" (a looser "Confirm Save..." match would also hit e.g. "Confirm Save Changes").</summary>
    public static bool IsTiedToSaveAs(SaveAsCandidate candidate, IntPtr saveAsHandle)
    {
        var ownedBySaveAs = saveAsHandle != IntPtr.Zero && candidate.OwnerHandle == saveAsHandle;
        var exactTitle = string.Equals((candidate.Title ?? string.Empty).Trim(), "Confirm Save As", StringComparison.OrdinalIgnoreCase);
        return ownedBySaveAs || exactTitle;
    }

    /// <summary>
    /// Whether a candidate may be answered Yes: tied to the Save As dialog
    /// (IsTiedToSaveAs) AND its body text says replace / overwrite / already
    /// exists. Title alone is never enough. The caller additionally requires
    /// a Yes button.
    /// </summary>
    public static bool IsReplacePrompt(SaveAsCandidate candidate, IntPtr saveAsHandle, IEnumerable<string> bodyTexts) =>
        IsTiedToSaveAs(candidate, saveAsHandle) && BodySaysReplace(bodyTexts);

    /// <summary>
    /// Whether a window found by Rank may be treated as the Save As dialog
    /// once its contents are known: it must contain an identified File name
    /// box, and unless it is a Strong (#32770 + Save/Export title) match it
    /// must also contain a Save button - so an unrelated Pioneer dialog that
    /// merely has an Edit with id 1001 is never accepted.
    /// </summary>
    public static bool IsAcceptableDialog(SaveAsMatchTier tier, bool hasFileNameBox, bool hasSaveButton)
    {
        if (tier == SaveAsMatchTier.None || !hasFileNameBox) return false;
        return tier == SaveAsMatchTier.Strong || hasSaveButton;
    }

    /// <summary>True when any body text says replace / overwrite / already exists.</summary>
    public static bool BodySaysReplace(IEnumerable<string> bodyTexts)
    {
        foreach (var text in bodyTexts)
        {
            if (string.IsNullOrEmpty(text)) continue;
            if (text.Contains("replace", StringComparison.OrdinalIgnoreCase)
                || text.Contains("overwrite", StringComparison.OrdinalIgnoreCase)
                || text.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// One control inside a candidate dialog, from Win32 EnumChildWindows
/// (which lists EVERY descendant, so an Edit inside a ComboBoxEx32 / ComboBox
/// shows up with that combo as <paramref name="ParentHandle"/>).
/// <paramref name="Text"/> is only used to recognise the Save button; it is
/// never logged. <paramref name="ControlId"/> is GetDlgCtrlID.
/// </summary>
public readonly record struct SaveAsChild(IntPtr Handle, IntPtr ParentHandle, string ClassName, int ControlId, string Text);

/// <summary>Why a window is NOT accepted as the Save As dialog. A window is accepted only when this is None.</summary>
[Flags]
public enum SaveAsRejection
{
    None = 0,
    NotVisible = 1 << 0,

    /// <summary>The window was already on the desktop in the snapshot taken just before the export click (or no snapshot exists).</summary>
    NotNew = 1 << 1,
    NotDialogClass = 1 << 2,
    TitleNotAllowed = 1 << 3,
    /// <summary>No identified file-name control: no Edit with control id 1001 / 1152 and none under a ComboBox / ComboBoxEx32.</summary>
    NoFileNameEdit = 1 << 4,
    NoSaveButton = 1 << 5
}

/// <summary>
/// The ONLY test that decides a window is the Save As dialog we may act on.
/// Win32 evidence only (no UI Automation), and deliberately NO process, owner
/// or foreground condition: the dialog is accepted whichever process owns it,
/// because a missed dialog leaves Pioneer stuck (three rounds of that) while a
/// wrong window is excluded by the four tests that matter:
/// (a) visible top-level window that was NOT in the snapshot taken just before
///     the export click;
/// (b) window class #32770;
/// (c) title (trimmed, case-insensitive) is exactly one of <see cref="AllowedTitles"/>;
/// (d) at any depth it contains an identified file-name Edit (control id 1001 or
///     1152, or an Edit under a ComboBox / ComboBoxEx32) and a Button whose
///     caption with "&amp;" removed equals "Save".
/// When several windows pass, <see cref="Select"/> acts on one only if it is the
/// single Pioneer-related candidate (pid, owner or owner chain); otherwise on none.
/// Everything done afterwards is addressed to that dialog's own handles only.
/// </summary>
public static class SaveAsDialogDetector
{
    /// <summary>The only window titles that are ever accepted, and the only titles that may appear in the log.</summary>
    public static readonly IReadOnlyList<string> AllowedTitles = new[] { "Save As", "Save Print Output As", "Export", "Save" };

    public static bool IsAllowedTitle(string? title)
    {
        var trimmed = (title ?? string.Empty).Trim();
        if (trimmed.Length == 0) return false;
        foreach (var allowed in AllowedTitles)
        {
            if (string.Equals(trimmed, allowed, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>Window-level tests (a) to (c). <paramref name="baselineHandles"/> null (no snapshot) rejects everything as not new.</summary>
    public static SaveAsRejection CheckWindow(SaveAsCandidate c, IReadOnlyCollection<IntPtr>? baselineHandles)
    {
        var failure = SaveAsRejection.None;
        if (!c.IsVisible || c.Handle == IntPtr.Zero) failure |= SaveAsRejection.NotVisible;
        if (baselineHandles is null || baselineHandles.Contains(c.Handle)) failure |= SaveAsRejection.NotNew;
        if (!SaveAsDialogMatcher.IsDialogClass(c.ClassName)) failure |= SaveAsRejection.NotDialogClass;
        if (!IsAllowedTitle(c.Title)) failure |= SaveAsRejection.TitleNotAllowed;
        return failure;
    }

    /// <summary>Content tests (d): an identified file-name Edit at any depth, and a Button captioned Save / &amp;Save.</summary>
    public static SaveAsRejection CheckChildren(IReadOnlyList<SaveAsChild> children)
    {
        var failure = SaveAsRejection.None;
        if (FindFileNameEdit(children) is null) failure |= SaveAsRejection.NoFileNameEdit;
        if (FindSaveButton(children) is null) failure |= SaveAsRejection.NoSaveButton;
        return failure;
    }

    public static bool IsEditClass(string? className) => string.Equals(className, "Edit", StringComparison.OrdinalIgnoreCase);

    public static bool IsComboClass(string? className) =>
        string.Equals(className, "ComboBox", StringComparison.OrdinalIgnoreCase)
        || string.Equals(className, "ComboBoxEx32", StringComparison.OrdinalIgnoreCase);

    private static bool IsSearchOrAddressClass(string? className) =>
        !string.IsNullOrEmpty(className)
        && (className.Contains("Search", StringComparison.OrdinalIgnoreCase) || className.Contains("Address", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The file-name Edit: id 1001 (Vista dialog), then id 1152 (legacy dialog),
    /// then any Edit whose parent is a ComboBox / ComboBoxEx32 (the file-name
    /// combo nests its Edit, so a direct-child test would miss it). An Edit
    /// under a search or address control is never chosen. Null when none can
    /// be identified - the caller then must not write into an unidentified Edit.
    /// </summary>
    public static SaveAsChild? FindFileNameEdit(IReadOnlyList<SaveAsChild> children)
    {
        var edits = children.Where(ch => IsEditClass(ch.ClassName) && !HasSearchOrAddressAncestor(ch, children)).ToList();
        if (edits.Count == 0) return null;

        foreach (var wanted in new[] { 1001, 1152 })
        {
            var byId = edits.Where(e => e.ControlId == wanted).Select(e => (SaveAsChild?)e).FirstOrDefault();
            if (byId is not null) return byId;
        }

        foreach (var edit in edits)
        {
            var parent = children.Where(ch => ch.Handle == edit.ParentHandle && edit.ParentHandle != IntPtr.Zero).Select(ch => (SaveAsChild?)ch).FirstOrDefault();
            if (parent is not null && IsComboClass(parent.Value.ClassName)) return edit;
        }

        return null;
    }

    private static bool HasSearchOrAddressAncestor(SaveAsChild child, IReadOnlyList<SaveAsChild> all)
    {
        var current = child;
        for (var depth = 0; depth < 16; depth++)
        {
            if (current.ParentHandle == IntPtr.Zero) return false;
            SaveAsChild? parent = null;
            foreach (var ch in all)
            {
                if (ch.Handle == current.ParentHandle) { parent = ch; break; }
            }

            if (parent is null) return false;
            if (IsSearchOrAddressClass(parent.Value.ClassName)) return true;
            current = parent.Value;
        }

        return false;
    }

    /// <summary>The Save button: class Button whose caption with "&amp;" removed is "Save". Control id 1 alone is not enough (every dialog's OK button is id 1).</summary>
    public static SaveAsChild? FindSaveButton(IReadOnlyList<SaveAsChild> children)
    {
        foreach (var ch in children)
        {
            if (!string.Equals(ch.ClassName, "Button", StringComparison.OrdinalIgnoreCase)) continue;
            var text = (ch.Text ?? string.Empty).Replace("&", string.Empty).Trim();
            if (string.Equals(text, "Save", StringComparison.OrdinalIgnoreCase)) return ch;
        }

        return null;
    }

    /// <summary>The Cancel button (caption "Cancel"/"&amp;Cancel", else control id 2 = IDCANCEL). Null when neither exists.</summary>
    public static SaveAsChild? FindCancelButton(IReadOnlyList<SaveAsChild> children)
    {
        foreach (var ch in children)
        {
            if (!string.Equals(ch.ClassName, "Button", StringComparison.OrdinalIgnoreCase)) continue;
            var text = (ch.Text ?? string.Empty).Replace("&", string.Empty).Trim();
            if (string.Equals(text, "Cancel", StringComparison.OrdinalIgnoreCase)) return ch;
        }

        foreach (var ch in children)
        {
            if (string.Equals(ch.ClassName, "Button", StringComparison.OrdinalIgnoreCase) && ch.ControlId == 2) return ch;
        }

        return null;
    }

    /// <summary>Full verdict for one window: window tests plus (only when the window tests pass) the content tests.</summary>
    public static SaveAsRejection Evaluate(SaveAsCandidate c, IReadOnlyList<SaveAsChild> children, IReadOnlyCollection<IntPtr>? baselineHandles) =>
        CheckWindow(c, baselineHandles) | CheckChildren(children);

    /// <summary>Every accepted dialog among <paramref name="all"/> (z-order). <paramref name="childrenOf"/> is only called for windows that pass the window tests.</summary>
    public static IReadOnlyList<SaveAsDetection> FindAll(
        IReadOnlyList<SaveAsCandidate> all, IReadOnlyCollection<IntPtr>? baselineHandles, Func<IntPtr, IReadOnlyList<SaveAsChild>> childrenOf)
    {
        var result = new List<SaveAsDetection>();
        foreach (var candidate in all)
        {
            if (CheckWindow(candidate, baselineHandles) != SaveAsRejection.None) continue;

            var children = childrenOf(candidate.Handle);
            if (CheckChildren(children) != SaveAsRejection.None) continue;

            var save = FindSaveButton(children);
            var edit = FindFileNameEdit(children);
            if (save is null || edit is null) continue;
            result.Add(new SaveAsDetection(candidate, edit.Value, save.Value, FindCancelButton(children)));
        }

        return result;
    }

    /// <summary>
    /// True when the window is Pioneer's by process, by its owner's process, or
    /// because following the owner chain through <paramref name="all"/> reaches a
    /// window of Pioneer's process. A tie-breaker only - never a requirement.
    /// </summary>
    public static bool IsPioneerRelated(SaveAsCandidate c, IReadOnlyList<SaveAsCandidate> all, int pioneerProcessId)
    {
        if (pioneerProcessId == 0) return false;
        if (c.ProcessId == pioneerProcessId || c.OwnerProcessId == pioneerProcessId) return true;

        var owner = c.OwnerHandle;
        for (var depth = 0; depth < 8 && owner != IntPtr.Zero; depth++)
        {
            SaveAsCandidate? next = null;
            foreach (var w in all)
            {
                if (w.Handle == owner) { next = w; break; }
            }

            if (next is null) return false;
            if (next.Value.ProcessId == pioneerProcessId || next.Value.OwnerProcessId == pioneerProcessId) return true;
            owner = next.Value.OwnerHandle;
        }

        return false;
    }

    /// <summary>
    /// One match: that one (even from another process - the suspected cause of the
    /// earlier misses). Several: the single Pioneer-related one, else none (ambiguous:
    /// nothing is acted on). <see cref="SaveAsSelection.CandidateCount"/> is always the number of matches.
    /// </summary>
    public static SaveAsSelection Select(IReadOnlyList<SaveAsDetection> matches, IReadOnlyList<SaveAsCandidate> all, int pioneerProcessId)
    {
        if (matches.Count == 0) return new SaveAsSelection(null, 0, "no candidate");
        if (matches.Count == 1) return new SaveAsSelection(matches[0], 1, "single candidate");

        var pioneer = matches.Where(m => IsPioneerRelated(m.Window, all, pioneerProcessId)).ToList();
        return pioneer.Count == 1
            ? new SaveAsSelection(pioneer[0], matches.Count, "several candidates; exactly one is Pioneer-related")
            : new SaveAsSelection(null, matches.Count, pioneer.Count == 0
                ? "several candidates and none is Pioneer-related"
                : "several candidates and more than one is Pioneer-related");
    }

    /// <summary>
    /// The second route (2026-12-02): a Save As dialog that the desktop window
    /// list (EnumWindows) does not show as a new top-level window - one that is
    /// only in Pioneer's own window list (<see cref="SaveAsWindowSnapshot.PioneerOwned"/>)
    /// or hosted inside a Pioneer window (<see cref="SaveAsWindowSnapshot.PioneerChildren"/>).
    /// The evidence asked for is exactly the top-level route's: visible, NOT in
    /// the pre-click snapshot, class #32770, allowlisted title, an identified
    /// file-name Edit and a Save button. On top of that this route only ever
    /// accepts a window of Pioneer's own process, never one of
    /// <paramref name="neverTargets"/> (Pioneer's main window, the report
    /// preview, Search Drawers) and never a window that contains one of them.
    /// A handle already in <see cref="SaveAsWindowSnapshot.TopLevel"/> is left to the top-level route.
    /// </summary>
    public static IReadOnlyList<SaveAsDetection> FindPioneerHosted(
        SaveAsWindowSnapshot now, IReadOnlyCollection<IntPtr>? baselineHandles, IReadOnlyCollection<IntPtr>? neverTargets,
        int pioneerProcessId, Func<IntPtr, IReadOnlyList<SaveAsChild>> childrenOf)
    {
        var result = new List<SaveAsDetection>();
        if (pioneerProcessId == 0) return result;

        var judged = new HashSet<IntPtr>(now.TopLevel.Select(c => c.Handle));

        void Consider(SaveAsCandidate c, SaveAsRoute route)
        {
            if (c.ProcessId != pioneerProcessId) return;
            if (!judged.Add(c.Handle)) return;
            if (neverTargets is not null && neverTargets.Contains(c.Handle)) return;
            if (CheckWindow(c, baselineHandles) != SaveAsRejection.None) return;

            var children = childrenOf(c.Handle);
            if (neverTargets is not null && children.Any(ch => neverTargets.Contains(ch.Handle))) return;

            var edit = FindFileNameEdit(children);
            var save = FindSaveButton(children);
            if (edit is null || save is null) return;
            result.Add(new SaveAsDetection(c, edit.Value, save.Value, FindCancelButton(children), route));
        }

        foreach (var c in now.PioneerOwned) Consider(c, SaveAsRoute.PioneerOwnedWindow);
        foreach (var c in now.PioneerChildren) Consider(c, SaveAsRoute.PioneerChildWindow);
        return result;
    }

    /// <summary>
    /// The never-target list as it must stand when the Save As wait begins:
    /// everything captured earlier plus the windows known now (Pioneer's main
    /// window, the preview / report window, Search Drawers). A window that
    /// opened after the first capture - the POS report window, which appears
    /// after the Alt+O snapshot - is therefore always on it. Nothing is ever
    /// dropped; zero handles are ignored.
    /// </summary>
    public static IReadOnlyList<IntPtr> RefreshNeverTargets(IReadOnlyCollection<IntPtr>? captured, params IntPtr[] knownNow)
    {
        var result = new List<IntPtr>();
        foreach (var handle in (captured ?? Array.Empty<IntPtr>()).Concat(knownNow ?? Array.Empty<IntPtr>()))
        {
            if (handle != IntPtr.Zero && !result.Contains(handle)) result.Add(handle);
        }

        return result;
    }

    /// <summary>
    /// One look at the desktop, both routes: every accepted top-level dialog plus
    /// every accepted Pioneer-owned / Pioneer-hosted one, then <see cref="Select"/>
    /// (one match: that one; several: the single Pioneer-related one, else none).
    /// <paramref name="topLevelBaseline"/> is the pre-click snapshot of top-level
    /// windows; <paramref name="pioneerBaseline"/> additionally holds Pioneer's own
    /// owned and child windows that were visible before the click.
    /// </summary>
    public static SaveAsSelection Locate(
        SaveAsWindowSnapshot now, IReadOnlyCollection<IntPtr>? topLevelBaseline, IReadOnlyCollection<IntPtr>? pioneerBaseline,
        IReadOnlyCollection<IntPtr>? neverTargets, int pioneerProcessId, Func<IntPtr, IReadOnlyList<SaveAsChild>> childrenOf)
    {
        var matches = FindAll(now.TopLevel, topLevelBaseline, childrenOf).ToList();
        var hosted = FindPioneerHosted(now, pioneerBaseline, neverTargets, pioneerProcessId, childrenOf);

        // A dialog page nested inside a dialog that was itself accepted is the same Save As screen, not a second candidate.
        var accepted = new HashSet<IntPtr>(matches.Select(m => m.Window.Handle));
        accepted.UnionWith(hosted.Where(m => m.Route == SaveAsRoute.PioneerOwnedWindow).Select(m => m.Window.Handle));
        matches.AddRange(hosted.Where(m => m.Route != SaveAsRoute.PioneerChildWindow || !accepted.Contains(m.Window.OwnerHandle)));

        return Select(matches, now.TopLevel, pioneerProcessId);
    }
}

/// <summary>Outcome of <see cref="SaveAsDialogDetector.Select"/>: the dialog to act on (null = act on none) and how many windows matched.</summary>
public sealed record SaveAsSelection(SaveAsDetection? Chosen, int CandidateCount, string Note);

/// <summary>An accepted Save As dialog and its own control handles (the file-name Edit is always identified; Cancel may be absent), and the route it was found by.</summary>
public sealed record SaveAsDetection(
    SaveAsCandidate Window, SaveAsChild FileNameEdit, SaveAsChild SaveButton, SaveAsChild? CancelButton, SaveAsRoute Route = SaveAsRoute.TopLevel);

/// <summary>How an accepted Save As dialog was reached.</summary>
public enum SaveAsRoute
{
    /// <summary>A new visible top-level window in the desktop window list (EnumWindows) - the only route before 2026-12-02.</summary>
    TopLevel = 0,

    /// <summary>A window of Pioneer's own UI thread that the desktop window list did not return.</summary>
    PioneerOwnedWindow = 1,

    /// <summary>Hosted inside one of Pioneer's windows: a descendant window, not a top-level one.</summary>
    PioneerChildWindow = 2
}

/// <summary>The words the "dialog found" log line uses for each route.</summary>
public static class SaveAsRouteText
{
    public static string Describe(SaveAsRoute route) => route switch
    {
        SaveAsRoute.PioneerOwnedWindow => "found as owned window of Pioneer (in Pioneer's own window list, missing from the desktop window list)",
        SaveAsRoute.PioneerChildWindow => "found as child window of Pioneer (hosted inside a Pioneer window, not a top-level window)",
        _ => "found as a new top-level window"
    };
}

/// <summary>
/// Everything one look at the desktop saw: <paramref name="TopLevel"/> is the
/// desktop window list (EnumWindows, z-order); <paramref name="PioneerOwned"/>
/// are windows of Pioneer's UI thread(s) that the desktop list did not return;
/// <paramref name="PioneerChildren"/> are the descendant windows of every
/// Pioneer window (their OwnerHandle is the window that hosts them).
/// </summary>
public sealed record SaveAsWindowSnapshot(
    IReadOnlyList<SaveAsCandidate> TopLevel, IReadOnlyList<SaveAsCandidate> PioneerOwned, IReadOnlyList<SaveAsCandidate> PioneerChildren)
{
    public static SaveAsWindowSnapshot OfTopLevel(IReadOnlyList<SaveAsCandidate> topLevel) =>
        new(topLevel, Array.Empty<SaveAsCandidate>(), Array.Empty<SaveAsCandidate>());

    /// <summary>The visible top-level handles: the pre-click snapshot the top-level route compares against.</summary>
    public HashSet<IntPtr> VisibleTopLevelHandles() =>
        TopLevel.Where(c => c.IsVisible && c.Handle != IntPtr.Zero).Select(c => c.Handle).ToHashSet();

    /// <summary>Every visible handle (top-level, Pioneer-owned, Pioneer child): the pre-click snapshot the Pioneer route compares against.</summary>
    public HashSet<IntPtr> VisibleHandles() =>
        TopLevel.Concat(PioneerOwned).Concat(PioneerChildren).Where(c => c.IsVisible && c.Handle != IntPtr.Zero).Select(c => c.Handle).ToHashSet();
}

/// <summary>
/// How long the Save As wait may run. Only time during which Pioneer's window
/// answers (so it could have shown the dialog) counts against the budget; time
/// while Pioneer is not responding (still busy with the export click) is waited
/// through, up to a hard cap on the whole wait.
/// </summary>
public sealed class SaveAsWaitClock
{
    private readonly TimeSpan _budget;
    private readonly TimeSpan _hardCap;

    public SaveAsWaitClock(TimeSpan budget, TimeSpan hardCap)
    {
        _budget = budget;
        _hardCap = hardCap;
    }

    /// <summary>Time waited while Pioneer's window answered.</summary>
    public TimeSpan Responsive { get; private set; }

    /// <summary>Time waited while Pioneer's window did not answer.</summary>
    public TimeSpan Busy { get; private set; }

    public TimeSpan Total => Responsive + Busy;

    public void Add(TimeSpan elapsed, bool pioneerResponding)
    {
        if (elapsed <= TimeSpan.Zero) return;
        if (pioneerResponding) Responsive += elapsed;
        else Busy += elapsed;
    }

    public bool Expired => Responsive >= _budget || Total >= _hardCap;

    public string Describe() =>
        $"waited {Total.TotalSeconds:0}s: {Responsive.TotalSeconds:0}s with Pioneer responding (limit {_budget.TotalSeconds:0}s) and {Busy.TotalSeconds:0}s with Pioneer not responding (overall limit {_hardCap.TotalSeconds:0}s)";
}

/// <summary>One row of the Pioneer inventory: a window, what it is to Pioneer, and its descendants (null = not read).</summary>
public sealed record SaveAsPioneerRow(SaveAsCandidate Window, string Kind, IReadOnlyList<SaveAsChild>? Children);

/// <summary>
/// Logged after the window table when the dialog was not found: Pioneer's own
/// top-level, owned and child windows, so the log alone tells whether a Save As
/// screen existed that the detector could not accept. Same text rules as
/// <see cref="SaveAsWindowTable"/>: a title is written only when allowlisted,
/// otherwise its length; no control text at all.
/// </summary>
public static class SaveAsPioneerInventory
{
    public const string Prefix = "save-as: ";
    public const int MaxRows = 8;

    public const string KindTopLevel = "top-level";
    public const string KindOwned = "owned";
    public const string KindOwnedNotInDesktopList = "owned-not-in-desktop-list";
    public const string KindChild = "child";

    private static bool IsNew(SaveAsCandidate c, IReadOnlyCollection<IntPtr>? baseline) =>
        baseline is not null && c.IsVisible && !baseline.Contains(c.Handle);

    private static bool LooksLikeADialog(SaveAsCandidate c) =>
        SaveAsDialogMatcher.IsDialogClass(c.ClassName) || SaveAsDialogDetector.IsAllowedTitle(c.Title);

    /// <summary>
    /// The windows worth a row, most telling first: dialog-class or Save-titled
    /// windows (visible or hidden), then windows new since the click, then
    /// Pioneer's other visible top-level and owned windows. Hidden helper windows
    /// and unchanged child controls are only counted (see <see cref="Summary"/>).
    /// </summary>
    public static IReadOnlyList<(SaveAsCandidate Window, string Kind)> Pick(SaveAsWindowSnapshot now, IReadOnlyCollection<IntPtr>? baseline, int pioneerProcessId)
    {
        var picked = new List<(SaveAsCandidate Window, string Kind, int Rank)>();
        if (pioneerProcessId == 0) return Array.Empty<(SaveAsCandidate, string)>();

        void Add(SaveAsCandidate c, string kind, bool listWhenUnremarkable)
        {
            if (c.Handle == IntPtr.Zero) return;
            var rank = LooksLikeADialog(c) ? 0 : IsNew(c, baseline) ? 1 : (listWhenUnremarkable && c.IsVisible) ? 2 : -1;
            if (rank >= 0) picked.Add((c, kind, rank));
        }

        foreach (var c in now.TopLevel)
        {
            if (c.ProcessId == pioneerProcessId) Add(c, c.OwnerHandle == IntPtr.Zero ? KindTopLevel : KindOwned, true);
            else if (c.OwnerProcessId == pioneerProcessId) Add(c, KindOwned, true);
        }

        foreach (var c in now.PioneerOwned) Add(c, KindOwnedNotInDesktopList, true);
        foreach (var c in now.PioneerChildren) Add(c, KindChild, false);

        return picked.OrderBy(p => p.Rank).Select(p => (p.Window, p.Kind)).ToList();
    }

    public static string FormatRow(SaveAsPioneerRow row, IReadOnlyCollection<IntPtr>? baseline)
    {
        var c = row.Window;
        var snapshot = baseline is null ? "unknown" : (baseline.Contains(c.Handle) ? "yes" : "no");
        var line = $"{Prefix}  pioneer {row.Kind} hwnd=0x{c.Handle.ToInt64():X} class='{c.ClassName}' ownerPid={c.OwnerProcessId} visible={(c.IsVisible ? "yes" : "no")} "
                   + $"title={SaveAsWindowTable.TitleText(c.Title)} in_pre_click_snapshot={snapshot}";
        if (row.Children is null) return line + " controls=not read";

        var editLike = row.Children.Count(ch => (ch.ClassName ?? string.Empty).Contains("EDIT", StringComparison.OrdinalIgnoreCase));
        var saveText = row.Children.Any(ch => string.Equals((ch.Text ?? string.Empty).Replace("&", string.Empty).Trim(), "Save", StringComparison.OrdinalIgnoreCase));
        return line
               + $" file_name_edit={(SaveAsDialogDetector.FindFileNameEdit(row.Children) is null ? "no" : "yes")}"
               + $" save_button={(SaveAsDialogDetector.FindSaveButton(row.Children) is null ? "no" : "yes")}"
               + $" edit_like_controls={editLike} any_control_captioned_save={(saveText ? "yes" : "no")}";
    }

    /// <summary>The closing line: counts for everything, listed or not, plus the two live signals (is Pioneer answering, did the export invoke return).</summary>
    public static string Summary(SaveAsWindowSnapshot now, IReadOnlyCollection<IntPtr>? baseline, int pioneerProcessId, bool pioneerResponding, string exportInvokeState)
    {
        var topLevel = now.TopLevel.Where(c => c.ProcessId == pioneerProcessId || c.OwnerProcessId == pioneerProcessId).ToList();
        var all = topLevel.Concat(now.PioneerOwned).Concat(now.PioneerChildren).ToList();
        return $"{Prefix}pioneer summary (pid={pioneerProcessId}): {topLevel.Count} top-level/owned windows ({topLevel.Count(c => c.IsVisible)} visible), "
               + $"{now.PioneerOwned.Count} owned window(s) missing from the desktop list, {now.PioneerChildren.Count} child windows ({now.PioneerChildren.Count(c => c.IsVisible)} visible); "
               + $"new since the export click: {all.Count(c => IsNew(c, baseline))}; dialog-class or Save-titled: {all.Count(LooksLikeADialog)}; "
               + $"main window responding={(pioneerResponding ? "yes" : "no")}; export invoke={exportInvokeState}.";
    }

    /// <summary>Header, up to <see cref="MaxRows"/> rows, then the summary LAST (the HQ upload keeps the end of the log).</summary>
    public static IReadOnlyList<string> Format(
        IReadOnlyList<SaveAsPioneerRow> rows, int omittedRows, SaveAsWindowSnapshot now, IReadOnlyCollection<IntPtr>? baseline,
        int pioneerProcessId, bool pioneerResponding, string exportInvokeState)
    {
        var lines = new List<string>
        {
            $"{Prefix}Pioneer's own windows (top-level, owned and child; dialog-class, Save-titled and new ones first; titles hidden unless allowlisted):"
        };
        lines.AddRange(rows.Take(MaxRows).Select(r => FormatRow(r, baseline)));
        var notListed = omittedRows + Math.Max(0, rows.Count - MaxRows);
        if (notListed > 0) lines.Add($"{Prefix}  ... +{notListed} more Pioneer windows of interest not listed");
        if (rows.Count == 0) lines.Add($"{Prefix}  (no Pioneer window is dialog-class, Save-titled or new since the click)");
        lines.Add(Summary(now, baseline, pioneerProcessId, pioneerResponding, exportInvokeState));
        return lines;
    }
}

/// <summary>One row of the "window table" logged when the dialog is not found.</summary>
public sealed record SaveAsWindowRow(SaveAsCandidate Window, string ProcessName, IReadOnlyList<SaveAsChild>? Children);

/// <summary>
/// The table of every visible top-level window logged on a timeout. Window
/// titles are written ONLY when they are in <see cref="SaveAsDialogDetector.AllowedTitles"/>
/// (otherwise "&lt;hidden, N chars&gt;"); Button captions only when they are in
/// <see cref="ButtonCaptionAllowlist"/>. No other text from a screen is ever logged.
/// </summary>
public static class SaveAsWindowTable
{
    public const string Prefix = "save-as: ";

    public static readonly IReadOnlyList<string> ButtonCaptionAllowlist = new[]
    {
        "Save", "Cancel", "OK", "Open", "Yes", "No", "Close", "Retry", "Apply", "Export", "Replace", "Browse Folders", "Hide Folders", "Help"
    };

    public const int MaxRows = 150;
    public const int MaxDescendantItems = 40;

    public static string TitleText(string? title)
    {
        var t = title ?? string.Empty;
        return SaveAsDialogDetector.IsAllowedTitle(t) ? $"'{t.Trim()}'" : $"<hidden, {t.Length} chars>";
    }

    public static string CaptionText(string? caption)
    {
        var c = (caption ?? string.Empty);
        var plain = c.Replace("&", string.Empty).Trim();
        foreach (var allowed in ButtonCaptionAllowlist)
        {
            if (string.Equals(plain, allowed, StringComparison.OrdinalIgnoreCase)) return $"'{c.Trim()}'";
        }

        return $"<hidden, {c.Length} chars>";
    }

    public static string DescribeRejection(SaveAsRejection failure)
    {
        if (failure == SaveAsRejection.None) return "ACCEPTED";
        var names = new List<string>();
        foreach (SaveAsRejection flag in Enum.GetValues(typeof(SaveAsRejection)))
        {
            if (flag != SaveAsRejection.None && failure.HasFlag(flag)) names.Add(flag.ToString());
        }

        return string.Join("+", names);
    }

    public static string FormatRow(SaveAsWindowRow row, IReadOnlyCollection<IntPtr>? baseline)
    {
        var c = row.Window;
        var snapshot = baseline is null ? "unknown" : (baseline.Contains(c.Handle) ? "yes" : "no");
        var line = $"{Prefix}  hwnd=0x{c.Handle.ToInt64():X} class='{c.ClassName}' process='{row.ProcessName}' pid={c.ProcessId} ownerPid={c.OwnerProcessId} "
                   + $"title={TitleText(c.Title)} in_pre_click_snapshot={snapshot}";
        if (SaveAsDialogMatcher.IsDialogClass(c.ClassName) && row.Children is not null)
        {
            var verdict = SaveAsDialogDetector.Evaluate(c, row.Children, baseline);
            line += $" verdict={DescribeRejection(verdict)} descendants=[{DescribeDescendants(row.Children)}]";
        }

        return line;
    }

    /// <summary>Descendant classes (with the control id of Edits) and the captions of Buttons (allowlisted captions only).</summary>
    public static string DescribeDescendants(IReadOnlyList<SaveAsChild> children)
    {
        var items = new List<string>();
        foreach (var ch in children.Take(MaxDescendantItems))
        {
            if (string.Equals(ch.ClassName, "Button", StringComparison.OrdinalIgnoreCase)) items.Add($"Button id={ch.ControlId} caption={CaptionText(ch.Text)}");
            else if (SaveAsDialogDetector.IsEditClass(ch.ClassName)) items.Add($"Edit id={ch.ControlId}");
            else items.Add(ch.ClassName);
        }

        if (children.Count > MaxDescendantItems) items.Add($"... +{children.Count - MaxDescendantItems} more");
        return string.Join("; ", items);
    }

    public static IReadOnlyList<string> Format(IReadOnlyList<SaveAsWindowRow> rows, IReadOnlyCollection<IntPtr>? baseline, int pioneerProcessId)
    {
        var lines = new List<string>
        {
            $"{Prefix}window table: {rows.Count} visible top-level windows (pre-click snapshot {(baseline is null ? "unavailable" : baseline.Count + " windows")}; pioneer main pid={pioneerProcessId}); titles are hidden unless one of: {string.Join(", ", SaveAsDialogDetector.AllowedTitles.Select(t => "'" + t + "'"))}."
        };
        lines.AddRange(rows.Take(MaxRows).Select(r => FormatRow(r, baseline)));
        if (rows.Count > MaxRows) lines.Add($"{Prefix}  ... +{rows.Count - MaxRows} more windows not listed");
        return lines;
    }
}


/// <summary>
/// One descendant of the Save As dialog, reduced to the four strings that
/// identify the File name control. ControlType is the FlaUI name
/// ("Edit", "ComboBox", ...).
/// </summary>
public readonly record struct SaveAsFieldCandidate(string ControlType, string AutomationId, string Name, string ClassName);

/// <summary>
/// Which descendant of the Save As dialog is the File name box. The old
/// code took the FIRST Edit in document order - in the Vista-style
/// dialog the toolbar's search box can come first, so the path could be
/// typed into the wrong control. Common-dialog facts used here: the
/// File name combo is AutomationId "1148" (ComboBox) wrapping an Edit
/// with AutomationId "1001"; the Edit is also named "File name:".
/// </summary>
public static class SaveAsFileNameFieldMatcher
{
    public static int Score(SaveAsFieldCandidate c)
    {
        var isEdit = string.Equals(c.ControlType, "Edit", StringComparison.OrdinalIgnoreCase);
        var isCombo = string.Equals(c.ControlType, "ComboBox", StringComparison.OrdinalIgnoreCase);
        if (!isEdit && !isCombo) return 0;

        var name = c.Name ?? string.Empty;
        var id = c.AutomationId ?? string.Empty;
        var cls = c.ClassName ?? string.Empty;

        if (name.Contains("Search", StringComparison.OrdinalIgnoreCase)
            || id.Contains("Search", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("Search", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Address", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("Address", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        var nameIsFileName = name.Contains("File name", StringComparison.OrdinalIgnoreCase);

        if (isEdit && id == "1001") return 100;
        if (isEdit && nameIsFileName) return 90;
        if (isCombo && id == "1148") return 80;
        if (isCombo && nameIsFileName) return 70;

        // No "last resort" for an unidentified Edit: typing a path into a
        // control we cannot positively identify as the File name box is
        // exactly how a non-Save-As Pioneer window could be written into.
        return 0;
    }

    /// <summary>A control must score at least this (Edit 1001 / "File name" Edit / File name combo) to be treated as the File name box.</summary>
    public const int MinimumAcceptedScore = 70;

    /// <summary>Index of the best candidate, or null when nothing scores above zero. Ties keep the earlier (document-order) candidate.</summary>
    public static int? ChooseIndex(IReadOnlyList<SaveAsFieldCandidate> candidates)
    {
        int? best = null;
        var bestScore = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            var score = Score(candidates[i]);
            if (score >= MinimumAcceptedScore && score > bestScore)
            {
                bestScore = score;
                best = i;
            }
        }

        return best;
    }

    /// <summary>The Save button: AutomationId "1" (IDOK) or the name "Save" (also "&amp;Save"). Case-insensitive on the name.</summary>
    public static bool IsSaveButton(string controlType, string automationId, string name)
    {
        if (!string.Equals(controlType, "Button", StringComparison.OrdinalIgnoreCase)) return false;
        if (automationId == "1") return true;
        var trimmed = (name ?? string.Empty).Replace("&", string.Empty).Trim();
        return string.Equals(trimmed, "Save", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Filename/path composition for the Save As File name box.</summary>
public static class SaveAsPathBuilder
{
    /// <summary>Replaces characters Windows forbids in a file name with '-' and trims. An all-invalid/empty name becomes "Report".</summary>
    public static string SanitizeFileNameComponent(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = (name ?? string.Empty).Select(ch => invalid.Contains(ch) ? '-' : ch).ToArray();
        var cleaned = new string(chars).Trim().TrimEnd('.');
        return cleaned.Length == 0 ? "Report" : cleaned;
    }

    /// <summary>Will's convention: "&lt;MM-dd-yy&gt;_&lt;Report Name&gt;.&lt;ext&gt;" (the date is the END/as-of date). Extension may be given with or without the dot.</summary>
    public static string BuildFileName(DateTime stampDate, string reportSaveName, string extension)
    {
        var ext = (extension ?? string.Empty).TrimStart('.');
        var datePart = stampDate.ToString("MM-dd-yy", CultureInfo.InvariantCulture);
        return ext.Length == 0
            ? $"{datePart}_{SanitizeFileNameComponent(reportSaveName)}"
            : $"{datePart}_{SanitizeFileNameComponent(reportSaveName)}.{ext}";
    }

    /// <summary>True when a File name box read-back equals the path we set (case-insensitive, surrounding whitespace ignored).</summary>
    public static bool TextMatches(string? readBack, string expected) =>
        string.Equals((readBack ?? string.Empty).Trim(), (expected ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Output folder + file name, as one absolute path (the exact string typed into the File name box).</summary>
    public static string BuildFullPath(string outputFolder, DateTime stampDate, string reportSaveName, string extension) =>
        Path.GetFullPath(Path.Combine(outputFolder, BuildFileName(stampDate, reportSaveName, extension)));

    /// <summary>
    /// Normalizes the path the driver was handed. Returns false (with a
    /// reason) for an empty or non-rooted path - a relative path typed
    /// into a Save As box would save relative to wherever the dialog
    /// happens to be, which is exactly the wrong place.
    /// </summary>
    public static bool TryNormalize(string? path, out string normalized, out string? problem)
    {
        normalized = string.Empty;
        problem = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            problem = "output path is empty";
            return false;
        }

        if (!Path.IsPathRooted(path))
        {
            problem = "output path is not absolute";
            return false;
        }

        try
        {
            normalized = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            problem = $"output path is invalid ({ex.GetType().Name})";
            return false;
        }

        if (string.IsNullOrEmpty(Path.GetFileName(normalized)))
        {
            problem = "output path has no file name";
            return false;
        }

        return true;
    }
}

public enum SaveCompletionState
{
    /// <summary>Save As dialog still showing.</summary>
    WaitingForDialogToClose,

    /// <summary>Dialog gone but the file is not on disk yet.</summary>
    WaitingForFile,

    /// <summary>File exists but is still zero bytes (export still being written).</summary>
    WaitingForContent,

    /// <summary>Dialog closed AND file on disk with size greater than zero.</summary>
    Done
}

public static class SaveCompletion
{
    public static SaveCompletionState Evaluate(bool dialogStillOpen, bool fileExists, long fileLength)
    {
        if (dialogStillOpen) return SaveCompletionState.WaitingForDialogToClose;
        if (!fileExists) return SaveCompletionState.WaitingForFile;
        if (fileLength <= 0) return SaveCompletionState.WaitingForContent;
        return SaveCompletionState.Done;
    }

    public static string DescribeTimeout(SaveCompletionState state) => state switch
    {
        SaveCompletionState.WaitingForDialogToClose => "the Save As dialog never closed",
        SaveCompletionState.WaitingForFile => "the dialog closed but the file never appeared on disk",
        SaveCompletionState.WaitingForContent => "the file appeared but stayed empty (0 bytes)",
        _ => "completed"
    };
}

/// <summary>
/// Log formatting for the "save-as" lines. Window TITLES are never
/// written (a Pioneer screen title can carry something patient-specific):
/// a candidate line carries handle/pid/owner/class, the title LENGTH and
/// whether the title reads like Save/Export - nothing else.
/// </summary>
public static class SaveAsCandidateLog
{
    public const string Prefix = "save-as: ";

    public static string Format(SaveAsCandidate candidate, int pioneerProcessId) =>
        $"{Prefix}  candidate handle=0x{candidate.Handle.ToInt64():X} pid={candidate.ProcessId} owner=0x{candidate.OwnerHandle.ToInt64():X} ownerPid={candidate.OwnerProcessId} "
        + $"class='{candidate.ClassName}' visible={(candidate.IsVisible ? "yes" : "no")} pioneer={(SaveAsDialogMatcher.BelongsToPioneer(candidate, pioneerProcessId) ? "yes" : "no")} "
        + $"title_len={(candidate.Title ?? string.Empty).Length} save_like_title={(SaveAsDialogMatcher.TitleLooksLikeSaveDialog(candidate.Title) ? "yes" : "no")}";

    /// <summary>All candidate lines, Pioneer-related first (they are what the next round needs), capped so a crowded desktop cannot flood the log.</summary>
    public static IReadOnlyList<string> FormatAll(IReadOnlyList<SaveAsCandidate> candidates, int pioneerProcessId, int maxLines)
    {
        return candidates
            .OrderBy(c => SaveAsDialogMatcher.BelongsToPioneer(c, pioneerProcessId) ? 0 : 1)
            .Take(maxLines)
            .Select(c => Format(c, pioneerProcessId))
            .ToList();
    }

    /// <summary>The periodic "still waiting" line: how many windows are new since the export click and how many of those are Pioneer's, plus the foreground window's class/pid - no titles.</summary>
    public static string FormatWaitingSummary(
        IReadOnlyList<SaveAsCandidate> all, IReadOnlyCollection<IntPtr>? baselineHandles, int pioneerProcessId, IntPtr foregroundHandle, double elapsedSeconds)
    {
        var visible = all.Where(c => c.IsVisible && c.Handle != IntPtr.Zero).ToList();
        var newOnes = baselineHandles is null ? new List<SaveAsCandidate>() : visible.Where(c => !baselineHandles.Contains(c.Handle)).ToList();
        var newPioneer = newOnes.Count(c => SaveAsDialogMatcher.BelongsToPioneer(c, pioneerProcessId));
        var fg = visible.FirstOrDefault(c => c.Handle == foregroundHandle);
        var fgText = fg.Handle == IntPtr.Zero
            ? "foreground=unknown"
            : $"foreground class='{fg.ClassName}' pid={fg.ProcessId} ownerPid={fg.OwnerProcessId} pioneer={(SaveAsDialogMatcher.BelongsToPioneer(fg, pioneerProcessId) ? "yes" : "no")}";
        return $"{Prefix}still waiting for the dialog ({elapsedSeconds:0}s): {visible.Count} visible top-level windows, {newOnes.Count} new since the export click ({newPioneer} Pioneer-related); {fgText}.";
    }

    /// <summary>
    /// The second periodic line: is Pioneer answering, did the export invoke return, and how many of
    /// Pioneer's owned / child windows are new since the click. Counts and yes/no only - no titles.
    /// </summary>
    public static string FormatPioneerState(
        SaveAsWindowSnapshot now, IReadOnlyCollection<IntPtr>? pioneerBaseline, SaveAsWaitClock clock, bool pioneerResponding, string exportInvokeState)
    {
        int NewAmong(IReadOnlyList<SaveAsCandidate> windows) =>
            pioneerBaseline is null ? 0 : windows.Count(c => c.IsVisible && c.Handle != IntPtr.Zero && !pioneerBaseline.Contains(c.Handle));

        return $"{Prefix}pioneer state: main window responding={(pioneerResponding ? "yes" : "no")} (not responding for {clock.Busy.TotalSeconds:0}s of the {clock.Total.TotalSeconds:0}s waited); "
               + $"export invoke={exportInvokeState}; owned windows missing from the desktop list: {now.PioneerOwned.Count} ({NewAmong(now.PioneerOwned)} new); "
               + $"child windows: {now.PioneerChildren.Count} ({NewAmong(now.PioneerChildren)} new since the export click).";
    }
}
