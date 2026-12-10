using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using RxVerifyOverlay.Diagnostics;
using RxVerifyOverlay.Models;
using RxVerifyOverlay.Ocr;
using RxVerifyOverlay.Uia;
using RxVerifyOverlay.ViewModels;

namespace RxVerifyOverlay.Integrated;

/// <summary>
/// Owns and drives the two INTEGRATED display-mode windows —
/// IntegratedBoxesWindow (click-through verdict boxes drawn over
/// PioneerRx) and ControlBoxWindow (the small interactive panel in
/// Pioneer's ribbon) — plus the show/hide of the classic separate window
/// (MainWindow) as DisplayMode switches. This is the single place that
/// decides what's visible: MainWindow.xaml.cs just calls Tick() on its
/// existing ~250ms auto-watch timer / Loaded / OnRefreshClick paths, and
/// wires this class's *Requested events back into its own existing
/// settings-mutation logic (Method toggle) and BuildCurrentLogBlob/
/// clipboard code — nothing here talks to the engine or writes
/// settings.json except DisplayMode (see SetDisplayMode).
///
/// Lazily constructs both windows on first need — Integrated is now the
/// default (see Models/OverlaySettings.cs DisplayMode), so the common
/// case DOES create them, but a pharmacist who deliberately switches to
/// and stays on Separate still pays zero cost for this feature beyond
/// Tick()'s one cheap enum-comparison early-out.
/// </summary>
public sealed class IntegratedOverlayCoordinator
{
    // CONTROL BOX anchor, relative to PioneerRx's own WindowBounds.
    // Kept as named DIP constants (not inline numbers) specifically so
    // they're easy to retune against a real workstation without hunting
    // through positioning math.
    //
    // ROUND 3 (branch fix/overlay-compact-round3) briefly moved this
    // anchor from top-right to a reasoned bottom-left position (see git
    // history for that round's own reasoning — a screenshot that didn't
    // actually capture the topmost overlay window). ROUND 4 (branch
    // fix/ribbon-topright-title, Will verbatim, after re-pulling round 3:
    // "it needs to stay in the top right, not at the bottom left")
    // REVERTED that specific part — back to a bounds.Right/bounds.Top
    // anchor, same family as the box always used before round 3, just
    // retuned below for the box's new, much smaller 280x36 footprint
    // (round 3 also shrank the box from 450x76 to ~230x36; round 4 added
    // the "RxVerify" title label, +50 width -> 280x36 — see
    // ControlBoxWindow.xaml's own round 3/4 doc for the size history).
    private const double ControlBoxRightInsetDip = 310; // box's LEFT edge sits this far in from PioneerRx's own RIGHT edge — retuned for round 4's 280-wide box (280 + 30dip clearance from the right edge), same "width + ~30" margin formula the original pre-round-3 anchor used (see git history)
    private const double ControlBoxTopOffsetDip = 60;   // box's TOP edge sits this far down from PioneerRx's own TOP edge — unchanged across every round; this was never the part any round asked to retune
    private const double ControlBoxWidthDip = 280;      // must match ControlBoxWindow.xaml's Width — round 3 shrunk 450 -> 230 (cog flyout), round 4 added the "RxVerify" title label, 230 -> 280 (+50)
    private const double ControlBoxHeightDip = 36;      // must match ControlBoxWindow.xaml's Height — round 3: collapsed from a 2-row 76dip box to a single slim row (unchanged by round 4)

    // ORDER MODE control-box anchor (owner's live pharmacy report,
    // 2026-08-14: "the recommended order pops up in a window above the
    // main Pioneer ... activating 'Order mode' ... should change the
    // layout of the box to make it fit where it's not blocking anything,
    // like just next to the 'Color legend' on the top right"). Distinct
    // from the Verify-mode constants above (which are UNCHANGED — "Verify
    // mode keeps the current layout/position" per spec): Pioneer's
    // "Color Legend" link hugs its own window's top-right corner just
    // below the Actions/Tools/Search/Reports/Analysis menu row (see
    // order-assist-Screenshot 2026-08-13 175418.png) — a much smaller,
    // higher band than where the Verify-mode box sits. NEEDS LIVE
    // CONFIRMATION on Will's real workstation (picked from the reference
    // screenshot's proportions against the SAME 1928-wide-window
    // assumption the Verify-mode constants above already use, not yet
    // verified against a live Pioneer window in Order mode).
    //
    // REVIEW FIX (pre-merge, 2026-08-14 — reviewer re-measured the
    // reference screenshot directly): order-assist-Screenshot
    // 2026-08-13 175418.png is 1917px wide; the Actions/Tools/Search/
    // Reports/Analysis menu row sits at roughly y≈33, and "Color Legend"
    // sits DISTINCTLY BELOW it at roughly y≈60 — the original
    // OrderModeControlBoxTopOffsetDip=34 landed the box on the menu row
    // itself, covering Pioneer's own menu, precisely what the owner asked
    // to avoid. Corrected to 60 (Color Legend's own row). Re-measured and
    // confirmed independently against the same screenshot before this fix.
    //
    // ROUND 4 (Will, live pharmacy report re-pulling round 3: "Order mode
    // overlay is not in a good spot, it's overlapping things. Make it
    // smaller and just right next to color legend in a little
    // rectangle.") — round 3's 260x34 box, while already much smaller
    // than Verify mode's 280x36, was STILL big enough to overlap
    // something on Will's real workstation. Shrunk again (260x34 ->
    // 160x30 — ~46% less area; ComboBoxCompact itself also narrowed
    // 120->100dip in ControlBoxWindow.xaml to fit) and RightInsetDip
    // retuned so the box's own RIGHT edge stays anchored at the SAME
    // 40dip-from-window-right position round 3 used (300-260=40,
    // 200-160=40) — the one part of round 3's estimate this report
    // doesn't contradict (Will said "overlapping," never "too far
    // left/right"), so shrinking width/height without also re-guessing
    // the anchor point is the narrowest fix that responds to exactly what
    // he described. Height floor is NOT arbitrary: ControlBoxWindow.xaml's
    // outer Grid has Margin="6" on every side (12dip vertical) around a
    // MinHeight=18 ComboBox/Button row, so 30 is the smallest height that
    // doesn't clip that row — shrinking further would cut off the very
    // control this panel exists to show. Still NEEDS LIVE CONFIRMATION —
    // no live Pioneer/Order-mode screenshot has been available on this
    // Mac for any round so far; see this constant group's own doc
    // history above.
    private const double OrderModeControlBoxRightInsetDip = 200; // box's LEFT edge this far in from the window's RIGHT edge — 160 (new width) + 40dip clearance, same right-edge anchor point round 3 used, just a narrower box hanging off it
    private const double OrderModeControlBoxTopOffsetDip = 60;   // level with "Color Legend" itself, NOT the Actions/Tools/Search/Reports/Analysis menu row above it (see REVIEW FIX above) — NEEDS LIVE CONFIRMATION, see this constant group's own doc
    private const double OrderModeControlBoxWidthDip = 160;      // must match ControlBoxWindow.xaml's CompactOrderPanel sizing — round 4: shrunk from 260 (Will: "make it smaller")
    private const double OrderModeControlBoxHeightDip = 30;      // a single compact row — just the Mode dropdown, no toggles/buttons (see ControlBoxWindow.SetOrderAssistState) — round 4: shrunk from 34, floored at 30 to avoid clipping (see doc above)

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    /// <summary>
    /// Per-monitor DPI for a specific HWND (Windows 10 1607+ —
    /// comfortably below this app's existing Windows-10-2004+ floor, see
    /// MainWindow.xaml.cs's WdaExcludeFromCapture doc). Used as the
    /// SINGLE authoritative DPI source for every physical&lt;-&gt;DIP
    /// conversion below, queried against PIONEER's own HWND — simpler and
    /// more robust than depending on our own windows' post-move
    /// VisualTreeHelper.GetDpi timing (our windows only just moved onto
    /// whatever monitor Pioneer is on; Pioneer's own DPI is authoritative
    /// and available immediately, no settling time).
    /// </summary>
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    // ------------------------------------------------------------------
    // OWNER FEEDBACK (round 2, item 1) — broader "is PioneerRx the
    // foreground app" detection, independent of PioneerRxWindow.TryAttach's
    // narrower title-prefix match (Pre-Check/Edit/New Rx specifically).
    // See IsForegroundWindowOwnedByPioneerRx below.
    // ------------------------------------------------------------------
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    // ------------------------------------------------------------------
    // ROUND 7 ("the integrated control box moves down/over to a small
    // popup Pioneer opens above its main window ... it needs to stay put
    // at the top-right of the MAIN window"): replaces round 5's
    // GetAncestor(hwnd, GA_ROOTOWNER)-based owner walk — it only resolved
    // to the main window when the popup was OWNED, and PioneerRx opens
    // some top-level windows that aren't — with a POSITIVE identification
    // of PioneerRx's own main window via EnumWindows + MainWindowAnchorRule.
    // The GetAncestor call itself and its ForegroundAnchorRule decision
    // class (with its own tests) are both gone entirely now, not just
    // unused — see git history for round 5's original version of either.
    // See ResolveMainPioneerWindowAnchor and MainWindowAnchorRule's own
    // doc for the full design.
    // ------------------------------------------------------------------
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    // NOT readonly: MainWindow.xaml.cs's OnSaveSettingsClick rebuilds a
    // fresh OverlayViewModel whenever the engine paths change (a new
    // EngineClient needs a new OverlayViewModel around it — see that
    // handler) — UpdateViewModel keeps this coordinator pointed at
    // whichever instance is CURRENTLY live, so the integrated boxes/
    // control-box status never end up reading from a stale, orphaned
    // view model after a settings save.
    private OverlayViewModel _viewModel;
    private readonly OverlaySettings _settings;

    private IntegratedBoxesWindow? _boxesWindow;
    private ControlBoxWindow? _controlBox;
    private bool _boxesTopmostEstablished;
    private bool _controlBoxShown;
    private bool _boxesShown;

    /// <summary>Branch fix/feedback-from-ribbon: last value pushed via SetUpdateAvailable — kept here (not just in _controlBox) so EnsureControlBox can apply the current state to a box created AFTER an update was already discovered. See SetUpdateAvailable's own doc.</summary>
    private bool _updateAvailable;

    /// <summary>
    /// REVIEW FIX (invisible-app trap): true while the separate window has
    /// been revealed as a FALLBACK because PioneerRx isn't attached at all
    /// (closed/not running) — without this, Integrated mode with Pioneer
    /// closed would hide BOTH integrated windows (nothing to draw over)
    /// AND the separate window, leaving the whole app invisible with no
    /// affordance to recover or quit. Tracked separately from
    /// _boxesShown/_controlBoxShown so this only fires
    /// ShowSeparateWindowRequested/HideSeparateWindowRequested on the
    /// actual attach/detach EDGE, not every tick (a pharmacist who
    /// manually re-hides this fallback window mid-detached-state isn't
    /// fought by the next tick re-showing it).
    /// </summary>
    private bool _fallbackSeparateWindowShown;

    /// <summary>
    /// ITEM 2: true while the pharmacist has hidden the verdict BOXES
    /// layer via the control box's checkbox or the global `\` hotkey (the
    /// control box itself stays up either way). Deliberately session-only
    /// — an in-memory field, never written to OverlaySettings/settings.json
    /// — so a pharmacist can never inherit a hidden overlay left over from
    /// a previous shift; it always starts false on every app launch.
    /// </summary>
    private bool _boxesHiddenByToggle;

    /// <summary>
    /// 2026-08-18 (branch fix/precheck-mode-gate): the RxScreenMode last
    /// LOGGED by TickCore's PreCheckModeGate check below — null until the
    /// first tick with a window attached. Exists purely to throttle the
    /// diagnostic log line to "on change" (a new mode, or the very first
    /// observation) rather than every ~250ms poll tick, which would
    /// otherwise write the window's full title (see that log line's own
    /// PHI-caution doc) to the local log dozens of times a minute for as
    /// long as the pharmacist stays on the same screen — same "log
    /// transitions, not every tick" posture as IntegratedBoxesWindow.
    /// xaml.cs's own _diagLastOverHotspot.
    /// </summary>
    private RxScreenMode? _lastLoggedScreenMode;

    /// <summary>
    /// ROUND 7: the hwnd MainWindowAnchorRule.Resolve chose LAST tick as
    /// PioneerRx's main window, or IntPtr.Zero before anything's been
    /// chosen yet (app just launched, or a previous tick found nothing
    /// eligible). Fed back into Resolve every tick — see
    /// ResolveMainPioneerWindowAnchor — so the control box keeps
    /// anchoring to the SAME window even while a same-process popup or an
    /// entirely different app is foreground. Deliberately never reset
    /// except by Resolve itself finding the cached window no longer
    /// eligible, OR (ROUND 8) finding a DIFFERENT maximized PioneerRx
    /// window now in the foreground — see Resolve's own doc for why a
    /// brief gap in Pioneer being foreground still must NOT clear this.
    /// </summary>
    private IntPtr _cachedMainWindowHandle = IntPtr.Zero;

    /// <summary>
    /// REVIEWER FIX (round 7 follow-up — per-tick cost): pid -&gt; "is this
    /// a PioneerRx process" answers, cached ACROSS ticks (never cleared)
    /// so EnumeratePioneerTopLevelWindows pays for Process.GetProcessById
    /// (which opens a process handle) at most once per UNIQUE pid ever,
    /// not once per top-level window per tick. Never proactively evicted,
    /// deliberately kept simple: a stale TRUE entry self-corrects on its
    /// own the moment that PioneerRx process exits, since EnumWindows
    /// simply stops reporting any hwnd for that pid at all — nothing left
    /// to look the cache up for. A stale FALSE surviving a pid being
    /// reused by a genuinely different (possibly Pioneer) process is a
    /// real but vanishingly rare edge case, not worth extra bookkeeping
    /// for a ~250ms-tick UI-positioning feature. See IsPioneerProcessId.
    /// </summary>
    private readonly Dictionary<uint, bool> _pidIsPioneerCache = new();

    /// <summary>Raised when the pharmacist changes the Method toggle FROM THE CONTROL BOX — MainWindow.xaml.cs handles this the same way as its own Source radio buttons (persist + refresh), then calls SyncToggles() so both toggles stay in lockstep.</summary>
    public event EventHandler<VerificationMethod>? MethodToggleRequested;

    /// <summary>Item 1: raised when the control box's Refresh button is clicked — MainWindow.xaml.cs handles this identically to its own Refresh button (SafeRefreshAsync + SafeTickIntegratedOverlay).</summary>
    public event EventHandler? RefreshRequested;

    /// <summary>Item 8: raised when the control box's corner X button is clicked — MainWindow.xaml.cs handles this by calling its own Close(), routing through its EXISTING Closed cleanup path rather than this coordinator duplicating any shutdown logic.</summary>
    public event EventHandler? CloseApplicationRequested;

    /// <summary>Branch fix/feedback-from-ribbon: relays ControlBoxWindow.FeedbackRequested — MainWindow.xaml.cs subscribes to open Integrated/FeedbackWindow via its OpenFeedbackWindow helper, same dialog its own Feedback button opens.</summary>
    public event EventHandler? FeedbackRequested;

    /// <summary>Diagnose: relays ControlBoxWindow.DiagnoseRequested — MainWindow.xaml.cs subscribes to start the countdown capture (Diagnose/DiagnoseController.cs).</summary>
    public event EventHandler? DiagnoseRequested;

    /// <summary>Record steps: relays ControlBoxWindow.RecordStepsRequested — MainWindow.xaml.cs subscribes to toggle the recorder (Recorder/RecorderController.cs).</summary>
    public event EventHandler? RecordStepsRequested;

    private string _recordStepsText = "Record steps";
    private string? _recordStepsTooltip;

    /// <summary>Record steps: text/tooltip for the control box's button ("Record steps" / "Stop recording"); kept so a box created later gets them too.</summary>
    public void SetRecordStepsState(string text, string tooltip)
    {
        _recordStepsText = text;
        _recordStepsTooltip = tooltip;
        _controlBox?.SetRecordStepsState(text, tooltip);
    }

    private string? _diagnoseHint;

    /// <summary>Diagnose: tooltip for the control box's Diagnose button; kept so a box created later gets it too.</summary>
    public void SetDiagnoseHint(string tooltip)
    {
        _diagnoseHint = tooltip;
        _controlBox?.SetDiagnoseHint(tooltip);
    }

    /// <summary>Branch fix/feedback-from-ribbon: relays ControlBoxWindow.UpdateRequested — MainWindow.xaml.cs subscribes to launch the update via its TriggerUpdate helper, same one-click path as its own "Update ready" banner button.</summary>
    public event EventHandler? UpdateRequested;

    /// <summary>Raised when the classic separate window (MainWindow) should become visible — either DisplayMode switched to Separate, or the control box's "Open full view" button was clicked (which does NOT change DisplayMode — see SetDisplayMode).</summary>
    public event EventHandler? ShowSeparateWindowRequested;

    /// <summary>Raised when DisplayMode switched to Integrated — MainWindow.xaml.cs hides itself.</summary>
    public event EventHandler? HideSeparateWindowRequested;

    /// <summary>
    /// Raised by the control box's "Copy (safe)" button — MainWindow.xaml.cs
    /// handles this identically to its own "Copy logs (no HIPAA)" button
    /// (BuildCurrentLogBlob(redactPatient: true) + clipboard +
    /// ButtonFeedback.FlashSuccessAsync on the same Button that was
    /// clicked). 2026-08-13 (RXVERIFY-TROUBLESHOOT): CopyLogsRequested
    /// (the PHI-including "Copy" button's event) was removed along with
    /// the button itself — this is the only copy-logs event now.
    /// </summary>
    public event EventHandler<Button>? CopyLogsNoHipaaRequested;

    /// <summary>
    /// Raised at the end of every SyncToggles() call — i.e. any time
    /// Method or DisplayMode changed from EITHER toggle's origin.
    /// MainWindow.xaml.cs subscribes to re-sync its OWN Source/View radio
    /// buttons, so a change made from the control box (which MainWindow's
    /// own radios have no other way of finding out about) never leaves
    /// them showing stale state next time the pharmacist reveals the
    /// separate window.
    /// </summary>
    public event EventHandler? ToggleStateChanged;

    /// <summary>Raised when the poll-driven right-click detection (IntegratedBoxesWindow.PollCursorForHover — see HoverStateMachine, fix/hover-popup-live branch) fires over a verdict bar's hotspot — MainWindow.xaml.cs handles this by opening Integrated/ReportErrorWindow prefilled with the field's current verdict data. Wired once, in EnsureBoxesWindow, at construction. Payload extended (RXVERIFY-TROUBLESHOOT, 2026-08 round 2) with the physical click point — see ReportErrorRequestInfo's own doc — so the dialog can be positioned on the correct monitor of a multi-monitor workstation.</summary>
    public event EventHandler<ReportErrorRequestInfo>? ReportErrorRequested;

    /// <summary>
    /// Raised with the NEW checked state whenever the control box's
    /// "Order Assist" checkbox is clicked — see Integrated/ControlBoxWindow.cs
    /// OrderAssistToggleRequested. Deliberately a PLAIN bool, exactly like
    /// every other *Requested event on this class: this coordinator never
    /// references any OrderAssist.* type and never will — MainWindow.xaml.cs
    /// (the app's composition root) is the only place that both knows
    /// about this event AND owns an OrderAssist.OrderAssistCoordinator
    /// instance, so the verify flow's own composition class here stays
    /// completely decoupled from that separate, independently-toggled
    /// module (see OrderAssistCoordinator's class doc for why that
    /// decoupling matters — turn-off/split-off-as-its-own-module later).
    /// </summary>
    public event EventHandler<bool>? OrderAssistToggleRequested;

    /// <summary>Branch feat/reports-mode: relays ControlBoxWindow.ReportsModeRequested — MainWindow.xaml.cs subscribes to open/focus Reports/ReportsWindow.xaml.cs via its OpenOrFocusReportsWindow helper. Carries no state (see that event's own doc for why Reports isn't a sticky mode like Order) and never touches this coordinator's own display-mode/OrderAssist state.</summary>
    public event EventHandler? ReportsModeRequested;

    public IntegratedOverlayCoordinator(OverlayViewModel viewModel, OverlaySettings settings)
    {
        _viewModel = viewModel;
        _settings = settings;
    }

    /// <summary>See the _viewModel field doc — call after replacing MainWindow's OverlayViewModel instance (OnSaveSettingsClick).</summary>
    public void UpdateViewModel(OverlayViewModel viewModel) => _viewModel = viewModel;

    /// <summary>
    /// Single source of truth for changing DisplayMode — both MainWindow's
    /// own toggle and the control box's toggle route through this so the
    /// setting, both windows' toggle UI, and the classic window's
    /// visibility can never drift out of sync. Persists immediately (same
    /// pattern as MainWindow.OnMethodChanged for Method).
    ///
    /// REVIEW FIX: the body is wrapped so a settings-save I/O hiccup or a
    /// downstream *Requested subscriber throwing can never propagate out
    /// of a toggle click and crash the app — same catch-and-degrade
    /// posture as Tick() below. Tick() itself is called outside the try
    /// since it's already internally exception-safe.
    /// </summary>
    public void SetDisplayMode(DisplayMode mode)
    {
        try
        {
            var changed = _settings.DisplayMode != mode;
            _settings.DisplayMode = mode;
            _settings.Save();
            SyncToggles();

            if (changed)
            {
                if (mode == DisplayMode.Integrated) HideSeparateWindowRequested?.Invoke(this, EventArgs.Empty);
                else ShowSeparateWindowRequested?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception)
        {
            // Best-effort only — the pharmacist can just try the toggle
            // again; there's nothing more useful to do from here than
            // let the next Tick() re-evaluate visibility from scratch.
        }

        Tick();
    }

    /// <summary>
    /// "Red box on wrong fields" option (OverlaySettings.RedBoxOutline).
    /// Single entry point for both the control box's checkbox and
    /// MainWindow's: persists immediately (same try/catch posture as
    /// SetDisplayMode — a save failure must never crash a click), syncs both
    /// checkboxes, then Tick()s so the boxes redraw right away from the
    /// already-read verdicts (UpdateBoxes rebuilds from the view model and
    /// reads the setting) instead of waiting for the next poll.
    /// </summary>
    public void SetRedBoxOutline(bool enabled)
    {
        try
        {
            _settings.RedBoxOutline = enabled;
            _settings.Save();
            SyncToggles();
        }
        catch (Exception)
        {
            // Best-effort only — the pharmacist can click again.
        }

        Tick();
    }

    /// <summary>Pushes current settings into the control box's toggles (if it exists yet) without re-raising its *Requested events, then raises ToggleStateChanged so MainWindow can do the same for its own radio buttons — call after any settings mutation, regardless of which toggle's UI originated it.</summary>
    public void SyncToggles()
    {
        _controlBox?.SetToggleState(_settings.Method, _settings.DisplayMode);
        _controlBox?.SetRedBoxOutlineState(_settings.RedBoxOutline);
        // Plain bool read straight from settings — see
        // OrderAssistToggleRequested's doc for why this is the only
        // OrderAssist-related state this class ever touches.
        _controlBox?.SetOrderAssistState(_settings.OrderAssistEnabled);
        ToggleStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Branch fix/feedback-from-ribbon: mirrors _updateService.LastKnownUpdateAvailable
    /// (owned by MainWindow.xaml.cs — this coordinator has no update-check
    /// logic of its own, same "never touches things outside its own
    /// layer" posture as everything else here) onto the control box's
    /// UpdateDotButton. Called from MainWindow.xaml.cs's ApplyUpdateBannerState
    /// every time that method runs, so the ribbon dot and the MainWindow
    /// banner can never drift out of sync. Stores the value even when
    /// _controlBox doesn't exist yet — see EnsureControlBox's own
    /// SetUpdateAvailable call for why.
    /// </summary>
    public void SetUpdateAvailable(bool available)
    {
        _updateAvailable = available;
        _controlBox?.SetUpdateAvailable(available);
    }

    /// <summary>
    /// Call on every ~250ms tick (MainWindow's existing auto-watch timer),
    /// after Loaded's first refresh, and after a manual Refresh click —
    /// the same cadence the rest of the app already uses for "is anything
    /// different" polling. A no-op (one enum comparison) whenever
    /// DisplayMode is Separate, so this costs nothing for the common case.
    ///
    /// REVIEW FIX: wraps TickCore in try/catch — PioneerRxWindow.TryAttach
    /// is documented to RETHROW if the shared UIA automation session
    /// itself goes bad (see its class doc "self-heal" catch block); every
    /// PRE-EXISTING caller routes through MainWindow's SafeRefreshAsync/
    /// SafeWatchAsync, which already catch this. This coordinator's own
    /// TryAttach calls (in TickCore) had no equivalent guard, so a
    /// transient accessibility hiccup would propagate out of an
    /// async-void DispatcherTimer tick with no DispatcherUnhandledException
    /// handler installed — i.e. crash the WHOLE process, Separate mode
    /// included, since it shares this one process. Degrades to "hide
    /// everything integrated" on any failure; the next tick tries again
    /// from a clean slate (TryAttach's own shared-session self-heal
    /// already handles recovering the underlying automation session).
    /// MainWindow.xaml.cs additionally wraps every call site to this
    /// method the same way (belt-and-suspenders), per the same review.
    /// </summary>
    public void Tick()
    {
        try
        {
            TickCore();
        }
        catch (Exception)
        {
            HideControlBoxIfShown();
            HideBoxesIfShown();
        }
    }

    private void TickCore()
    {
        if (_settings.DisplayMode != DisplayMode.Integrated)
        {
            // RE-REVIEW FIX (see FallbackSeparateWindowRule's class doc
            // for the confirmed regression this closes): leaving
            // Integrated mode must clear the fallback bookkeeping WITHOUT
            // raising HideSeparateWindowRequested — MainWindow's
            // visibility for THIS transition is already owned by
            // SetDisplayMode's own Show/HideSeparateWindowRequested call.
            ApplyFallbackDecision(FallbackSeparateWindowRule.Decide(isIntegratedMode: false, isPioneerAttached: false, _fallbackSeparateWindowShown));
            HideBoxesIfShown();
            HideControlBoxIfShown();
            return;
        }

        // LOGIN SCREEN (Will, 2026-10-22): while PioneerRx's login window
        // ("Logon to PioneerRx") is visible, hide EVERY integrated part
        // (control box, boxes, and via HideAndResetHover the hover popup).
        // Restores itself on the next tick once the window is gone.
        // LoginWindowMonitor never throws and returns false (= shown) on
        // any detection failure, so this can never leave the overlay
        // permanently hidden. The login window means PioneerRx exists, so
        // the "Waiting for PioneerRx" fallback window is hidden too (only
        // if this mechanism showed it); once login closes the normal
        // decision below runs again and can bring it back.
        if (LoginWindowMonitor.IsLoginWindowVisible())
        {
            ApplyFallbackDecision(FallbackSeparateWindowRule.Decide(isIntegratedMode: true, isPioneerAttached: true, _fallbackSeparateWindowShown));
            HideControlBoxIfShown();
            HideBoxesIfShown();
            return;
        }

        // NARROW attach: a Pre-Check/Edit/New-Rx window specifically —
        // required for the boxes layer, which needs real field rects to
        // draw over (see FieldReader.ReadEnteredFieldRects). Unchanged
        // from before this round.
        //
        // Efficiency (Will, MSG#1850): reuse the attach the same poll tick's
        // WatchAsync (GetScreenSignature) did a few ms ago instead of a
        // second attach — see AttachMemoPolicy. A tick that did real work
        // in between (a refresh awaiting OCR) is older than the limit and
        // attaches fresh, as before.
        using var window = PioneerRxWindow.TryAttach(AttachMemoPolicy.MaxReuseAgeMs);
        var isRxScreenAttached = window is not null;

        // BROAD foreground check (round 2, item 1): is PioneerRx the app
        // the pharmacist is currently looking at, REGARDLESS of which
        // screen (queue, search, dashboard, or a specific Rx) — see
        // IsForegroundWindowOwnedByPioneerRx. This is what gates the
        // CONTROL BOX. It must NOT also gate the fallback-to-separate-window
        // decision below (round-3 fix — see PioneerPresence's doc for the
        // bug that caused: conflating "not in front right now" with
        // "doesn't exist" popped the fallback window at every launch and
        // on every alt-tab away from Pioneer).
        //
        // ROUND 7: this ONLY answers "is some PioneerRx window in front
        // right now" — a deliberately separate question from "WHICH of
        // PioneerRx's windows should the control box anchor to" (see
        // ResolveMainPioneerWindowAnchor below). Conflating those two
        // questions via GetAncestor/GA_ROOTOWNER was round 5's bug.
        var hasForegroundPioneerWindow = IsForegroundWindowOwnedByPioneerRx();

        // ROUND 3 FIX: the fallback rule needs its OWN, broader signal —
        // "does PioneerRx exist anywhere on the system" — independent of
        // whether it's currently in front. isRxScreenAttached and
        // hasForegroundPioneerWindow above already answer this for free
        // when either is true; DoesPioneerRxProcessExist (a single
        // process-name lookup, no window enumeration) is only called
        // when BOTH are false, so this stays cheap on the common tick
        // where Pioneer IS already known to be around. See
        // PioneerPresence.Exists (pure) and FallbackSeparateWindowRule's
        // own doc (unchanged — only the SIGNAL fed into it changes here).
        var pioneerExists = PioneerPresence.Exists(isRxScreenAttached, hasForegroundPioneerWindow, !isRxScreenAttached && !hasForegroundPioneerWindow && DoesPioneerRxProcessExist());

        // REVIEW FIX (invisible-app trap): PioneerRx doesn't exist
        // anywhere on the system (closed entirely) — both integrated
        // windows are about to hide below, which would otherwise leave
        // the WHOLE APP invisible with no affordance to recover (wait for
        // Pioneer, or switch back to Separate) or quit. Reveal the
        // separate window's own existing "Waiting for a PioneerRx..."
        // state instead — no new UI needed, and its own View toggle/
        // close button double as the recover/quit affordance. See
        // FallbackSeparateWindowRule for the pure edge-only Show/Hide
        // decision (never fights a pharmacist who manually re-hides it,
        // never hides a window they opened themselves via "Open full
        // view").
        ApplyFallbackDecision(FallbackSeparateWindowRule.Decide(isIntegratedMode: true, isPioneerAttached: pioneerExists, _fallbackSeparateWindowShown));

        if (!pioneerExists)
        {
            HideControlBoxIfShown();
            HideBoxesIfShown();
            return;
        }

        if (!hasForegroundPioneerWindow)
        {
            // ROUND 3 FIX: PioneerRx EXISTS but isn't the foreground app
            // right now (launched from a terminal that's still focused,
            // or the pharmacist alt-tabbed to something else briefly) —
            // hide the integrated UI quietly, WITHOUT popping the
            // fallback separate window (that's reserved for "Pioneer
            // doesn't exist at all", handled above). The control box/
            // boxes reappear on their own next tick once Pioneer regains
            // focus.
            HideControlBoxIfShown();
            HideBoxesIfShown();
            return;
        }

        // CONTROL BOX: reaching here already means
        // IntegratedVisibilityGate.ShouldShowControlBox(hasForegroundPioneerWindow)
        // is true (the !hasForegroundPioneerWindow branch above returned
        // early).
        //
        // ROUND 7: anchors to PioneerRx's POSITIVELY-identified, STICKY
        // main window (see ResolveMainPioneerWindowAnchor and
        // MainWindowAnchorRule's own doc) rather than the narrow Rx-screen
        // window or the raw foreground rect — a popup Pioneer opens above
        // its main window (owned or not) never moves this anchor, since
        // it's never even a candidate for "main window" unless it's
        // itself maximized.
        var mainWindowAnchor = ResolveMainPioneerWindowAnchor();

        if (mainWindowAnchor is null)
        {
            // No eligible PioneerRx top-level window at all right now
            // (e.g. every one is momentarily minimized/invisible) —
            // nothing sane to anchor the control box to.
            HideControlBoxIfShown();
        }
        else
        {
            var (controlBoxHandle, controlBoxBounds) = mainWindowAnchor.Value;
            var isControlBoxMaximized = IsZoomed(controlBoxHandle);

            UpdateControlBox(controlBoxHandle, controlBoxBounds, isControlBoxMaximized);
        }

        // MODE EXCLUSIVITY (owner's live pharmacy report, 2026-08-14:
        // "activating 'Order mode' instead of Verify mode ... make sure
        // that the logic will work"): while Order Assist is enabled, the
        // verify boxes/hover layer is suppressed entirely — see
        // VerifyModeGate's own doc. The narrow Rx-screen `window` attach
        // above is still paid for regardless of mode (it already feeds
        // pioneerExists/the fallback-separate-window trap, unconditionally,
        // before this point), but every ADDITIONAL per-field UIA/tab-gate
        // read below (CommonTabGate, RxIdentityGate, field-rect
        // resolution) is real, avoidable cost while in Order mode, whose
        // result could never be shown anyway. Switching back to Verify
        // mode needs no separate "resume" step — this just stops
        // short-circuiting on the very next tick.
        if (VerifyModeGate.ShouldSuppressVerifyBoxes(_settings.OrderAssistEnabled))
        {
            HideBoxesIfShown();
            return;
        }

        // PRE-CHECK MODE GATE (2026-08-18, Will verbatim: "RxVerify verify
        // mode should only do checks when in Pre-Check mode (from title
        // bar), not when in other modes, like Edit Rx") — see
        // PreCheckModeGate's own doc. Only meaningful once a specific Rx
        // screen is attached at all (isRxScreenAttached); an unattached
        // `window` has no title to classify and was never going to show
        // boxes anyway (IntegratedVisibilityGate.ShouldShowBoxes already
        // requires isRxScreenAttached below). Placed here — AFTER the
        // narrow attach (which still unconditionally feeds
        // pioneerExists/RxNumber/etc. above, unaffected by this gate) but
        // BEFORE CommonTabGate/RxIdentityGate's per-field UIA work further
        // down — for the identical "skip real, avoidable cost whose result
        // could never be shown anyway" reasoning as the VerifyModeGate
        // check just above. Does NOT touch OrderAssist (see
        // PreCheckModeGate's own SCOPE doc) or the Separate window's own
        // verdict table/OverlayViewModel's background refresh — only what
        // this method itself draws over Pioneer.
        if (isRxScreenAttached)
        {
            var screenMode = window!.ScreenMode;
            var shouldRunVerifyChecks = PreCheckModeGate.ShouldRunVerifyChecks(screenMode);

            if (screenMode != _lastLoggedScreenMode)
            {
                _lastLoggedScreenMode = screenMode;

                // PHI CAUTION: the observed title is logged HERE ONLY —
                // OcrLogger's local per-day log file (already not
                // HIPAA-free as a whole, see Diagnostics/LogTailBuilder.cs's
                // class doc), never anything that leaves this machine.
                // "[PRECHECK-GATE]" is deliberately NOT one of
                // LogTailBuilder.IsSafeLine's two allow-listed tags
                // ("Timing: " / "[RIGHTCLICK-DIAG]"), so this line can
                // never be pulled into a submitted report's logTail — same
                // "window titles stay off the report allowlist" exclusion
                // OrderAssistCoordinator's own window-title diagnostic
                // line already relies on (see that class's
                // LogNoMatchDiagnosticsIfNeeded doc).
                string? observedTitle;
                try { observedTitle = window.WindowElement.Name; } catch { observedTitle = null; }
                OcrLogger.LogTiming($"[PRECHECK-GATE] mode changed to {screenMode} shouldRunVerifyChecks={shouldRunVerifyChecks} title=\"{observedTitle}\"");
            }

            if (!shouldRunVerifyChecks)
            {
                HideBoxesIfShown();
                return;
            }
        }

        // BOXES: still requires the NARROW Rx-screen attach, that specific
        // window being foreground, maximized, and verified content. A
        // pharmacist parked on PioneerRx's queue/search screen
        // (isRxScreenAttached false) never draws boxes, since there's no
        // specific Rx's fields to draw them over.
        var isRxScreenForeground = isRxScreenAttached && GetForegroundWindow() == window!.NativeWindowHandle;
        var isRxScreenMaximized = isRxScreenAttached && IsZoomed(window!.NativeWindowHandle);
        var hasVerifiableContent = isRxScreenAttached && !_viewModel.HasNonEscriptMessage && _viewModel.Categories.Any(c => c.HasData);

        // TAB GATE (owner report — the round 4 addendum item 6 proxy
        // below did NOT actually hide boxes when the pharmacist switched
        // off the outer Common tab: RxDetailsPanel's field elements
        // evidently keep non-empty BoundingRectangles even while a
        // different outer tab, e.g. Patient Education/Interactions/Fill
        // History, is showing). Uia/CommonTabGate.cs now reads a
        // confirmed signal instead — the outer Common TabItem's
        // SelectionItemPattern.IsSelected (PRIMARY), falling back to the
        // cntCommonTab pane's presence/IsOffscreen (SECONDARY, see
        // FieldMap.OuterCommonPaneAutomationId) — computed once per tick
        // here and passed into IntegratedVisibilityGate.ShouldShowBoxes,
        // which short-circuits to hidden on CommonTabState.Off regardless
        // of every other input. Only meaningful while a specific Rx
        // screen is attached (there's nothing to walk otherwise).
        var commonTabState = isRxScreenAttached
            ? CommonTabGate.DetermineState(new UiaTreeWalker(window!.WindowElement), window!.NativeWindowHandle)
            : CommonTabState.Unknown;

        // ADDENDUM item 6 (tab gate) — ORIGINAL best-effort proxy for
        // "PioneerRx is actually on the Common tab right now", kept as
        // the FALLBACK layer for whenever commonTabState above comes back
        // Unknown (this Pioneer version's tree shape differs from the two
        // confirmed dumps) — see IntegratedVisibilityGate.ShouldShowBoxes.
        // No confirmed UIA AutomationId existed for the outer tab strip
        // itself when this proxy was written (Common/Patient Education/
        // Interactions/Fill History/... — a DIFFERENT, outer tab control
        // than FieldMap.CenterTabControlAutomationId's Dispense/Image/
        // Escript/DUR-More strip, which lives INSIDE Common); two of its
        // children are confirmed now (see FieldMap.OuterCommonTabNamePrefix/
        // OuterCommonPaneAutomationId), which is what CommonTabGate uses.
        // If NONE of the entered fields resolved to an on-screen rect
        // this tick, that's still a reasonable secondary signal the
        // Common tab isn't the active one.
        var hasResolvableFieldRects = _viewModel.Categories.SelectMany(c => c.Rows).Any(r => r.ScreenRect.HasValue);

        // ADDENDUM item 7 (priority — stale-box false-assurance hazard):
        // compare the Rx PioneerRx is showing RIGHT NOW against the Rx the
        // currently-displayed verdicts were actually computed for — see
        // RxIdentityGate's doc. This is the SAME check
        // HideBoxesIfRxIdentityChanged runs synchronously on
        // TitleChangeWatcher's near-instant event (see that method); this
        // copy is the ~250ms poll's safety net for whatever that
        // event-driven path might miss.
        var currentRxIdentity = isRxScreenAttached ? window!.RxNumber : null;
        var isRxIdentityStale = RxIdentityGate.IsStale(currentRxIdentity, _viewModel.CurrentVerdictsRxIdentity);

        // Same idea for the SCREEN NAME (Will, MSG#1850): "Pre-Check Rx"
        // becoming "Edit Rx" on the SAME Rx number leaves the Rx identity
        // unchanged, but the boxes must still clear — see ScreenIdentity.
        var currentScreenName = isRxScreenAttached ? window!.ScreenName : null;
        var isScreenStale = ScreenIdentity.IsStale(currentScreenName, _viewModel.CurrentVerdictsScreenName);

        var showBoxes = IntegratedVisibilityGate.ShouldShowBoxes(
            isRxScreenAttached, isRxScreenForeground, isRxScreenMaximized, hasVerifiableContent,
            hasResolvableFieldRects, _boxesHiddenByToggle, commonTabState) && !isRxIdentityStale && !isScreenStale;

        if (showBoxes)
        {
            UpdateBoxes(window!);
        }
        else
        {
            HideBoxesIfShown();
        }
    }

    /// <summary>
    /// ADDENDUM item 7 (priority): called SYNCHRONOUSLY from
    /// MainWindow.xaml.cs's TitleChangeWatcher callback — near-instant
    /// (~50ms debounce), BEFORE the resulting SafeWatchAsync/RefreshAsync
    /// has even started, let alone completed. Closes the gap between
    /// "PioneerRx's title changed" and "the next ~250ms poll tick would
    /// have caught it anyway": without this, a previous Rx's stale
    /// green/red boxes stay floating over the NEW prescription's
    /// (different) field positions for however long the refresh takes
    /// (UIA reads + an engine subprocess round-trip — easily 50-300ms+),
    /// which is exactly the "looks like it's already been checked" false-
    /// assurance hazard the owner flagged as this round's top priority.
    /// Only ever HIDES — never shows; TickCore's own regular gates are
    /// what bring the boxes back once the new Rx's verdicts arrive.
    /// Wrapped in try/catch for the same reason as Tick() (PioneerRxWindow.
    /// TryAttach can rethrow on a bad shared UIA session) — a failure here
    /// just means this ONE early-hide attempt is skipped; TickCore's own
    /// RxIdentityGate check on the very next poll tick is the safety net.
    /// </summary>
    public void HideBoxesIfRxIdentityChanged()
    {
        if (_settings.DisplayMode != DisplayMode.Integrated) return;

        try
        {
            using var window = PioneerRxWindow.TryAttach();
            var currentRxIdentity = window?.RxNumber;

            // Screen name too (Will, MSG#1850): a same-Rx screen change
            // ("Pre-Check Rx" -> "Edit Rx") must clear the boxes as well.
            // A missing window leaves screen name null, which only counts
            // as stale against a known verdict screen — never hides when
            // there are no verdicts at all.
            if (RxIdentityGate.IsStale(currentRxIdentity, _viewModel.CurrentVerdictsRxIdentity)
                || ScreenIdentity.IsStale(window?.ScreenName, _viewModel.CurrentVerdictsScreenName))
            {
                HideBoxesIfShown();
            }
        }
        catch (Exception)
        {
            // Best-effort only — see method doc.
        }
    }

    /// <summary>
    /// IMMEDIATE hide, called straight from the WinEvent hooks
    /// (TitleChangeWatcher's onImmediate: the tracked Rx window being
    /// destroyed or hidden, PioneerRx or another app taking the
    /// foreground) — Will, MSG#1850: boxes must clear the moment the Rx
    /// window closes, hides, or another window/screen takes over, not up to
    /// ~250ms later at the next poll tick. Runs the same staleness checks
    /// the poll tick does, but ONLY ever hides (never shows, never
    /// refreshes); TickCore remains the safety net and brings boxes back.
    /// Cheap: nothing at all when no boxes are showing, otherwise one
    /// fresh attach plus native foreground/title comparisons.
    /// <paramref name="eventAgeMs"/> is how long ago the OS raised the
    /// event (hook delivery delay), so the logged change-&gt;hidden number
    /// starts at the real change rather than at this callback.
    /// </summary>
    public void HideBoxesNow(DetectionSource source, long eventAgeMs)
    {
        if (_settings.DisplayMode != DisplayMode.Integrated) return;
        if (!_boxesShown) return; // nothing to hide — and nothing to measure

        try
        {
            var nowMs = CheckSpeedTracker.NowMs();
            using var window = PioneerRxWindow.TryAttach();

            var shouldHide = window is null
                || GetForegroundWindow() != window.NativeWindowHandle
                || RxIdentityGate.IsStale(window.RxNumber, _viewModel.CurrentVerdictsRxIdentity)
                || ScreenIdentity.IsStale(window.ScreenName, _viewModel.CurrentVerdictsScreenName);

            if (!shouldHide) return;

            _viewModel.CheckSpeed.MarkScreenChange(source, nowMs - Math.Max(0, eventAgeMs));
            HideBoxesIfShown();
        }
        catch (Exception)
        {
            // Best-effort only — the 250ms poll tick is the safety net.
        }
    }

    /// <summary>
    /// OWNER FEEDBACK (round 2, item 1): broader "is PioneerRx the app
    /// the pharmacist is currently looking at" check — unlike
    /// PioneerRxWindow.TryAttach (which only matches a Pre-Check/Edit/
    /// New-Rx TITLED window, needed for field-reading), this matches the
    /// CURRENT FOREGROUND window purely by its owning PROCESS name
    /// (FieldMap.TargetProcessNames), regardless of which PioneerRx
    /// screen it's showing. Never throws: any failure (process exited
    /// between calls, access denied, etc.) is treated as "not PioneerRx"
    /// — Tick()'s own try/catch is a backstop, not the expected path
    /// here.
    ///
    /// ROUND 7: this is now ONLY the show/hide gating signal — it says
    /// nothing about WHERE to anchor. See ResolveMainPioneerWindowAnchor
    /// for that (a deliberately separate question — see
    /// MainWindowAnchorRule's doc for the round-5 bug that came from
    /// conflating the two).
    /// </summary>
    private static bool IsForegroundWindowOwnedByPioneerRx()
    {
        var hwnd = GetForegroundWindow();
        return hwnd != IntPtr.Zero && IsOwnedByPioneerRx(hwnd);
    }

    /// <summary>
    /// True when <paramref name="hwnd"/> belongs to a process named in
    /// FieldMap.TargetProcessNames — used only by
    /// IsForegroundWindowOwnedByPioneerRx above, which does exactly ONE
    /// of these per tick (the single current foreground hwnd), so an
    /// uncached Process.GetProcessById here is fine. EnumeratePioneerTopLevelWindows
    /// below has a very different cost profile (up to one call per
    /// top-level window on the whole desktop, every ~250ms tick) and uses
    /// its own cached IsPioneerProcessId instead — see that method's doc.
    /// </summary>
    private static bool IsOwnedByPioneerRx(IntPtr hwnd)
    {
        try
        {
            GetWindowThreadProcessId(hwnd, out var processId);
            using var process = Process.GetProcessById((int)processId);
            return FieldMap.TargetProcessNames.Any(name => string.Equals(process.ProcessName, name, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Cached wrapper around the same FieldMap.TargetProcessNames check as IsOwnedByPioneerRx, keyed by pid instead of hwnd — see _pidIsPioneerCache's own doc for why EnumeratePioneerTopLevelWindows needs this cached and IsOwnedByPioneerRx doesn't.</summary>
    private bool IsPioneerProcessId(uint processId)
    {
        if (_pidIsPioneerCache.TryGetValue(processId, out var cached)) return cached;

        bool isPioneer;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            isPioneer = FieldMap.TargetProcessNames.Any(name => string.Equals(process.ProcessName, name, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            isPioneer = false;
        }

        _pidIsPioneerCache[processId] = isPioneer;
        return isPioneer;
    }

    /// <summary>
    /// ROUND 7: resolves PioneerRx's MAIN window (see MainWindowAnchorRule's
    /// own doc for the full design) and returns its current hwnd/rect, or
    /// null if none is eligible right now. Enumerates every CURRENT
    /// top-level window owned by a PioneerRx process into plain Win32 data
    /// (EnumeratePioneerTopLevelWindows) and hands it, together with
    /// whichever hwnd was chosen LAST tick (_cachedMainWindowHandle), to
    /// MainWindowAnchorRule.Resolve — that cached handle is what makes the
    /// anchor STICKY across ticks. Updates _cachedMainWindowHandle to
    /// whatever Resolve returns (IntPtr.Zero if nothing was eligible) so
    /// the NEXT tick's Resolve call has the right memory.
    ///
    /// ROUND 8: also passes the CURRENT foreground hwnd (a fresh
    /// GetForegroundWindow() call — this method is only reached once
    /// TickCore already knows SOME PioneerRx window is foreground, but not
    /// which one) so Resolve can re-anchor within one ~250ms tick when the
    /// pharmacist switches focus to their other maximized PioneerRx
    /// instance — see Resolve's own doc for the full multi-instance
    /// design. No WinEventHook needed: this poll tick already runs every
    /// ~250ms regardless, so having Resolve simply prefer a newly-
    /// foregrounded main window achieves the same result as a hook-driven
    /// re-anchor with a smaller, safer diff.
    /// </summary>
    private (IntPtr Handle, Rectangle Bounds)? ResolveMainPioneerWindowAnchor()
    {
        var candidates = EnumeratePioneerTopLevelWindows();
        var anchor = MainWindowAnchorRule.Resolve(_cachedMainWindowHandle, candidates, GetForegroundWindow());
        _cachedMainWindowHandle = anchor?.Handle ?? IntPtr.Zero;
        return anchor is { } a ? (a.Handle, a.Bounds) : null;
    }

    /// <summary>
    /// EnumWindows over every top-level window on the system, keeping only
    /// the ones owned by a PioneerRx process and reading the plain Win32
    /// state MainWindowAnchorRule.Candidate needs for each: minimized/
    /// maximized state and its rect. A window whose rect can't be read
    /// (GetWindowRect failure) is skipped entirely rather than included
    /// with a degenerate rect — same "never trust a failed read" posture
    /// as MainWindowAnchorRule.IsSaneWindowRect's own degenerate-but-
    /// succeeded case.
    ///
    /// REVIEWER FIX (round 7 follow-up — per-tick cost): this callback
    /// runs for EVERY top-level window on the desktop, every ~250ms tick,
    /// so it's ordered to be as cheap as possible for the common case
    /// (most top-level windows on a real desktop — message-only windows,
    /// hidden helper windows, etc. — are invisible and aren't PioneerRx
    /// at all): IsWindowVisible is checked FIRST, before any process
    /// lookup, since it's a single cheap Win32 call with no process
    /// handle involved; only visible windows pay for
    /// GetWindowThreadProcessId + the cached IsPioneerProcessId lookup.
    /// Selection semantics are unchanged for visible windows — every
    /// visible, PioneerRx-owned window with a readable rect still becomes
    /// a candidate, with IsVisible now simply hardcoded true rather than
    /// re-queried, since reaching this point already proved it.
    /// </summary>
    private List<MainWindowAnchorRule.Candidate> EnumeratePioneerTopLevelWindows()
    {
        var candidates = new List<MainWindowAnchorRule.Candidate>();

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true; // keep enumerating — cheapest possible check, no process lookup at all

            GetWindowThreadProcessId(hWnd, out var processId);
            if (!IsPioneerProcessId(processId)) return true; // keep enumerating

            if (!GetWindowRect(hWnd, out var rect)) return true; // keep enumerating

            candidates.Add(new MainWindowAnchorRule.Candidate(
                hWnd,
                IsVisible: true, // already confirmed above
                IsMinimized: IsIconic(hWnd),
                IsMaximized: IsZoomed(hWnd),
                Bounds: Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom)));

            return true; // keep enumerating — need every candidate, not just the first
        }, IntPtr.Zero);

        return candidates;
    }

    /// <summary>
    /// ROUND 3 FIX: does a PioneerRx process exist ANYWHERE on the
    /// system, foreground or not, minimized or not — a process-name
    /// lookup per FieldMap.TargetProcessNames (no window enumeration at
    /// all), only ever called from TickCore when both the narrow
    /// (isRxScreenAttached) and broad (hasForegroundPioneerWindow) checks
    /// have already come back false, so the common case (Pioneer already
    /// known to be around) never pays for this. This is the signal
    /// PioneerPresence.Exists combines with those other two to feed
    /// FallbackSeparateWindowRule — see that class's doc for why the
    /// fallback needs THIS question, not "is Pioneer in front right now".
    /// Checks each candidate name in order and stops at the first hit;
    /// every returned Process handle (for every name looked up, whether
    /// it matched or not) is disposed; any failure for a given name (WMI
    /// hiccup, etc.) is treated as "no match for that name" and moves on
    /// to the next, rather than aborting the whole check.
    /// </summary>
    private static bool DoesPioneerRxProcessExist()
    {
        foreach (var processName in FieldMap.TargetProcessNames)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(processName);
            }
            catch
            {
                continue;
            }

            try
            {
                if (processes.Length > 0) return true;
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }
        }

        return false;
    }

    /// <summary>
    /// TRAY: "does PioneerRx exist anywhere on the system right now" for
    /// TrayController, in EITHER display mode (TickCore only runs this
    /// question in Integrated mode). Same signal as TickCore's own
    /// PioneerPresence.Exists call, cheapest check first: the foreground
    /// window's process, then the process-name lookup, then the login
    /// window (which means PioneerRx exists, see TickCore). An attached
    /// Pre-Check/Edit/New-Rx window always belongs to a PioneerRx process,
    /// so the process lookup already covers it. Never throws.
    /// </summary>
    public static bool ProbePioneerPresence()
    {
        try
        {
            var foreground = IsForegroundWindowOwnedByPioneerRx();
            var processExists = !foreground && DoesPioneerRxProcessExist();
            if (PioneerPresence.Exists(false, foreground, processExists)) return true;
            return LoginWindowMonitor.IsLoginWindowVisible();
        }
        catch
        {
            // On any failure assume PioneerRx is there: a probe hiccup must
            // never push the app into the tray (the quiet, safe side).
            return true;
        }
    }

    /// <summary>Applies a FallbackSeparateWindowRule.Decide() result: updates the flag, then raises at most one of Show/HideSeparateWindowRequested per the decision.</summary>
    private void ApplyFallbackDecision(FallbackWindowDecision decision)
    {
        _fallbackSeparateWindowShown = decision.NewFallbackShown;
        if (decision.RaiseShow) ShowSeparateWindowRequested?.Invoke(this, EventArgs.Empty);
        if (decision.RaiseHide) HideSeparateWindowRequested?.Invoke(this, EventArgs.Empty);
    }

    private ControlBoxWindow EnsureControlBox()
    {
        if (_controlBox is not null) return _controlBox;

        _controlBox = new ControlBoxWindow();
        if (_diagnoseHint is not null) _controlBox.SetDiagnoseHint(_diagnoseHint);
        if (_recordStepsTooltip is not null) _controlBox.SetRecordStepsState(_recordStepsText, _recordStepsTooltip);
        _controlBox.MethodChangeRequested += (_, method) => MethodToggleRequested?.Invoke(this, method);
        _controlBox.DisplayModeChangeRequested += (_, mode) => SetDisplayMode(mode);
        _controlBox.RedBoxOutlineChangeRequested += (_, on) => SetRedBoxOutline(on);
        _controlBox.CopyLogsNoHipaaRequested += (_, button) => CopyLogsNoHipaaRequested?.Invoke(this, button);
        _controlBox.OpenSeparateWindowRequested += (_, _) => ShowSeparateWindowRequested?.Invoke(this, EventArgs.Empty);
        _controlBox.RefreshRequested += (_, _) => RefreshRequested?.Invoke(this, EventArgs.Empty);
        _controlBox.CloseApplicationRequested += (_, _) => CloseApplicationRequested?.Invoke(this, EventArgs.Empty);
        _controlBox.OrderAssistToggleRequested += (_, enabled) => OrderAssistToggleRequested?.Invoke(this, enabled);
        _controlBox.ReportsModeRequested += (_, _) => ReportsModeRequested?.Invoke(this, EventArgs.Empty);
        _controlBox.FeedbackRequested += (_, _) => FeedbackRequested?.Invoke(this, EventArgs.Empty);
        _controlBox.DiagnoseRequested += (_, _) => DiagnoseRequested?.Invoke(this, EventArgs.Empty);
        _controlBox.RecordStepsRequested += (_, _) => RecordStepsRequested?.Invoke(this, EventArgs.Empty);
        _controlBox.UpdateRequested += (_, _) => UpdateRequested?.Invoke(this, EventArgs.Empty);
        _controlBox.HideOverlayToggleRequested += (_, hidden) =>
        {
            // ITEM 2: update the session-only flag and re-evaluate
            // visibility IMMEDIATELY (don't wait for the next ~250ms
            // tick) — matches the existing pattern for every other
            // toggle in this app (Method/DisplayMode both trigger an
            // instant refresh/Tick rather than waiting for the poll).
            _boxesHiddenByToggle = hidden;
            Tick();
        };
        SyncToggles();
        // Branch fix/feedback-from-ribbon: a freshly-created control box
        // starts with UpdateDotButton Collapsed (its own XAML default) —
        // push the coordinator's already-known state into it immediately,
        // same "external sync on construction" posture as SyncToggles()
        // just above, so an update discovered BEFORE the box was ever
        // shown (e.g. CheckForUpdateAsync's startup call, which runs
        // before Integrated mode's box is necessarily up) isn't lost.
        _controlBox.SetUpdateAvailable(_updateAvailable);
        return _controlBox;
    }

    private IntegratedBoxesWindow EnsureBoxesWindow()
    {
        if (_boxesWindow is not null) return _boxesWindow;

        _boxesWindow = new IntegratedBoxesWindow();
        _boxesWindow.ReportErrorRequested += (_, info) => ReportErrorRequested?.Invoke(this, info);
        return _boxesWindow;
    }

    /// <summary>
    /// RXVERIFY-TROUBLESHOOT (2026-08): forwards MainWindow's
    /// ReportErrorWindow open/close lifetime down to the boxes window's
    /// poll — see IntegratedBoxesWindow.SetDialogOpen's own doc for why
    /// this guards against stacking a second dialog on a second
    /// right-click. A no-op if the boxes window was never even created
    /// (nothing has ever been hovered/right-clicked yet, so there's
    /// nothing to guard) — deliberately does NOT call EnsureBoxesWindow
    /// itself; MainWindow always calls this around a dialog that only
    /// ever got opened BECAUSE the boxes window's own poll already fired
    /// ReportErrorRequested, so it's guaranteed to already exist by then.
    /// </summary>
    public void SetReportDialogOpen(bool open) => _boxesWindow?.SetDialogOpen(open);

    private void UpdateControlBox(IntPtr windowHandle, Rectangle bounds, bool isMaximized)
    {
        var box = EnsureControlBox();
        var scale = DpiScaleFor(windowHandle);

        // ORDER MODE LAYOUT (owner spec, 2026-08-14) — see the
        // OrderModeControlBox*Dip constants' own doc. A plain bool read
        // straight from settings, same as everywhere else this class
        // touches OrderAssistEnabled (see OrderAssistToggleRequested's doc).
        //
        // Round 4 (branch fix/ribbon-topright-title) restored the
        // VERIFY-mode (orderModeActive == false) anchor to the same
        // top-right (bounds.Right/bounds.Top) family Order mode already
        // uses — round 3 had briefly moved it to bounds.Left/bounds.Bottom
        // (see ControlBoxRightInsetDip's own doc for that history), so
        // both branches share one formula shape again, just with their
        // own distinct inset/offset/size constants per mode.
        var orderModeActive = _settings.OrderAssistEnabled;
        var rightInsetDip = orderModeActive ? OrderModeControlBoxRightInsetDip : ControlBoxRightInsetDip;
        var topOffsetDip = orderModeActive ? OrderModeControlBoxTopOffsetDip : ControlBoxTopOffsetDip;
        var widthDip = orderModeActive ? OrderModeControlBoxWidthDip : ControlBoxWidthDip;
        var heightDip = orderModeActive ? OrderModeControlBoxHeightDip : ControlBoxHeightDip;

        var physicalWidth = (int)Math.Round(widthDip * scale);
        var physicalHeight = (int)Math.Round(heightDip * scale);
        var physicalX = bounds.Right - (int)Math.Round(rightInsetDip * scale);
        var physicalY = bounds.Top + (int)Math.Round(topOffsetDip * scale);

        // REVIEW FIX (Will's live test, W-T75 — defensive, item 3):
        // reconciles the box's own visible content (NormalPanel vs.
        // CompactOrderPanel — see ControlBoxWindow.ApplyModeLayout) with
        // the authoritative persisted setting on EVERY reposition tick,
        // not just when a real click drives it (ControlBoxWindow's own
        // OnModeComboBoxChanged/OnVerifyEscapeButtonClick already apply
        // this immediately — see those methods' docs for the actual
        // W-T75 root cause). Idempotent and cheap (a handful of
        // Visibility/SelectedIndex sets, all no-ops if already correct)
        // — this is the self-healing layer: if the box's own content
        // EVER drifts out of sync with orderModeActive again for any
        // reason, the very next tick (this window is repositioned every
        // tick regardless of mode) corrects it within ~250ms, and the
        // Verify escape Button is guaranteed part of whatever gets
        // reconciled back in.
        box.SetOrderAssistState(orderModeActive);

        box.SetMaximizedGuardState(isMaximized);
        // Owner request (2026-08-13): "Remove the counter showing the
        // accurate/errors. that is not needed on the top right box." —
        // BuildStatusSummary (the "N✓ M✗" glyph counter builder) is
        // removed entirely; only the status/timing message is set now.
        box.SetStatusMessage(_viewModel.StatusMessage);

        if (!_controlBoxShown)
        {
            box.Show();
            _controlBoxShown = true;
        }

        box.RepositionPhysical(physicalX, physicalY, physicalWidth, physicalHeight);
    }

    private void UpdateBoxes(PioneerRxWindow window)
    {
        var boxesWindow = EnsureBoxesWindow();
        var bounds = window.WindowBounds;

        if (!_boxesShown)
        {
            // REVIEWER BLOCKER FIX (layer 3, belt-and-suspenders): forced
            // BEFORE Show() — see IntegratedBoxesWindow.ForceHitTestTransparent's
            // doc. HideAndResetHover (below) and PollCursorForHover's own
            // IsVisible check already prevent a hidden window from
            // drifting non-transparent, but this window must never
            // surface non-transparent the moment it becomes visible
            // regardless of which of those ran first.
            boxesWindow.ForceHitTestTransparent();
            boxesWindow.Show();
            _boxesShown = true;
        }

        boxesWindow.RepositionPhysical(bounds.X, bounds.Y, bounds.Width, bounds.Height);

        if (!_boxesTopmostEstablished)
        {
            boxesWindow.EnsureTopmost();
            _boxesTopmostEstablished = true;
        }

        var scale = DpiScaleFor(window.NativeWindowHandle);

        // HOVER/RIGHT-CLICK AFFORDANCE: 2026-08-18 ("right-click must work
        // on EVERY field") — reportingEnabled no longer gates whether a
        // poll-detected right-click turns into a ReportErrorRequested at
        // all (see IntegratedBoxesWindow.PollCursorForHover); it's threaded
        // through ReportErrorRequestInfo.ReportingEnabled instead, so
        // Integrated/ReportErrorWindow.xaml.cs can disable Submit and show
        // a "not set up" note when OverlaySettings.RxVerifyReportKey is
        // unset, rather than the right-click doing nothing.
        var reportingEnabled = !string.IsNullOrWhiteSpace(_settings.RxVerifyReportKey);

        var boxes = _viewModel.Categories
            .SelectMany(c => c.Rows)
            .Where(r => r.ScreenRect.HasValue)
            // ITEM 5: DAW gets no box at all unless it's wrong or actually
            // "in play" for this Rx — see DawBoxRule's doc. Every other
            // field is unaffected.
            .Where(r => r.FieldKey != "daw" || DawBoxRule.ShouldDrawBox(r.Status, r.EnteredValue, r.SourceValue))
            // Field report (owner, 2026-08-25): a field nothing was
            // actually read for (not_provided/unparseable_*) must never
            // draw the same red "check it" box a real mismatch gets — see
            // BoxColorMapper.ShouldDrawBox's doc. Applies to every field.
            .Where(r => BoxColorMapper.ShouldDrawBox(r.ReasonCode))
            .Select(r => (
                r.ScreenRect!.Value,
                BoxColorMapper.IsGreenBox(r.Status),
                new VerdictFieldInfo(
                    r.FieldKey, r.DisplayName, r.Status, r.SourceValue, r.EnteredValue, r.Explanation, r.ReasonCode,
                    // Diagnostic-only (2026-08-17 fix round, item 2) —
                    // only meaningful for the refills row itself; every
                    // other field's VerdictFieldInfo gets the defaults
                    // (null/null) from VerdictFieldInfo's own doc.
                    RefillsTotalFillsLabelSeen: r.FieldKey == "refills" ? _viewModel.RefillsTotalFillsLabelSeen : null,
                    RefillsTotalFillsLabelPrefix: r.FieldKey == "refills" ? _viewModel.RefillsTotalFillsLabelPrefix : null,
                    RefillsOcrRegionWords: r.FieldKey == "refills" ? _viewModel.RefillsOcrRegionWords : null)))
            .ToList();

        boxesWindow.SetBoxes(boxes, bounds.Location, scale, scale, reportingEnabled, _settings.RedBoxOutline);

        // Speed measurement (numbers only): the first time boxes are drawn
        // after a detected new Rx/screen — see CheckSpeedTracker.
        try
        {
            var nowMs = CheckSpeedTracker.NowMs();
            _lastBoxesVerifiedMs = nowMs;
            _viewModel.CheckSpeed.CancelScreenChange(); // boxes are valid again: drop any stale hide mark
            if (boxes.Count > 0
                && _viewModel.CheckSpeed.TryCompleteBoxesDrawn(_viewModel.CurrentVerdictsRxIdentity, nowMs, out var source, out var elapsedMs))
            {
                OcrLogger.LogTiming(CheckSpeedTracker.FormatBoxesDrawn(source, elapsedMs));
            }
        }
        catch { /* measurement must never affect drawing */ }
    }

    private static double DpiScaleFor(IntPtr windowHandle)
    {
        var dpi = GetDpiForWindow(windowHandle);
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    private void HideControlBoxIfShown()
    {
        if (!_controlBoxShown) return;
        // REVIEW FIX (reviewer verdict on c3bda63, finding 2 — "Popup
        // lifecycle vs. ControlBoxWindow.Hide()"): ApplyModeLayout's own
        // SettingsPopup.IsOpen = false (Order-mode case) only covers ONE
        // of several teardown paths that end up calling _controlBox?.Hide()
        // below (Integrated mode switched off, PioneerRx detached, etc. —
        // see this method's callers). A Popup is a separate top-level
        // HWND that does NOT close just because its logical owner calls
        // Hide() on itself, so without this, the settings flyout could be
        // left floating over PioneerRx with the control box gone from
        // under it. Same fix, same place it's needed: right alongside the
        // Hide() call.
        _controlBox?.CloseSettingsPopup();
        _controlBox?.Hide();
        _controlBoxShown = false;
    }

    private void HideBoxesIfShown()
    {
        if (!_boxesShown) return;

        // REVIEWER BLOCKER FIX: HideAndResetHover (not a bare Hide()) —
        // see that method's doc and HoverPollDecision's class doc for the
        // stale-hotspot / stuck-non-transparent failure mode this closes.
        _boxesWindow?.HideAndResetHover();
        _boxesShown = false;

        // Speed measurement (numbers only): screen change -> boxes hidden.
        // A hook-driven hide marked its own start (HideBoxesNow); any other
        // hide (the poll tick) starts at the last moment the boxes were
        // verified still valid, which bounds the real latency from above.
        // Never throws into the hide path.
        try
        {
            var nowMs = CheckSpeedTracker.NowMs();
            var tracker = _viewModel.CheckSpeed;
            if (_lastBoxesVerifiedMs is { } verifiedMs) tracker.MarkScreenChange(DetectionSource.Poll, verifiedMs);
            if (tracker.TryCompleteHidden(nowMs, out var source, out var elapsedMs))
            {
                OcrLogger.LogTiming(CheckSpeedTracker.FormatBoxesHidden(source, elapsedMs));
            }
        }
        catch { /* measurement must never affect hiding */ }

        _lastBoxesVerifiedMs = null;
    }

    /// <summary>
    /// When UpdateBoxes last drew/verified the boxes against the current
    /// screen (CheckSpeedTracker.NowMs timeline), or null while no boxes are
    /// showing. See HideBoxesIfShown.
    /// </summary>
    private long? _lastBoxesVerifiedMs;

    /// <summary>
    /// Called from MainWindow's Closed handler — releases both integrated
    /// windows if they were ever created. Item 8 ("shutdown runs cleanly
    /// ... window closes shouldn't throw on exit"): each Close() is
    /// wrapped independently so a problem closing one window (e.g.
    /// ControlBoxWindow's own hotkey-unregister cleanup — see its
    /// OnClosed, which already guards itself, but this is a second layer)
    /// can never stop the other from closing or block MainWindow's own
    /// Closed handler (which calls this) from finishing its own shutdown
    /// sequence, including the final Application.Current.Shutdown().
    /// </summary>
    public void Shutdown()
    {
        try { _boxesWindow?.Close(); } catch { /* best-effort only */ }
        try { _controlBox?.Close(); } catch { /* best-effort only */ }
    }
}
