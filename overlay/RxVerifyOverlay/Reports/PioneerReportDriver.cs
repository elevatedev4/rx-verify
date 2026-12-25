using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using RxVerifyOverlay.Models;
using RxVerifyOverlay.Ocr;
using RxVerifyOverlay.Uia;

namespace RxVerifyOverlay.Reports;

/// <summary>
/// Real IPioneerReportDriver implementation — drives PioneerRx's ribbon
/// (Analysis &gt; Financial Reports, Third Party &gt; Payments) with FlaUI/
/// UIA3 the same way Uia/PioneerRxWindow.cs and Uia/UiaTreeWalker.cs
/// already read it, plus FlaUI.Core.Input.Keyboard for the keystroke
/// fallbacks Will's own Macro Express macros use (see Reports/recipes/
/// README-macro-strings.txt).
///
/// UNVERIFIED AGAINST THE LIVE APP (flagged per this branch's own risk
/// posture — see RxVerifyOverlay.csproj's TFM comment for the established
/// pattern of calling out exactly this kind of gap): this repo has no
/// confirmed UIA dump of PioneerRx's Financial Reports / Payments
/// screens (unlike Uia/FieldMap.cs's Pre-Check fields, which cite two
/// real dumps) and there is no Windows machine or dotnet SDK available
/// to build/run this file while writing it. Every AutomationId this
/// class WOULD prefer is therefore unknown, so every lookup below goes
/// by control TYPE + visible NAME/text (row text, button text, tab text
/// — all taken verbatim from the GOAL brief's recorded walkthrough and
/// the macro strings) with a keyboard fallback modeled on the macros.
/// EXPECT TO RE-TUNE the exact Name strings/ribbon access keys once this
/// runs against Will's real PioneerRx — nothing here has been UI-tested,
/// only reasoned from the two sources available (his recording + his
/// macros).
///
/// SAFETY (GOAL brief step 5): every wait below is bounded
/// (WaitUntilAsync's timeout); EnsurePioneerForeground is called
/// immediately before every keystroke/click; RunFinancialReport/
/// RunPaymentsExport never throw for an ordinary automation problem —
/// they catch broadly and return ReportRunResult.Failed so
/// ReportsCoordinator moves on to the next report (see that class's own
/// policy doc) — only an already-cancelled CancellationToken surfaces as
/// OperationCanceledException, matching IPioneerReportDriver's contract.
/// </summary>
public sealed class PioneerReportDriver : IPioneerReportDriver
{
    private const string PioneerProcessName = "PioneerPharmacy";
    private static readonly TimeSpan DefaultReportTimeout = TimeSpan.FromSeconds(60);
    /// <summary>Round 8: how long SaveAsAndVerify polls for the Save As dialog after the export click.</summary>
    private static readonly TimeSpan SaveAsDialogTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Round 8 (was 15s): how long SaveAsAndVerify waits, after Save is pressed, for the dialog to close AND the file to exist with size &gt; 0.</summary>
    private static readonly TimeSpan SaveVerifyTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Round 8: how long an export-button Invoke is awaited before carrying on - UIA Invoke on a button that opens a MODAL dialog does not return until the dialog closes.</summary>
    private static readonly TimeSpan ExportInvokeWait = TimeSpan.FromSeconds(3);

    /// <summary>Round 8: how long CancelSaveAsDialog waits for a cancelled Save As dialog to actually go away before the caller moves on (e.g. to closing the preview).</summary>
    private static readonly TimeSpan SaveAsCancelConfirmTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Round 8: how long ClosePreviewAndConfirm waits for the preview window to actually disappear after WM_CLOSE.</summary>
    private static readonly TimeSpan PreviewCloseConfirmTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Pause after a Save As dialog is accepted, before anything is written to it (it is re-validated afterwards).</summary>
    private static readonly TimeSpan DialogSettleDelay = TimeSpan.FromMilliseconds(400);


    /// <summary>
    /// Round 7 (W-T92, Will 2026-09-30: "it needs to wait until it is run
    /// ... not try to save the report until that has happened, otherwise
    /// the report will save empty"). How long
    /// WaitForReportCompletionStatus polls Pioneer's own bottom-left
    /// report-generation status text (every PollInterval, ~250ms) for "the
    /// report has completed" before aborting the save step — see
    /// ReportCompletionStatus's own doc for the full decision. Deliberately
    /// its own fixed timeout, independent of ReportTimeoutPlan.CalculateTimeout
    /// (that one gates the PREVIEW WINDOW/toolbar appearing at all, via
    /// IsPreviewReady, and is sized per-report off each report's own
    /// MacroRunTime); this one gates the save step specifically, after the
    /// preview window is already up, and applies identically to every
    /// report that reaches it.
    /// </summary>
    private static readonly TimeSpan ReportCompletionStatusTimeout = TimeSpan.FromSeconds(180);

    /// <summary>
    /// Round 2 fix (Will's first real run - foreground re-check used a
    /// single fixed 150ms sleep before giving up): how long
    /// EnsurePioneerForeground will keep polling after BringToForeground
    /// before concluding focus truly didn't move - Pioneer is slow, a
    /// single short sleep isn't a fair test.
    /// </summary>
    private static readonly TimeSpan ForegroundSettleTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Round 2 (GOAL brief step 2ii): settle time after each ribbon keyboard keystroke/combo, up from the old 200/300/500ms fixed sleeps - Pioneer is slow to react to key-tip input.</summary>
    private static readonly TimeSpan KeyboardStepWait = TimeSpan.FromMilliseconds(1500);

    /// <summary>Round 2 (GOAL brief step 2iii): how long OpenRibbonScreen polls (every PollInterval) for the target screen to actually appear after each navigation strategy, before trying the next one.</summary>
    private static readonly TimeSpan RibbonConfirmationTimeout = TimeSpan.FromSeconds(6);

    /// <summary>Round 2 (GOAL brief step 1): cap on how many element lines a diagnostic dump ever writes to the log, so a huge Pioneer tree can't flood the run log.</summary>
    private const int MaxDiagnosticDumpLines = 150;

    /// <summary>Round 2 (GOAL brief step 1): "descendants to depth 3" - how many levels below the main window the diagnostic dump walks.</summary>
    private const int MaxDiagnosticDumpDepth = 3;

    /// <summary>Round 3 (GOAL brief fix 1): FindMainWindow keeps re-enumerating the desktop for up to this long before giving up, rather than a single snapshot attempt - Pioneer's real shell window may not have appeared yet the instant this is called.</summary>
    private static readonly TimeSpan MainWindowFindTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Round 3 (GOAL brief fix 2): "success = a new top-level window owned by the Pioneer pid ... within 5 s" - the outer confirmation every row-selection strategy is checked against. Round 6: no longer requires a title match at all - see WaitForNewPioneerWindow's own doc.</summary>
    private static readonly TimeSpan ReportParametersConfirmationTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Round 4 (W-T92 follow-up, GOAL brief step 1): "wait (&lt;=10 s) for a NEW Pioneer-owned top-level window" - the explicit locate step RunFinancialReport runs right after row selection, before any date keystroke goes out. Deliberately longer than ReportParametersConfirmationTimeout (that one is polled three times, once per row-selection strategy - this one only needs to run once, after row selection has already succeeded). Round 6: used only as WaitForReportParametersWindow's fallback-search timeout now that the normal path resolves a cached handle instead of re-polling.</summary>
    private static readonly TimeSpan ReportParametersWindowLocateTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Round 4 (W-T92 follow-up, GOAL brief step 2): "Small (~100 ms) settles between keys" - the per-action pause ReplayReportParameterKeyPlan uses after every Tab/TypeText/ArrowDown/F12 step (TypeText's own per-character settle is NativeInput.CharSettleDelay, applied inside NativeInput.TypeUnicodeText).</summary>
    private static readonly TimeSpan KeyEntrySettleDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>Round 6 (W-T92 follow-up, GOAL brief step 4: "wait the macro's settle delay ... use the existing MacroRunTime/settle constant in ReportCatalog if there is one, else 1000ms"). No such constant exists on ReportCatalogEntry — MacroRunTime there feeds ReportTimeoutPlan's PREVIEW-wait timeout, not a popup settle delay — so this is the dedicated one: the pause ForegroundAndSettleReportParametersWindow takes after bringing the "Report Parameters" popup to the foreground and before the first keystroke, matching how Will's own macro waits before typing.</summary>
    private static readonly TimeSpan ReportParametersSettleDelay = TimeSpan.FromMilliseconds(1000);

    /// <summary>Round 3 (GOAL brief fix 2b): grid keyboard strategy's own inner wait after Enter, before falling back to a direct double-click.</summary>
    private static readonly TimeSpan GridKeyboardEnterConfirmationTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Round 3 (GOAL brief fix 2a): "cap node count ~5,000" for the unlimited-depth RawViewWalker search inside FinancialReportsWorkArea.</summary>
    private const int MaxRowSearchNodes = 5000;

    /// <summary>Round 3 (GOAL brief fix 2, diagnostic dump extension): "walk the RAW view under FinancialReportsWorkArea to depth 8".</summary>
    private const int MaxRowDiagnosticDumpDepth = 8;

    /// <summary>Same spirit as MaxDiagnosticDumpLines*2 elsewhere in this file - caps the raw-view walk itself well above what will actually be printed, so a huge grid can't make this best-effort walk slow.</summary>
    private const int MaxRowDiagnosticDumpNodes = 3000;

    /// <summary>
    /// Reviewer round 7 non-blocking fix: WaitForReportCompletionStatus's
    /// FindReportCompletionStatusElement polls every ~250ms for up to 180s
    /// - an unbounded FindAllDescendants over a whole window on every tick
    /// (especially the _mainWindow fallback, the full ribbon window) would
    /// be needlessly expensive over that many ticks. Same idea as
    /// MaxDiagnosticDumpDepth/MaxRowDiagnosticDumpDepth elsewhere in this
    /// file, sized like the deeper row-dump cap since a status/progress
    /// label can plausibly sit several panes deep in either window.
    /// </summary>
    private const int ReportStatusSearchMaxDepth = 8;

    /// <summary>
    /// Reviewer round 7 re-review non-blocking fix: a total-node cap for
    /// CollectStatusPhraseCandidates' walk, in addition to
    /// ReportStatusSearchMaxDepth's depth cap — same "cap the walk, not
    /// just its depth" idea as MaxRowDiagnosticDumpNodes, but a much
    /// smaller number: that cap belongs to a one-time diagnostic dump,
    /// while this walk runs every ~250ms for up to 180s, so a wide (not
    /// just deep) window tree still can't make every poll tick expensive.
    /// </summary>
    private const int ReportStatusSearchMaxNodes = 400;

    /// <summary>
    /// Round 3 (GOAL brief fix 2b): "click once inside the grid (work-area
    /// pane rect, ~40% across, first data row)". Owner's screenshot: the
    /// grid starts roughly 130px below the WINDOW top at 100% scaling
    /// with ~12px rows - approximated here relative to the work-area
    /// pane's own top (not the window's) since the pane's bounding
    /// rectangle already excludes whatever header/toolbar sits above it;
    /// a small fixed offset into the first visible row is the standard
    /// "click somewhere safely inside row 1" heuristic FlaUI grids don't
    /// otherwise expose a row-0 element for without already having found
    /// it (the very thing this click is trying to bootstrap).
    /// </summary>
    private const int FirstDataRowOffsetFromWorkAreaTop = 20;

    private const string FinancialReportsWorkAreaAutomationId = "FinancialReportsWorkArea";

    private static readonly HashSet<ControlType> RowSearchControlTypes = new()
    {
        ControlType.DataItem, ControlType.ListItem, ControlType.Custom, ControlType.Edit, ControlType.Text
    };

    private const uint WM_CLOSE = 0x0010;
    private const int SW_RESTORE = 9;

    private UIA3Automation? _automation;
    private AutomationElement? _mainWindow;
    private int _pioneerProcessId;

    /// <summary>
    /// Round 3 (GOAL brief fix 2c): the same IOcrEngine/WindowsMediaOcrEngine
    /// already used by the Verify-mode OCR path (Ocr/WindowsMediaOcrEngine.cs)
    /// - no new OCR dependency. Injectable (see the internal constructor
    /// below) purely so a future test could supply a fake IOcrEngine;
    /// PioneerReportDriver itself still can't be unit tested end-to-end
    /// off Windows (FlaUI/UIA throughout), so today's tests exercise the
    /// pure matching logic this engine's output feeds (ReportGridOcrMatcher)
    /// instead - see Reports/ReportGridOcr.cs.
    /// </summary>
    private readonly IOcrEngine _ocrEngine;

    public PioneerReportDriver() : this(new WindowsMediaOcrEngine())
    {
    }

    internal PioneerReportDriver(IOcrEngine ocrEngine)
    {
        _ocrEngine = ocrEngine;
    }

    /// <summary>
    /// The report-preview window's own AutomationElement/native handle,
    /// captured the moment IsPreviewReady finds it (see FindPreviewWindow)
    /// — review fix (safety blocker 2): ClosePreview must target THIS
    /// specific window, never "whatever is currently foreground", so a
    /// focus change after Save As closes can never make it close
    /// Pioneer's main window instead. Cleared back to null/Zero at the
    /// end of ClosePreview.
    /// </summary>
    private AutomationElement? _previewWindowElement;
    private IntPtr _previewWindowHandle = IntPtr.Zero;

    /// <summary>
    /// Set when a Save As step could not be completed safely and a Pioneer
    /// window may still be open on top (dialog not recognised, or it changed
    /// under us). Every later report in the batch is skipped, with nothing
    /// sent to Pioneer, until the next FindMainWindow (the next Run click).
    /// </summary>
    private bool _unsafeToContinue;

    /// <summary>The "Search Drawers" window found by RunPosSummary (never a Save As candidate); cleared when the main window is brought back for a Sales report.</summary>
    private IntPtr _searchDrawersHandle = IntPtr.Zero;

    /// <summary>
    /// Round 6 (W-T92 follow-up): the "Report Parameters" popup's native
    /// handle, set by TrySelectAndOpenReportRow the moment its own
    /// title-agnostic native-window-inventory diff (WaitForNewPioneerWindow)
    /// sees a new Pioneer-owned top-level window appear — WaitForReportParametersWindow
    /// then resolves THIS exact handle to an AutomationElement instead of
    /// re-searching, so it can never land on a different window than the
    /// one row selection actually confirmed opened. Reset to Zero at the
    /// top of every RunFinancialReport/TestDateEntry call so a stale
    /// handle from a previous report in the same batch is never reused.
    /// </summary>
    private IntPtr _reportParametersWindowHandle = IntPtr.Zero;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    // Round 6 (W-T92 follow-up, GOAL brief step 1): raw Win32 top-level
    // window enumeration for EnumerateVisibleTopLevelWindowsForProcess -
    // deliberately independent of FlaUI/UIA3Automation.GetDesktop() (the
    // basis of EnumeratePioneerOwnedTopLevelWindows below), which is what
    // missed the "Report Parameters" popup in Will's build da39140 run:
    // that popup either never exposed a UIA Name at all, or FlaUI's own
    // desktop-children snapshot simply hadn't picked it up yet by the
    // time the old title match polled it. GetWindowTextLength (not
    // GetWindowText) is used everywhere a title's LENGTH is logged, so
    // this enumeration can never capture or leak the title text itself.
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    // Round 8 (Save As): window text for the pure SaveAsDialogMatcher (titles
    // of non-Pioneer windows are never logged, only their length), liveness
    // check for the dialog/preview handle, and time-bounded cross-process
    // WM_SETTEXT/WM_GETTEXT for the File name box (SMTO_ABORTIFHUNG so a hung
    // dialog cannot hang this thread).
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeoutSetText(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeoutGetText(IntPtr hWnd, uint msg, IntPtr wParam, StringBuilder lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    private delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

    // 2026-12-02 (Save As not recognised): Pioneer's own window list, read per
    // UI thread, as a second source next to the desktop list (EnumWindows); and
    // a time-bounded WM_NULL to tell "Pioneer is still busy with the export
    // click" from "Pioneer is answering and simply shows no dialog".
    [DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint dwThreadId, EnumWindowsProc lpfn, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeoutProbe(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll")]
    private static extern int GetDlgCtrlID(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    private const uint BM_CLICK = 0x00F5;

    private const uint WM_NEXTDLGCTL = 0x0028;

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint GetWindowThreadProcessIdRaw(IntPtr hWnd, IntPtr processId);

    private static uint GetWindowThreadProcessIdRaw(IntPtr hWnd) => GetWindowThreadProcessIdRaw(hWnd, IntPtr.Zero);

    private const uint GW_OWNER = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>Round 5 (W-T92 follow-up, belt-and-braces item): reads a key's toggle state (bit 0 of the return value) - used only to LOG whether NumLock is off before the first Report Parameters keystroke goes out, per the owner's numpad/scan-code theory. Never used to toggle NumLock - see ReplayReportParameterKeyPlan's doc for why.</summary>
    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    private const int VK_NUMLOCK = 0x90;

    // Round 4 reviewer fix (blocking finding 1): the raw SendInput/
    // KEYEVENTF_UNICODE P/Invoke for Unicode date-text entry now lives in
    // Reports/NativeInput.cs (NativeInput.TypeUnicodeText) instead of here —
    // extracted so its INPUT/KEYBDINPUT/MOUSEINPUT/HARDWAREINPUT struct
    // layout (the union originally declared only KEYBDINPUT, so
    // Marshal.SizeOf<INPUT>() was 32 bytes instead of the real Win32
    // struct's 40 on x64/28 on x86 — SendInput silently sent nothing
    // against that wrong cbSize) can be unit-tested without any FlaUI/WPF
    // dependency. See that file's own doc for the full story.

    /// <summary>Plain Win32 POINT (screen coordinates) for WindowFromPoint - review fix (blocker 2), see TryActivateRibbonElement/IsPointOwnedByPioneer.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private UIA3Automation GetOrCreateAutomation() => _automation ??= new UIA3Automation();

    /// <summary>
    /// Round 3 rewrite (owner's first real run: this resolved to pid
    /// 24828, handle=0x0, name='&lt;untitled&gt;' - a Pioneer helper process
    /// with no visible UI at all - while the real shell was pid 20664;
    /// the old loop returned the FIRST desktop-enumeration match with no
    /// ranking whatsoever). Enumerates ALL top-level desktop windows every
    /// attempt, ranks them via the pure MainWindowSelector (prefers the
    /// largest visible WindowsForms10.* window with a non-zero handle and
    /// non-empty title), and retries for up to MainWindowFindTimeout
    /// before giving up. Logs every candidate on the first attempt and
    /// (if it never succeeds) the last attempt, plus a one-line "still
    /// looking" note on attempts in between - full candidate dumps on
    /// every ~250ms poll tick would flood the run log for no benefit.
    ///
    /// Review fix (PR #11, non-blocking): <paramref name="ct"/> is
    /// checked at the top of every attempt (poll granularity, same
    /// PollInterval idiom as WaitUntilAsync elsewhere) so Stop interrupts
    /// the retry loop instead of always running the full ~5s - stays
    /// false/does-not-throw per this method's own contract, it just
    /// returns sooner with a "stopped" log line rather than surfacing
    /// OperationCanceledException.
    /// </summary>
    public bool FindMainWindow(Action<string> log, CancellationToken ct)
    {
        _unsafeToContinue = false;
        var deadline = DateTime.UtcNow + MainWindowFindTimeout;
        var attempt = 0;
        IReadOnlyList<MainWindowCandidate> lastCandidates = Array.Empty<MainWindowCandidate>();

        while (true)
        {
            if (ct.IsCancellationRequested)
            {
                log("FindMainWindow: stopped.");
                _mainWindow = null;
                return false;
            }

            attempt++;
            var (element, chosen, candidates) = TryFindMainWindowOnce();
            lastCandidates = candidates;

            if (attempt == 1)
            {
                log($"FindMainWindow attempt {attempt}: {candidates.Count} candidate window(s) on the desktop.");
                foreach (var candidate in candidates)
                {
                    log(MainWindowCandidateLog.Format(candidate));
                }
            }

            if (element is not null && chosen is { } chosenCandidate)
            {
                log($"FindMainWindow: selected pid={chosenCandidate.ProcessId} handle=0x{chosenCandidate.Handle.ToInt64():X} class='{chosenCandidate.ClassName}'.");
                _mainWindow = element;
                _pioneerProcessId = chosenCandidate.ProcessId;
                BringToForeground(element);
                return true;
            }

            if (DateTime.UtcNow >= deadline) break;

            log($"FindMainWindow attempt {attempt}: no eligible candidate yet - retrying...");
            Thread.Sleep(PollInterval);
        }

        log($"FindMainWindow: no eligible PioneerRx main window found within {MainWindowFindTimeout.TotalSeconds:0}s. Last seen:");
        foreach (var candidate in lastCandidates)
        {
            log(MainWindowCandidateLog.Format(candidate));
        }

        _mainWindow = null;
        return false;
    }

    /// <summary>One enumeration + ranking pass — the impure half (real AutomationElements/Process lookups) feeding MainWindowSelector's pure ranking decision. Returns the chosen AutomationElement (looked back up by handle, since MainWindowCandidate itself carries no FlaUI reference) alongside the full candidate list, for logging.</summary>
    private (AutomationElement? Element, MainWindowCandidate? Chosen, List<MainWindowCandidate> All) TryFindMainWindowOnce()
    {
        var candidates = new List<MainWindowCandidate>();
        var elementsByHandle = new Dictionary<IntPtr, AutomationElement>();

        try
        {
            var automation = GetOrCreateAutomation();
            var desktop = automation.GetDesktop();

            foreach (var window in desktop.FindAllChildren())
            {
                string? name;
                try { name = window.Name; } catch { name = null; }

                var processId = SafeProcessId(window);
                var handle = SafeNativeHandle(window);
                var className = SafeClassName(window);
                var (width, height) = SafeSize(window);
                var isPioneerProcess = processId != 0 && IsPioneerProcess(processId);
                var isPrecheckFamily = IsPrecheckFamilyTitle(name);

                candidates.Add(new MainWindowCandidate(name ?? string.Empty, processId, handle, className, width, height, isPioneerProcess, isPrecheckFamily));

                if (handle != IntPtr.Zero && !elementsByHandle.ContainsKey(handle))
                {
                    elementsByHandle[handle] = window;
                }
            }
        }
        catch
        {
            // Best-effort - an empty/partial candidate list this attempt
            // just means FindMainWindow's own retry loop tries again.
        }

        var chosen = MainWindowSelector.Choose(candidates);
        if (chosen is null) return (null, null, candidates);

        return elementsByHandle.TryGetValue(chosen.Value.Handle, out var element)
            ? (element, chosen, candidates)
            : (null, null, candidates);
    }

    /// <summary>Never the Pre-Check/Edit/New-Rx window family this app's own Verify/Order modes attach to (Uia/PioneerRxWindow.cs) — the ribbon this driver needs lives on Pioneer's separate main shell window.</summary>
    private static bool IsPrecheckFamilyTitle(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;

        foreach (var prefix in FieldMap.TargetWindowTitlePrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static (int Width, int Height) SafeSize(AutomationElement element)
    {
        try
        {
            var rect = element.BoundingRectangle;
            return ((int)rect.Width, (int)rect.Height);
        }
        catch
        {
            return (0, 0);
        }
    }

    public async Task<ReportRunResult> RunFinancialReport(ReportRunItem item, Action<string> log, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            ct.ThrowIfCancellationRequested();

            if (_unsafeToContinue)
            {
                log(SaveAsCandidateLog.Prefix + "SKIPPED - a Pioneer window from the previous report's Save As step may still be open; nothing was sent. Close it by hand and run again.");
                return ReportRunResult.Failed("Skipped - an earlier Save As window may still be open", stopwatch.Elapsed);
            }

            if (!ReturnToMainWindowAfterPos(log))
            {
                return ReportRunResult.Failed("Pioneer main window could not be brought to the front after the POS reports", stopwatch.Elapsed);
            }

            // Round 6 (W-T92 follow-up): never carry a stale popup handle
            // into a new report - TrySelectAndOpenReportRow sets this the
            // moment it confirms a new Pioneer window opened, and
            // WaitForReportParametersWindow trusts it as-is.
            _reportParametersWindowHandle = IntPtr.Zero;

            if (!EnsurePioneerForegroundWithRecovery(log)) return ReportRunResult.Failed("Pioneer lost focus", stopwatch.Elapsed);
            if (_mainWindow is null) return ReportRunResult.Failed("PioneerRx main window not found", stopwatch.Elapsed);

            log("Opening Analysis > Financial Reports...");
            if (!await OpenRibbonScreen("Analysis", "Financial Reports", log, ct).ConfigureAwait(false))
                return ReportRunResult.Failed("Could not open Analysis > Financial Reports", stopwatch.Elapsed);

            log($"Selecting report row '{item.Entry.PioneerRowText}'...");
            var rowOpened = TrySelectAndOpenReportRow(item.Entry, log, ct);
            if (!rowOpened)
            {
                log(ReportChooserSelection.BuildNotFoundMessage(item.Entry.PioneerRowText, _lastChooserScan));
                WriteRowSelectionDiagnosticDump(item.Entry.PioneerRowText, log);
                return ReportRunResult.Failed($"Report row '{item.Entry.PioneerRowText}' not found", stopwatch.Elapsed);
            }

            log("Locating the 'Report Parameters' window...");
            var reportParametersWindow = WaitForReportParametersWindow(log, ct);
            if (reportParametersWindow is null)
            {
                log("'Report Parameters' window did not appear within the timeout.");
                WriteUiaDiagnosticDump("Report Parameters window", log);
                return ReportRunResult.Failed("'Report Parameters' window did not appear", stopwatch.Elapsed);
            }

            log($"'Report Parameters' window found. class='{SafeClassName(reportParametersWindow)}' title_len={SafeName(reportParametersWindow).Length}");

            if (!ForegroundAndSettleReportParametersWindow(reportParametersWindow, log))
                return ReportRunResult.Failed("'Report Parameters' window lost focus", stopwatch.Elapsed);

            // Round 4 (GOAL brief step 4's fallback path): snapshot every
            // Pioneer-owned top-level window BEFORE any date keystroke goes
            // out, so a later "did a new window appear" check has a clean
            // baseline that doesn't already include this Report Parameters
            // window itself.
            var knownHandlesBeforeParameterEntry = new HashSet<IntPtr>(
                EnumeratePioneerOwnedTopLevelWindows().Select(w => w.Candidate.Handle));

            log("Entering report date parameters...");
            if (!SetReportParameters(item, reportParametersWindow, log)) return ReportRunResult.Failed("Could not enter report date parameters", stopwatch.Elapsed);

            log("Waiting for the report to generate...");
            var previewTimeout = ReportTimeoutPlan.CalculateTimeout(item.Entry.MacroRunTime);
            var waitStopwatch = Stopwatch.StartNew();
            var previewReady = await WaitUntilAsync(() => IsPreviewReady(), previewTimeout, ct).ConfigureAwait(false);

            if (previewReady)
            {
                log($"Report preview detected (path=primary, elapsed={waitStopwatch.Elapsed.TotalSeconds:0.0}s).");
            }
            else
            {
                log($"Report preview not detected within {previewTimeout.TotalSeconds:0}s - checking for a fallback preview window...");
                var (fallbackOutcome, fallbackPreview) = TryFindFallbackPreviewWindow(reportParametersWindow, knownHandlesBeforeParameterEntry, log);

                // BLOCKING review fix: an unexpected (non-preview) window is
                // its own distinct failure - never fall through to "Timed
                // out waiting for the report preview" (misleading) and
                // never treat it as the preview (InvokeExportButton would
                // run against a dialog, and the real preview - if it shows
                // up later - would be left open to confuse the next report).
                if (fallbackOutcome == FallbackPreviewOutcome.UnexpectedWindow)
                {
                    return ReportRunResult.Failed("Unexpected window after F12", stopwatch.Elapsed);
                }

                if (fallbackOutcome == FallbackPreviewOutcome.Preview && fallbackPreview is not null)
                {
                    _previewWindowElement = fallbackPreview;
                    _previewWindowHandle = SafeNativeHandle(fallbackPreview);
                    previewReady = _previewWindowHandle != IntPtr.Zero;
                    if (previewReady)
                    {
                        log($"Report preview detected (path=fallback, elapsed={waitStopwatch.Elapsed.TotalSeconds:0.0}s).");
                    }
                }
            }

            if (!previewReady) return ReportRunResult.Failed("Timed out waiting for the report preview", stopwatch.Elapsed);

            // Round 7 (W-T92, Will 2026-09-30): the preview window/toolbar
            // appearing (IsPreviewReady above) is not the same thing as
            // the report actually finishing - never export/save until
            // Pioneer's own bottom-left status text confirms "the report
            // has completed". Shared here in RunFinancialReport so it
            // applies to every enabled DateRange/AsOfDate report that
            // reaches this F12 -> save path (see ReportCatalog.All),
            // not just Customer A/R.
            var reportCompleted = await WaitForReportCompletionStatus(log, ct).ConfigureAwait(false);
            if (!reportCompleted)
            {
                // Reviewer round 7 non-blocking fix: best-effort close the
                // stuck preview here too (same as the success path below) -
                // never guaranteed (TryCloseWindowSafely is best-effort and
                // ClosePreview clears _previewWindowElement/_previewWindowHandle
                // either way), but it makes it less likely a window left
                // open after THIS timeout is still around to confuse the
                // NEXT report in the same batch - belt-and-braces on top of
                // FindReportCompletionStatusElement's own per-report scoping fix.
                log("Closing the stuck report preview before moving on...");
                ClosePreview(log);
                return ReportRunResult.Failed("Timed out waiting for the report to finish generating - never saved", stopwatch.Elapsed);
            }

            if (!EnsurePioneerForegroundWithRecovery(log)) return ReportRunResult.Failed("Pioneer lost focus", stopwatch.Elapsed);

            log("Exporting to PDF...");
            if (_previewWindowElement is null) return ReportRunResult.Failed("Report preview window was not found", stopwatch.Elapsed);
            if (!InvokeExportButton(_previewWindowElement, "Export to PDF", "PDF", log)) return ReportRunResult.Failed("Could not find the PDF export button", stopwatch.Elapsed);

            var saveOutcome = await SaveAsAndVerify(item.OutputFilePath, log, ct).ConfigureAwait(false);
            if (saveOutcome == SaveAsOutcome.NotRecognised)
            {
                // Nothing was typed or clicked and no window is closed: an unknown Pioneer window is open on top.
                return ReportRunResult.Failed("Save As window not recognised - stopped without typing (see the save-as inventory in the log)", stopwatch.Elapsed);
            }

            if (saveOutcome != SaveAsOutcome.Saved)
            {
                // Round 8: a failed save must not leave the preview open to
                // confuse the next report in the batch.
                log(SaveAsCandidateLog.Prefix + "closing the report preview after the failed save...");
                ClosePreviewAndConfirm(log);
                return ReportRunResult.Failed("Save As did not produce the expected file", stopwatch.Elapsed);
            }

            log("Closing report preview...");
            if (!ClosePreviewAndConfirm(log))
            {
                log(SaveAsCandidateLog.Prefix + "WARNING - the report was saved but its preview window could not be confirmed closed.");
            }

            return ReportRunResult.Saved(item.OutputFilePath, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log($"Automation error: {ReportsLogUpload.Msg(ex)}");
            return ReportRunResult.Failed(ReportsLogUpload.Msg(ex), stopwatch.Elapsed);
        }
    }

    public async Task<ReportRunResult> RunPaymentsExport(ReportRunItem item, Action<string> log, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            ct.ThrowIfCancellationRequested();

            if (_unsafeToContinue)
            {
                log(SaveAsCandidateLog.Prefix + "SKIPPED - a Pioneer window from the previous report's Save As step may still be open; nothing was sent. Close it by hand and run again.");
                return ReportRunResult.Failed("Skipped - an earlier Save As window may still be open", stopwatch.Elapsed);
            }

            if (!EnsurePioneerForegroundWithRecovery(log)) return ReportRunResult.Failed("Pioneer lost focus", stopwatch.Elapsed);
            if (_mainWindow is null) return ReportRunResult.Failed("PioneerRx main window not found", stopwatch.Elapsed);

            log("Opening Third Party > Payments...");
            if (!await OpenRibbonScreen("Third Party", "Payments", log, ct).ConfigureAwait(false))
                return ReportRunResult.Failed("Could not open Third Party > Payments", stopwatch.Elapsed);

            log("Selecting the Search tab...");
            var searchTab = FindDescendantByName(_mainWindow!, "Search", ControlType.TabItem);
            if (searchTab is not null) SelectOrInvoke(searchTab);

            if (!EnsurePioneerForegroundWithRecovery(log)) return ReportRunResult.Failed("Pioneer lost focus", stopwatch.Elapsed);

            log("Setting 'Payment Confirmed Between' range...");
            if (!SetPaymentsDateRange(item, log)) return ReportRunResult.Failed("Could not set the payment date range", stopwatch.Elapsed);

            if (!EnsurePioneerForegroundWithRecovery(log)) return ReportRunResult.Failed("Pioneer lost focus", stopwatch.Elapsed);

            log("Searching (Search - F12)...");
            if (!InvokeSearchOrF12(log))
            {
                WriteUiaDiagnosticDump("Search / F12", log);
                return ReportRunResult.Failed("Could not run the search (Search - F12)", stopwatch.Elapsed);
            }

            log("Waiting for search results...");
            var resultsReady = await WaitUntilAsync(() => IsResultsTabReady(), DefaultReportTimeout, ct).ConfigureAwait(false);
            if (!resultsReady) return ReportRunResult.Failed("Timed out waiting for search results", stopwatch.Elapsed);

            if (!EnsurePioneerForegroundWithRecovery(log)) return ReportRunResult.Failed("Pioneer lost focus", stopwatch.Elapsed);

            log("Exporting results to Excel...");
            if (!InvokeExportButton(_mainWindow!, "Export search results to Excel", "Excel", log))
                return ReportRunResult.Failed("Could not find the Excel export command", stopwatch.Elapsed);

            var saveOutcome = await SaveAsAndVerify(item.OutputFilePath, log, ct).ConfigureAwait(false);
            if (saveOutcome == SaveAsOutcome.NotRecognised)
                return ReportRunResult.Failed("Save As window not recognised - stopped without typing (see the save-as inventory in the log)", stopwatch.Elapsed);
            if (saveOutcome != SaveAsOutcome.Saved) return ReportRunResult.Failed("Save As did not produce the expected file", stopwatch.Elapsed);

            return ReportRunResult.Saved(item.OutputFilePath, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log($"Automation error: {ReportsLogUpload.Msg(ex)}");
            return ReportRunResult.Failed(ReportsLogUpload.Msg(ex), stopwatch.Elapsed);
        }
    }

    /// <summary>
    /// Pre-run check for the daily POS pass: the same detection RunPosSummary
    /// uses (PosSummaryPlan.FindSearchDrawers over the raw Win32 window list,
    /// Pioneer pid or owner, visible, title contains "Search Drawers"). Sends
    /// nothing. When it is not open, logs the Pioneer windows by class and
    /// title length only.
    /// </summary>
    public bool IsSearchDrawersOpen(Action<string> log)
    {
        try
        {
            var windows = EnumerateWindowsForSearchDrawers();
            var foreground = GetForegroundWindow();
            var found = PosSummaryPlan.FindSearchDrawersMatch(windows, _pioneerProcessId, foreground);
            if (found is not null)
            {
                log(PosLogPrefix + $"Search Drawers check: found (pid={found.Value.Window.ProcessId}, pioneerPid={_pioneerProcessId}, rule={PosSummaryPlan.DescribeRule(found.Value.Rule)}).");
                return true;
            }

            log(PosLogPrefix + PosSummaryPlan.DescribePioneerWindows(windows, _pioneerProcessId, foreground));
            return false;
        }
        catch (Exception ex)
        {
            log(PosLogPrefix + $"Search Drawers check could not run: {ReportsLogUpload.Msg(ex)}");
            return false;
        }
    }

    /// <summary>
    /// One day of the daily POS Summary, from Will's macro ("POS sales.mex",
    /// loop "Run POS reports"; see PosSummaryPlan). Order: verify the
    /// "Search Drawers" window is open -> bring it to the front -> send the
    /// macro's keys, each only while the required window is the OS
    /// foreground window (date read-back after each date; a wrong date
    /// aborts before Alt+o) -> the strict Save As path with
    /// POS_&lt;mm-dd-yy&gt; -> close the "Sales Summary Report" window the
    /// export left (WM_CLOSE first, Alt+F4 only if still open and
    /// foreground) -> wait for "Search Drawers" to be in front again.
    /// Logs never contain a window title.
    /// </summary>
    public async Task<ReportRunResult> RunPosSummary(ReportRunItem item, Action<string> log, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        void L(string message) => log(PosLogPrefix + message);

        try
        {
            ct.ThrowIfCancellationRequested();

            if (_unsafeToContinue)
            {
                L("SKIPPED - a Pioneer window from the previous step may still be open; nothing was sent. Close it by hand and run again.");
                return ReportRunResult.Failed("Skipped - an earlier Save As window may still be open", stopwatch.Elapsed);
            }

            if (_mainWindow is null) return ReportRunResult.Failed("PioneerRx main window not found", stopwatch.Elapsed);

            // ---- 1: the start screen must be open ------------------------
            var drawersMatch = PosSummaryPlan.FindSearchDrawersMatch(EnumerateWindowsForSearchDrawers(), _pioneerProcessId, GetForegroundWindow());
            if (drawersMatch is null)
            {
                L(PosSummaryPlan.OpenSearchDrawersMessage);
                return ReportRunResult.Failed("Open Pioneer's Search Drawers screen first - nothing was sent", stopwatch.Elapsed);
            }

            var drawers = drawersMatch.Value.Window;
            var drawersHandle = drawers.Handle;
            _searchDrawersHandle = drawersHandle;
            L($"step 1: Search Drawers window found (class='{drawers.ClassName}', pid={drawers.ProcessId}, pioneerPid={_pioneerProcessId}, rule={PosSummaryPlan.DescribeRule(drawersMatch.Value.Rule)}, foreground={(GetForegroundWindow() == drawersHandle ? "yes" : "no")}).");

            if (!EnsureHandleForeground(drawersHandle))
            {
                L("FAILED - could not bring the Search Drawers window to the front; nothing was sent.");
                return ReportRunResult.Failed("Could not bring Search Drawers to the front - nothing was sent", stopwatch.Elapsed);
            }

            // ---- 2: the macro's keys, each gated on the right window ------
            var keys = PosSummaryPlan.BuildKeys(item.Begin);
            L($"step 2: sending the macro's {keys.Count} keys for {DailySalesPlan.DateText(item.Begin)}...");
            IReadOnlyCollection<IntPtr>? baselineForReport = null;
            for (var i = 0; i < keys.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var step = keys[i];

                if (!PosWindowRuleHolds(step.Rule, drawersHandle, baselineForReport))
                {
                    L($"FAILED - before key {i + 1}/{keys.Count} ({step.Key}) the required window was not in front; stopped without sending it.");
                    return ReportRunResult.Failed($"Search Drawers lost focus before key {i + 1} - stopped", stopwatch.Elapsed);
                }

                if (step.Key == PosKey.AltO)
                {
                    // Snapshot before the menu opens: the menu popup and later the report
                    // window are "new since" this, and nothing else counts as a key target.
                    CaptureExportBaseline(L, "Alt+o");
                    baselineForReport = _exportBaselineHandles;
                }

                if (!SendPosKey(step, L)) return ReportRunResult.Failed($"Could not send key {i + 1} ({step.Key})", stopwatch.Elapsed);

                if (step.Key == PosKey.TypeDate)
                {
                    Thread.Sleep(KeyEntrySettleDelay);
                    var readBack = TryReadFocusedFieldValue();
                    var decision = ReadbackEvaluator.Decide(readBack, step.Text ?? string.Empty);
                    if (decision == ReadbackDecision.Mismatch)
                    {
                        L($"FAILED - a date field read back as '{readBack}', expected '{step.Text}'. Stopped before opening the report.");
                        return ReportRunResult.Failed("A POS date did not read back correctly - stopped before running the report", stopwatch.Elapsed);
                    }

                    L(decision == ReadbackDecision.Ok
                        ? $"  date {step.Text} read back OK."
                        : "  date read-back unavailable on this field - continuing (check the first saved POS file's date).");
                }

                await Task.Delay(step.SettleMs, ct).ConfigureAwait(false);
            }

            // ---- 3: the report window, then the macro's export click -------
            // (the macro: wait for "Sales Summary Report", 1500 ms, a click on
            // the report window's export control, 1000 ms, then "Save as").
            L("step 3: waiting for the report window...");
            var reportCandidate = await WaitForReportWindowAsync(baselineForReport, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            if (reportCandidate is null)
            {
                L("FAILED - the report window did not appear after Enter. Nothing more was sent.");
                LogSaveAsWindowTable(EnumerateAllTopLevelWindowsForSaveAs(), log);
                _unsafeToContinue = true;
                return ReportRunResult.Failed("The POS report window did not open - stopped", stopwatch.Elapsed);
            }

            var reportHandle = reportCandidate.Value.Handle;
            _previewWindowHandle = reportHandle;
            _previewWindowElement = ResolveNativeHandleToElement(reportHandle);
            L($"report window found (class='{reportCandidate.Value.ClassName}', pid={reportCandidate.Value.ProcessId}).");

            // From here on, any failure closes THIS report window (the safe way) before stopping.
            Task<ReportRunResult> FailAndClose(string reason, bool unsafeAfter)
            {
                L("closing the report window before stopping...");
                var outcome = PreviewCloser.Close(new NativeSaveAsHost(), reportHandle, _pioneerProcessId, PreviewCloseConfirmTimeout, L);
                L($"report window close result: {outcome}.");
                _previewWindowHandle = IntPtr.Zero;
                _previewWindowElement = null;
                var closedOk = outcome is PreviewCloseOutcome.ClosedByMessage or PreviewCloseOutcome.ClosedByAltF4 or PreviewCloseOutcome.AlreadyClosed;
                if (unsafeAfter || !closedOk) _unsafeToContinue = true;
                return Task.FromResult(ReportRunResult.Failed(reason, stopwatch.Elapsed));
            }

            await Task.Delay(PosReportSettleDelay, ct).ConfigureAwait(false);

            if (_previewWindowElement is null) return await FailAndClose("The POS report window could not be read - stopped", false).ConfigureAwait(false);

            if (!await WaitForReportCompletionStatus(log, ct).ConfigureAwait(false))
            {
                return await FailAndClose("Timed out waiting for the POS report to finish generating - never saved", false).ConfigureAwait(false);
            }

            if (!EnsureHandleForeground(reportHandle))
            {
                return await FailAndClose("The POS report window would not come to the front - stopped before exporting", false).ConfigureAwait(false);
            }

            L("exporting to PDF...");
            if (!InvokeExportButton(_previewWindowElement, "Export to PDF", "PDF", log))
            {
                return await FailAndClose("Could not find the PDF export button on the POS report", false).ConfigureAwait(false);
            }

            // ---- 4: Save As (strict Win32 path) ---------------------------
            var saveOutcome = await SaveAsAndVerify(item.OutputFilePath, log, ct).ConfigureAwait(false);
            if (saveOutcome == SaveAsOutcome.NotRecognised)
            {
                return await FailAndClose("Save As window not recognised - stopped without typing (see the save-as inventory in the log)", true).ConfigureAwait(false);
            }

            if (saveOutcome != SaveAsOutcome.Saved)
            {
                return await FailAndClose("Save As did not produce the expected file", false).ConfigureAwait(false);
            }

            // ---- 5: close the saved report window -------------------------
            L("step 5: closing the report window...");
            var closeOutcome = PreviewCloser.Close(new NativeSaveAsHost(), reportHandle, _pioneerProcessId, PreviewCloseConfirmTimeout, L);
            L($"report window close result: {closeOutcome}.");
            _previewWindowHandle = IntPtr.Zero;
            _previewWindowElement = null;
            if (closeOutcome is not (PreviewCloseOutcome.ClosedByMessage or PreviewCloseOutcome.ClosedByAltF4 or PreviewCloseOutcome.AlreadyClosed))
            {
                _unsafeToContinue = true;
                return ReportRunResult.Failed("The saved POS report window could not be closed - stopped", stopwatch.Elapsed);
            }

            // ---- 6: back on Search Drawers for the next day ---------------
            if (!await WaitForHandleForegroundAsync(drawersHandle, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false))
            {
                L("FAILED - Search Drawers did not come back to the front after the report was closed.");
                return ReportRunResult.Failed("Search Drawers did not come back after closing the report - stopped", stopwatch.Elapsed);
            }

            L("step 6: back on Search Drawers.");
            return ReportRunResult.Saved(item.OutputFilePath, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log($"Automation error: {ReportsLogUpload.Msg(ex)}");
            return ReportRunResult.Failed(ReportsLogUpload.Msg(ex), stopwatch.Elapsed);
        }
    }

    private const string PosLogPrefix = "pos: ";

    private bool EnsureHandleForeground(IntPtr handle)
    {
        if (GetForegroundWindow() == handle) return true;
        BringHandleToForeground(handle);
        return WaitUntilSync(() => GetForegroundWindow() == handle, ForegroundSettleTimeout, PollInterval);
    }

    private async Task<bool> WaitForHandleForegroundAsync(IntPtr handle, TimeSpan timeout, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var asked = false;
        while (watch.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsWindow(handle) || !IsWindowVisible(handle)) return false;
            if (GetForegroundWindow() == handle) return true;
            if (!asked && watch.Elapsed > TimeSpan.FromSeconds(2))
            {
                asked = true;
                BringHandleToForeground(handle);
            }

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }

        return GetForegroundWindow() == handle;
    }

    /// <summary>True when the window a key needs is the foreground window right now (Search Drawers: handle + title re-checked; menus: any Pioneer window).</summary>
    private bool PosWindowRuleHolds(PosForegroundRule rule, IntPtr drawersHandle, IReadOnlyCollection<IntPtr>? baseline)
    {
        try
        {
            var foregroundHandle = GetForegroundWindow();
            if (foregroundHandle == IntPtr.Zero) return false;

            var titleStillMatches = false;
            if (IsWindow(drawersHandle) && IsWindowVisible(drawersHandle))
            {
                var title = new StringBuilder(256);
                GetWindowText(drawersHandle, title, title.Capacity);
                titleStillMatches = PosSummaryPlan.TitleContains(title.ToString(), PosSummaryPlan.SearchDrawersTitle);
            }

            SaveAsCandidate? foreground = null;
            foreach (var c in EnumerateAllTopLevelWindowsForSaveAs())
            {
                if (c.Handle == foregroundHandle) { foreground = c; break; }
            }

            var mainHandle = _mainWindow is null ? IntPtr.Zero : SafeNativeHandle(_mainWindow);
            return PosSummaryPlan.KeyTargetAllowed(rule, foreground, drawersHandle, titleStillMatches, mainHandle, _pioneerProcessId, baseline);
        }
        catch
        {
            return false;
        }
    }

    private bool SendPosKey(PosKeyStep step, Action<string> L)
    {
        try
        {
            switch (step.Key)
            {
                case PosKey.Alt:
                    Keyboard.Type(VirtualKeyShort.ALT);
                    break;
                case PosKey.Tab:
                    return NativeInput.SendSpecialKey((ushort)VirtualKeyShort.TAB, f => L($"  Tab: {f}"));
                case PosKey.TypeDate:
                    return NativeInput.TypeKeystrokes(step.Text ?? string.Empty, (int)NativeInput.KeystrokeCharDelay.TotalMilliseconds, f => L($"  date: {f}"));
                case PosKey.AltO:
                    Keyboard.TypeSimultaneously(VirtualKeyShort.ALT, VirtualKeyShort.KEY_O);
                    break;
                case PosKey.ArrowDown:
                    return NativeInput.SendSpecialKey((ushort)VirtualKeyShort.DOWN, f => L($"  ArrowDown: {f}"));
                case PosKey.Enter:
                    return NativeInput.SendSpecialKey((ushort)VirtualKeyShort.RETURN, f => L($"  Enter: {f}"));
            }

            return true;
        }
        catch (Exception ex)
        {
            L($"  key {step.Key} failed ({ex.GetType().Name}).");
            return false;
        }
    }

    /// <summary>The macro's "wait for window Sales Summary Report": polls for a window of Pioneer, new since the baseline, whose title names the report.</summary>
    private async Task<SaveAsCandidate?> WaitForReportWindowAsync(IReadOnlyCollection<IntPtr>? baseline, TimeSpan timeout, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var report = PosSummaryPlan.FindReportWindow(EnumerateAllTopLevelWindowsForSaveAs(), _pioneerProcessId, baseline, ExcludedSaveAsHandles());
            if (report is not null) return report;
            if (watch.Elapsed >= timeout) return null;
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The macro's 1500 ms wait between the report window appearing and the export click.</summary>
    private static readonly TimeSpan PosReportSettleDelay = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// A Sales report after the POS pass: the "Search Drawers" window may
    /// still be open on top, so make the main window the foreground window
    /// first (verified) - no-op when RunPosSummary never ran.
    /// </summary>
    private bool ReturnToMainWindowAfterPos(Action<string> log)
    {
        if (_searchDrawersHandle == IntPtr.Zero) return true;

        var drawers = _searchDrawersHandle;
        _searchDrawersHandle = IntPtr.Zero;
        var mainHandle = _mainWindow is null ? IntPtr.Zero : SafeNativeHandle(_mainWindow);
        if (mainHandle == IntPtr.Zero) return false;
        if (mainHandle == drawers) return true;

        if (EnsureHandleForeground(mainHandle))
        {
            log(PosLogPrefix + "main Pioneer window brought to the front for the Sales reports.");
            return true;
        }

        log(PosLogPrefix + "could not bring the main Pioneer window to the front - nothing was sent.");
        return false;
    }

    /// <summary>
    /// "Test date entry" button (W-T92 round 3, GOAL brief step 3):
    /// exercises ONLY the date-entry portion of RunFinancialReport's
    /// SetReportParameters/ReplayReportParameterKeyPlan against whatever
    /// "Report Parameters" window is ALREADY open in Pioneer right now -
    /// no ribbon navigation, no report-row selection, and (per the brief)
    /// never F12 - so Will can verify the Tab+type+read-back behavior in
    /// about 5 seconds and paste the resulting log, without ever actually
    /// running or saving a report. FindMainWindow still has to run first
    /// (it's what sets _pioneerProcessId, which
    /// EnumeratePioneerOwnedTopLevelWindows/WaitForReportParametersWindow
    /// both depend on) — this does not open Analysis &gt; Financial Reports
    /// itself; Will opens the popup by hand (or leaves one open from a
    /// prior run) before clicking the button.
    /// </summary>
    public Task<ReportRunResult> TestDateEntry(ReportRunItem item, Action<string> log, CancellationToken ct)
    {
        // Synchronous by design (no FlaUI/UIA call this method makes ever
        // awaits anything - FindMainWindow, WaitForReportParametersWindow,
        // EnsureWindowForeground, ReplayReportParameterKeyPlan are all
        // sync) - Task.FromResult rather than `async` so this doesn't
        // carry a needless async state machine / CS1998 warning; a thrown
        // OperationCanceledException still propagates to the caller
        // exactly the way an awaited one would (ReportsCoordinator always
        // calls this from inside its own try/await).
        var stopwatch = Stopwatch.StartNew();
        try
        {
            ct.ThrowIfCancellationRequested();

            // Round 6 (W-T92 follow-up): this button never runs row
            // selection, so any cached handle would be stale from a
            // previous run - always fall through to WaitForReportParametersWindow's
            // title-agnostic "any non-main Pioneer window" search below.
            _reportParametersWindowHandle = IntPtr.Zero;

            if (!FindMainWindow(log, ct) || _mainWindow is null)
                return Task.FromResult(ReportRunResult.Failed("PioneerRx main window not found", stopwatch.Elapsed));

            log("Locating the currently open 'Report Parameters' window...");
            var reportParametersWindow = WaitForReportParametersWindow(log, ct);
            if (reportParametersWindow is null)
            {
                log("'Report Parameters' window not found - open it in Pioneer first (Analysis > Financial Reports, double-click a report), then click Test date entry again.");
                return Task.FromResult(ReportRunResult.Failed("'Report Parameters' window not open", stopwatch.Elapsed));
            }

            log($"'Report Parameters' window found. class='{SafeClassName(reportParametersWindow)}' title_len={SafeName(reportParametersWindow).Length}");

            if (!ForegroundAndSettleReportParametersWindow(reportParametersWindow, log))
                return Task.FromResult(ReportRunResult.Failed("'Report Parameters' window lost focus", stopwatch.Elapsed));

            if (item.Entry.ParameterKind == ReportParameterKind.PaymentsSearch)
            {
                log("Test date entry does not apply to the Payments report (it never uses this popup) - pick a different report.");
                return Task.FromResult(ReportRunResult.Failed("Payments report has no Report Parameters popup", stopwatch.Elapsed));
            }

            var plan = ReportParameterKeyPlan.Build(item.Entry, item.Begin, item.End, includeF12: false);
            var ok = ReplayReportParameterKeyPlan(plan, reportParametersWindow, log);

            var result = ok
                ? ReportRunResult.Saved("(test only - no F12 sent, nothing was run)", stopwatch.Elapsed)
                : ReportRunResult.Failed("Date entry test failed - see the log lines above", stopwatch.Elapsed);
            return Task.FromResult(result);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log($"Automation error: {ReportsLogUpload.Msg(ex)}");
            return Task.FromResult(ReportRunResult.Failed(ReportsLogUpload.Msg(ex), stopwatch.Elapsed));
        }
    }

    // ------------------------------------------------------------------
    // FOREGROUND / SAFETY
    // ------------------------------------------------------------------

    /// <summary>
    /// Re-checks the OS foreground window belongs to Pioneer's process
    /// before any keystroke/click is sent (GOAL brief SAFETY: "before
    /// sending any keystroke re-check the foreground window is Pioneer's
    /// ... otherwise abort the report"). Makes one attempt to restore
    /// focus first (Pioneer may simply have been alt-tabbed away from,
    /// e.g. by a screen saver or a passing notification) before giving
    /// up — never clicks anything to do so, only SetForegroundWindow on
    /// Pioneer's own cached handle.
    /// </summary>
    private bool EnsurePioneerForeground(Action<string> log)
    {
        if (_mainWindow is null) return false;

        if (IsForegroundOwnedByPioneer()) return true;

        BringToForeground(_mainWindow);

        // Round 2 fix (GOAL brief step 3): was a single fixed 150ms sleep
        // then one check - now a bounded poll, same PollInterval/idiom as
        // WaitUntilAsync below, since focus changes can take longer than
        // 150ms to settle on a slow machine.
        if (WaitUntilSync(IsForegroundOwnedByPioneer, ForegroundSettleTimeout, PollInterval)) return true;

        log("Pioneer lost focus - aborting this report.");
        return false;
    }

    /// <summary>
    /// Round 3 fix (GOAL brief fix 1: "make 'Pioneer lost focus'
    /// recoverable once ... re-activate the main window ... and retry the
    /// step one time before aborting"). Wraps EnsurePioneerForeground
    /// (which already tries BringToForeground once, then polls up to
    /// ForegroundSettleTimeout before giving up) with exactly ONE more
    /// full recovery attempt before the caller truly aborts the report -
    /// used only at RunFinancialReport/RunPaymentsExport's own top-level
    /// step guards, not the finer-grained per-keystroke checks already
    /// inside the ribbon-navigation strategies (those already get
    /// resilience from trying three independent strategies in turn).
    /// </summary>
    private bool EnsurePioneerForegroundWithRecovery(Action<string> log)
    {
        if (EnsurePioneerForeground(log)) return true;
        if (_mainWindow is null) return false;

        log("Retrying once - re-activating the PioneerRx main window...");
        BringToForeground(_mainWindow);

        if (WaitUntilSync(IsForegroundOwnedByPioneer, ForegroundSettleTimeout, PollInterval)) return true;

        log("Pioneer lost focus - recovery attempt failed, aborting this report.");
        return false;
    }

    /// <summary>
    /// Round 4 (W-T92 follow-up, GOAL brief step 1: "Bring it to the
    /// foreground and verify foreground == that window before any key
    /// goes out"). Unlike EnsurePioneerForeground (which only checks the
    /// OS foreground window's PROCESS id - true for ANY Pioneer-owned
    /// window, main window included), this checks the SPECIFIC window
    /// handle - used for the "Report Parameters" popup, a separate
    /// top-level window from _mainWindow that every date/F12 keystroke
    /// must land on exactly, never on whatever else happens to belong to
    /// Pioneer's process. Same one-retry shape as EnsurePioneerForeground:
    /// bring it forward once, poll up to ForegroundSettleTimeout, else
    /// fail rather than guess.
    /// </summary>
    private bool EnsureWindowForeground(AutomationElement window, Action<string> log, string windowLabel)
    {
        var handle = SafeNativeHandle(window);
        if (handle == IntPtr.Zero)
        {
            log($"{windowLabel}: no usable window handle.");
            return false;
        }

        if (GetForegroundWindow() == handle) return true;

        BringToForeground(window);

        if (WaitUntilSync(() => GetForegroundWindow() == handle, ForegroundSettleTimeout, PollInterval)) return true;

        log($"{windowLabel} lost focus - aborting.");
        return false;
    }

    /// <summary>
    /// Round 6 (W-T92 follow-up, GOAL brief step 4: "bring it to the
    /// foreground if it is not ... wait the macro's settle delay ... then
    /// run the existing date-entry sequence unchanged"). Shared by
    /// RunFinancialReport and TestDateEntry - both used to call
    /// EnsureWindowForeground directly and go straight into date entry
    /// with no pause at all; Will's own macro waits after the popup opens
    /// before it starts typing.
    /// </summary>
    private bool ForegroundAndSettleReportParametersWindow(AutomationElement window, Action<string> log)
    {
        if (!EnsureWindowForeground(window, log, "Report Parameters window")) return false;

        log($"  settling {ReportParametersSettleDelay.TotalMilliseconds:0}ms before date entry...");
        Thread.Sleep(ReportParametersSettleDelay);
        return true;
    }

    /// <summary>Synchronous counterpart to WaitUntilAsync below, for the handful of call sites (EnsurePioneerForeground, the keyboard fallback steps) that run on the calling thread with no CancellationToken in scope.</summary>
    private static bool WaitUntilSync(Func<bool> condition, TimeSpan timeout, TimeSpan pollInterval)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            bool result;
            try { result = condition(); }
            catch { result = false; }

            if (result) return true;
            if (DateTime.UtcNow >= deadline) return false;

            Thread.Sleep(pollInterval);
        }
    }

    /// <summary>
    /// Round 6 (W-T92 follow-up, GOAL brief step 2: "'Pioneer lost focus'
    /// must mean the foreground window belongs to a different PROCESS than
    /// Pioneer - any window of the Pioneer PID (main window, the popup, its
    /// dialogs) counts as focused"). This was already a process-id (not
    /// window-handle) comparison, so it already treats the "Report
    /// Parameters" popup - or any other Pioneer-owned window - as focused;
    /// the pure decision itself is now factored out into
    /// ForegroundOwnershipRule so it is unit tested directly, independent
    /// of GetForegroundWindow/GetWindowThreadProcessId.
    /// </summary>
    private bool IsForegroundOwnedByPioneer()
    {
        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            GetWindowThreadProcessId(fg, out var pid);
            return ForegroundOwnershipRule.IsStillFocused((int)pid, _pioneerProcessId);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Round 2 fix (GOAL brief step 5 - "make BringToForeground more
    /// robust"): restores the window first if it's minimized (a plain
    /// SetForegroundWindow does nothing useful for an iconic window), then
    /// tries SetForegroundWindow directly. Windows often refuses that call
    /// outright for a background process unless its thread is attached to
    /// the current foreground thread's input queue - if the direct call
    /// didn't take, falls back to the classic AttachThreadInput trick
    /// (attach, retry, detach) before giving up. Every step is best-effort
    /// - EnsurePioneerForeground always re-checks the REAL OS foreground
    /// window afterward and aborts the report rather than trust this
    /// blindly.
    /// </summary>
    private static void BringToForeground(AutomationElement window) => BringHandleToForeground(SafeNativeHandle(window));

    private static void BringHandleToForeground(IntPtr handle)
    {
        try
        {
            if (handle == IntPtr.Zero) return;

            if (IsIconic(handle))
            {
                ShowWindow(handle, SW_RESTORE);
            }

            if (SetForegroundWindow(handle)) return;

            var foregroundWindow = GetForegroundWindow();
            if (foregroundWindow == IntPtr.Zero) return;

            var foregroundThreadId = GetWindowThreadProcessId(foregroundWindow, out _);
            var currentThreadId = GetCurrentThreadId();
            if (foregroundThreadId == 0 || foregroundThreadId == currentThreadId) return;

            if (!AttachThreadInput(currentThreadId, foregroundThreadId, true)) return;
            try
            {
                SetForegroundWindow(handle);
            }
            finally
            {
                AttachThreadInput(currentThreadId, foregroundThreadId, false);
            }
        }
        catch
        {
            // Best-effort only - EnsurePioneerForeground's caller re-checks
            // and aborts if this didn't actually work.
        }
    }

    private static int SafeProcessId(AutomationElement element)
    {
        try { return element.FrameworkAutomationElement.ProcessId; }
        catch { return 0; }
    }

    /// <summary>Shared by BringToForeground, EnumeratePioneerOwnedTopLevelWindows, FindPreviewWindow, and IsPreviewReady — the one place this app reads an AutomationElement's native HWND.</summary>
    private static IntPtr SafeNativeHandle(AutomationElement element)
    {
        try
        {
            var handle = element.FrameworkAutomationElement.NativeWindowHandle;
            return handle ?? IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static bool IsPioneerProcess(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return string.Equals(process.ProcessName, PioneerProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------
    // RIBBON NAVIGATION
    // ------------------------------------------------------------------

    /// <summary>
    /// Round 2 rewrite (Will's first real run: "UIA navigation to
    /// 'Analysis' > 'Financial Reports' failed - trying keyboard fallback"
    /// ... "failed - Could not open Analysis > Financial Reports" - the
    /// single UIA guess AND the single keyboard guess both missed, with no
    /// way to tell why). Tries three independent strategies in order,
    /// confirming the target screen actually appeared after EACH one
    /// (GOAL brief step 2iii) before giving up and moving to the next -
    /// only if all three fail does this write the diagnostic dump (step
    /// 1) and return false:
    ///   1. UIA name match - any descendant (any ControlType) whose Name
    ///      equals/starts-with the tab name, then the same for the button
    ///      name, each activated via whichever pattern it supports.
    ///   2. Keyboard KeyTips - tap Alt (enters ribbon key-tip mode), then
    ///      type each name's first letter in turn, same shape as the
    ///      original fallback but with 1.5s settle waits instead of the
    ///      old fixed 200/300/500ms sleeps.
    ///   3. Keyboard Alt+letter accelerators - Will's Macro Express style,
    ///      holding Alt down WITH each letter (TypeSimultaneously) rather
    ///      than tapping Alt separately first.
    /// </summary>
    private async Task<bool> OpenRibbonScreen(string tabName, string buttonName, Action<string> log, CancellationToken ct)
    {
        var confirmationHints = RibbonScreenConfirmation.BuildConfirmationHints(buttonName);

        log($"Ribbon navigation strategy 1/3 (UIA name match) for '{tabName}' > '{buttonName}'...");
        if (TryUiaNameMatchNavigate(tabName, buttonName, log)
            && await WaitForScreenConfirmation(confirmationHints, ct).ConfigureAwait(false))
        {
            return true;
        }

        log($"Ribbon navigation strategy 2/3 (keyboard KeyTips: Alt, then '{tabName}'/'{buttonName}' first letters)...");
        if (TryKeyboardKeyTipsNavigate(tabName, buttonName, log, ct)
            && await WaitForScreenConfirmation(confirmationHints, ct).ConfigureAwait(false))
        {
            return true;
        }

        log($"Ribbon navigation strategy 3/3 (keyboard Alt+letter accelerators for '{tabName}'/'{buttonName}')...");
        if (TryKeyboardAcceleratorNavigate(tabName, buttonName, log, ct)
            && await WaitForScreenConfirmation(confirmationHints, ct).ConfigureAwait(false))
        {
            return true;
        }

        log($"All ribbon navigation strategies failed for '{tabName}' > '{buttonName}'.");
        WriteUiaDiagnosticDump($"{tabName} > {buttonName} navigation", log);
        return false;
    }

    /// <summary>Strategy 1: UIA name match. Logs what each of the two lookups found before returning, per GOAL brief step 1 ("log which lookup strategy was tried and what each found").</summary>
    private bool TryUiaNameMatchNavigate(string tabName, string buttonName, Action<string> log)
    {
        var tab = FindDescendantByNamePrefix(_mainWindow!, tabName);
        log($"  UIA lookup '{tabName}': {(tab is null ? "not found" : "found")}");
        if (tab is null || !TryActivateRibbonElement(tab, log)) return false;

        var button = FindDescendantByNamePrefix(_mainWindow!, buttonName);
        log($"  UIA lookup '{buttonName}': {(button is null ? "not found" : "found")}");
        return button is not null && TryActivateRibbonElement(button, log);
    }

    /// <summary>Any descendant (any ControlType) whose Name equals or starts with <paramref name="namePrefix"/>, case-insensitive - deliberately broader than FindDescendantByName's exact/typed match, since Pioneer's ribbon may not expose "Analysis" as a TabItem the way the phase-1 guess assumed.</summary>
    private static AutomationElement? FindDescendantByNamePrefix(AutomationElement root, string namePrefix)
    {
        if (string.IsNullOrEmpty(namePrefix)) return null;

        try
        {
            var descendants = root.FindAllDescendants();
            foreach (var candidate in descendants)
            {
                string? name;
                try { name = candidate.Name; } catch { continue; }
                if (string.IsNullOrEmpty(name)) continue;
                if (name.StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase)) return candidate;
            }
        }
        catch
        {
            // fall through to null below
        }

        return null;
    }

    /// <summary>
    /// GOAL brief step 2i's ordered activation attempts: SelectionItem,
    /// then Invoke, then ExpandCollapse, then a mouse click at the
    /// element's bounding-rectangle centre. Logs which one actually
    /// worked (or that none did).
    ///
    /// Review fix (blocker 2): the mouse click is the one activation path
    /// that lands on WHATEVER window is physically at that screen point
    /// the instant the click fires, regardless of which AutomationElement
    /// this method was asked to click - a focus change between the UIA
    /// lookup and this call could put a completely different window
    /// there. Immediately before the click: re-run EnsurePioneerForeground
    /// (existing guard), then independently confirm via WindowFromPoint
    /// that the window ACTUALLY AT the click point belongs to Pioneer's
    /// own process id (IsPointOwnedByPioneer) - skip the click and log why
    /// rather than guess if either check fails. Instance method (not
    /// static) so it can call those instance guards.
    /// </summary>
    private bool TryActivateRibbonElement(AutomationElement element, Action<string> log)
    {
        try
        {
            if (element.Patterns.SelectionItem.IsSupported)
            {
                element.Patterns.SelectionItem.Pattern.Select();
                log("    activated via SelectionItem");
                return true;
            }
        }
        catch { /* try the next pattern */ }

        try
        {
            if (element.Patterns.Invoke.IsSupported)
            {
                element.Patterns.Invoke.Pattern.Invoke();
                log("    activated via Invoke");
                return true;
            }
        }
        catch { /* try the next pattern */ }

        try
        {
            if (element.Patterns.ExpandCollapse.IsSupported)
            {
                element.Patterns.ExpandCollapse.Pattern.Expand();
                log("    activated via ExpandCollapse");
                return true;
            }
        }
        catch { /* fall through to the mouse click below */ }

        try
        {
            var rect = element.BoundingRectangle;
            if (rect.Width > 0 && rect.Height > 0)
            {
                var center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);

                if (!EnsurePioneerForeground(log))
                {
                    log("    skipping mouse click - Pioneer lost focus");
                    return false;
                }

                if (!IsPointOwnedByPioneer(center))
                {
                    log("    skipping mouse click - the window at the click point is not Pioneer's");
                    return false;
                }

                Mouse.LeftClick(center);
                log("    activated via mouse click at bounding-rectangle centre");
                return true;
            }
        }
        catch { /* fall through to false below */ }

        log("    could not activate - no supported pattern and no usable bounding rectangle");
        return false;
    }

    /// <summary>Review fix (blocker 2): confirms the window physically AT <paramref name="point"/> right now belongs to Pioneer's own process, via WindowFromPoint + GetWindowThreadProcessId - an independent, stronger check than EnsurePioneerForeground's OS-foreground-window check, since "the foreground window" and "whatever is under this exact pixel" aren't always the same window.</summary>
    private bool IsPointOwnedByPioneer(Point point)
    {
        try
        {
            var hwnd = WindowFromPoint(new POINT { X = point.X, Y = point.Y });
            if (hwnd == IntPtr.Zero) return false;

            GetWindowThreadProcessId(hwnd, out var pid);
            return _pioneerProcessId != 0 && pid == (uint)_pioneerProcessId;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Strategy 2: the original keyboard fallback shape (tap Alt for key-tips, then each name's first letter) with 1.5s settle waits and a per-keystroke foreground re-check. Non-blocking review fix: checks <paramref name="ct"/> at the top and between keystrokes so Stop responds promptly instead of waiting out the full ~4.5s of settle sleeps first - cancellation propagates as OperationCanceledException, same contract as the rest of this class.</summary>
    private bool TryKeyboardKeyTipsNavigate(string tabName, string buttonName, Action<string> log, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();

            // Re-check foreground before EACH keystroke, not just once
            // before the whole sequence - three separate sends is enough
            // time for focus to move between them.
            if (!EnsurePioneerForeground(log)) return false;
            Keyboard.Press(VirtualKeyShort.ALT);
            Keyboard.Release(VirtualKeyShort.ALT);
            Thread.Sleep(KeyboardStepWait);

            ct.ThrowIfCancellationRequested();
            if (!EnsurePioneerForeground(log)) return false;
            Keyboard.Type(tabName.Substring(0, 1));
            Thread.Sleep(KeyboardStepWait);

            ct.ThrowIfCancellationRequested();
            if (!EnsurePioneerForeground(log)) return false;
            Keyboard.Type(buttonName.Substring(0, 1));
            Thread.Sleep(KeyboardStepWait);

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Strategy 3: classic held-Alt accelerator combos (Alt+letter for the tab, Alt+letter for the button) - Will's Macro Express macros use this style, distinct from strategy 2's tap-then-type key-tips sequence. Same non-blocking cancellation-responsiveness fix as TryKeyboardKeyTipsNavigate.</summary>
    private bool TryKeyboardAcceleratorNavigate(string tabName, string buttonName, Action<string> log, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!EnsurePioneerForeground(log)) return false;
            if (!SendAltLetterCombo(tabName)) return false;
            Thread.Sleep(KeyboardStepWait);

            ct.ThrowIfCancellationRequested();
            if (!EnsurePioneerForeground(log)) return false;
            if (!SendAltLetterCombo(buttonName)) return false;
            Thread.Sleep(KeyboardStepWait);

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Sends Alt held down simultaneously with <paramref name="name"/>'s first letter (FlaUI's TypeSimultaneously). Returns false without sending anything if the first character isn't a plain A-Z letter.</summary>
    private static bool SendAltLetterCombo(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;

        var key = LetterToVirtualKey(name[0]);
        if (key is null) return false;

        Keyboard.TypeSimultaneously(VirtualKeyShort.ALT, key.Value);
        return true;
    }

    /// <summary>
    /// UNVERIFIED assumption (flagged per this file's own risk posture):
    /// FlaUI.Core.WindowsAPI.VirtualKeyShort's KEY_A..KEY_Z members follow
    /// the standard Win32 virtual-key codes (0x41-0x5A), which are the
    /// same numeric values as uppercase ASCII 'A'-'Z' - confirmed present
    /// in the referenced FlaUI.Core 4.0.0 package's own XML docs (KEY_A
    /// through KEY_Z all exist), but the exact enum values were not
    /// independently re-verified against Win32's VK_A..VK_Z table on this
    /// Mac (no dotnet/Windows here to spot-check at runtime).
    /// </summary>
    private static VirtualKeyShort? LetterToVirtualKey(char letter)
    {
        var upper = char.ToUpperInvariant(letter);
        if (upper < 'A' || upper > 'Z') return null;

        return (VirtualKeyShort)((int)VirtualKeyShort.KEY_A + (upper - 'A'));
    }

    /// <summary>GOAL brief step 2iii: after a navigation strategy runs, poll (every PollInterval, via WaitUntilAsync) up to RibbonConfirmationTimeout for the target screen to actually appear.</summary>
    private async Task<bool> WaitForScreenConfirmation(IReadOnlyList<string> nameHints, CancellationToken ct) =>
        await WaitUntilAsync(() => IsScreenConfirmed(nameHints), RibbonConfirmationTimeout, ct).ConfigureAwait(false);

    /// <summary>True once EITHER a descendant of the main window matches one of the hints by exact name, OR a Pioneer-owned top-level window's title CONTAINS one of them (see RibbonScreenConfirmation - e.g. "Run Financial Reports", the screen's own list-title convention).</summary>
    private bool IsScreenConfirmed(IReadOnlyList<string> nameHints)
    {
        if (_mainWindow is null) return false;

        foreach (var hint in nameHints)
        {
            if (FindDescendantByName(_mainWindow, hint) is not null) return true;
        }

        foreach (var (_, candidate) in EnumeratePioneerOwnedTopLevelWindows())
        {
            if (RibbonScreenConfirmation.NameContainsAnyHint(candidate.Title, nameHints)) return true;
        }

        return false;
    }

    // ------------------------------------------------------------------
    // ROW SELECTION (Round 3 - GOAL brief fix 2: "each of those reports
    // has to be double clicked on to get them to open the next window")
    // ------------------------------------------------------------------

    /// <summary>
    /// Round 6 rewrite (W-T92 follow-up, Will's build da39140 run: the
    /// double-click DID open the "Report Parameters" popup, but the old
    /// title match ("contains 'Report Parameters'") never recognized it -
    /// see WaitForNewPioneerWindow's own doc for the theory - so this
    /// fell through to grid-keyboard arrow keys landing on the now-open
    /// popup's date field ("scrolling through the months") and then
    /// aborted with "Pioneer lost focus" when a later foreground check hit
    /// a window it didn't expect). Detection of "did the row open" is now
    /// title-agnostic entirely: a native-window-inventory snapshot is
    /// taken once before any strategy runs, and after each strategy's
    /// click/Enter attempt, WaitForNewPioneerWindow polls for ANY new
    /// visible top-level window of Pioneer's own pid against that
    /// baseline - GOAL brief step 3's own rule ("a new window means the
    /// row opened") IS the confirmation now, not a side effect of it.
    ///
    /// Tries each row-text candidate (PioneerRowText, then
    /// PioneerRowTextAlias if the catalog entry has one) and, for each,
    /// the three layered strategies in order (UIA deep search, grid
    /// keyboard, OCR) via the pure ReportRowSelectionSequencer - stopping
    /// at the first strategy whose own attempt AND the new-window
    /// confirmation both succeed. hardStop (GOAL brief step 3: "never
    /// start row strategy 2 or 3 ... if a new Pioneer window appeared
    /// after strategy 1") is now set the instant ANY new window is
    /// confirmed, success or not - there is no more "unexpected, keep
    /// going" case now that recognizing the popup doesn't depend on its
    /// title: once something new opened, every later strategy attempt
    /// would just be sending clicks/keys into a screen that already
    /// moved on.
    /// </summary>
    private bool TrySelectAndOpenReportRow(ReportCatalogEntry entry, Action<string> log, CancellationToken ct)
    {
        var rowTextCandidates = ReportRowSelectionSequencer.BuildRowTextCandidates(entry);
        var baselineHandles = SnapshotPioneerWindowHandles();
        var hardStop = false;

        bool RunStrategy(Func<string, bool> clickAttempt, string rowText)
        {
            if (hardStop) return false;

            var clicked = clickAttempt(rowText);
            if (!clicked) return false;

            var newWindow = WaitForNewPioneerWindow(baselineHandles, ReportParametersConfirmationTimeout, log, ct);
            if (newWindow is null) return false;

            // A new Pioneer-owned top-level window appeared - the row DID
            // open, whatever its title is. Never try a later strategy
            // against a screen that has already moved on, and hand the
            // confirmed handle straight to WaitForReportParametersWindow
            // so it resolves this EXACT window rather than re-searching.
            hardStop = true;
            _reportParametersWindowHandle = newWindow.Value.Handle;
            return true;
        }

        bool UiaDeepSearchStrategy(string rowText) => RunStrategy(rt => TryDeepUiaRowSelect(rt, log), rowText);
        bool GridKeyboardStrategy(string rowText) => RunStrategy(rt => TryGridKeyboardRowSelect(rt, baselineHandles, log, ct), rowText);
        bool OcrStrategy(string rowText) => RunStrategy(rt => TryOcrRowSelectSync(rt, log, ct), rowText);

        var strategies = new List<Func<string, bool>> { UiaDeepSearchStrategy, GridKeyboardStrategy, OcrStrategy };

        return ReportRowSelectionSequencer.TrySelect(rowTextCandidates, strategies, (rowText, strategyNumber) =>
            log($"  Row selection strategy {strategyNumber}/3 for '{rowText}'..."));
    }

    /// <summary>Native (non-UIA) snapshot of Pioneer's own visible top-level window handles right now - the "before" baseline WaitForNewPioneerWindow diffs against. See EnumerateVisibleTopLevelWindowsForProcess's own doc for why this is raw Win32, not EnumeratePioneerOwnedTopLevelWindows' UIA desktop walk.</summary>
    private HashSet<IntPtr> SnapshotPioneerWindowHandles() =>
        new(EnumerateVisibleTopLevelWindowsForProcess(_pioneerProcessId).Select(w => w.Handle));

    /// <summary>
    /// Round 6 (W-T92 follow-up, GOAL brief step 1): polls (every
    /// PollInterval, up to <paramref name="timeout"/>) for any NEW visible
    /// top-level window of Pioneer's own process id that wasn't in
    /// <paramref name="baselineHandles"/> - title-agnostic by
    /// construction, since EnumerateVisibleTopLevelWindowsForProcess never
    /// reads a window's title text at all. Logs the diff (class/
    /// title-length/size/owner handle - never a title, per this file's
    /// established PHI-safety convention, see MainWindowCandidateLog) the
    /// moment something new is found, and the full last-seen inventory if
    /// nothing ever appears, so a future failure can still be diagnosed
    /// from the run log alone.
    ///
    /// Review fix (BLOCKING, round 6 review): NewWindowDetector.NewWindows
    /// itself now excludes transient chrome (tooltips, combo/auto-suggest
    /// dropdowns, IME windows, anything under 100x100 - see
    /// TransientWindowFilter's own doc) so a false positive there can
    /// never trigger TrySelectAndOpenReportRow's hardStop the way the
    /// original title-matching bug did. Every window
    /// NewWindowDetector.IgnoredTransientWindows reports is logged too
    /// (once per handle, per poll call) so a real miss is still
    /// diagnosable - it just never counts as "the" new window. When more
    /// than one real new window exists, NewWindows already returns them
    /// largest-first, so index 0 here is always the biggest.
    /// </summary>
    private NativeWindowSnapshot? WaitForNewPioneerWindow(IReadOnlyCollection<IntPtr> baselineHandles, TimeSpan timeout, Action<string> log, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        var lastSnapshot = new List<NativeWindowSnapshot>();
        var loggedIgnoredHandles = new HashSet<IntPtr>();

        while (true)
        {
            if (ct.IsCancellationRequested) return null;

            lastSnapshot = EnumerateVisibleTopLevelWindowsForProcess(_pioneerProcessId);
            var newWindows = NewWindowDetector.NewWindows(baselineHandles, lastSnapshot);

            foreach (var ignored in NewWindowDetector.IgnoredTransientWindows(baselineHandles, lastSnapshot))
            {
                if (loggedIgnoredHandles.Add(ignored.Handle))
                {
                    log($"    {NativeWindowSnapshotLog.FormatIgnoredTransient(ignored)}");
                }
            }

            if (newWindows.Count > 0)
            {
                foreach (var w in newWindows)
                {
                    log($"    new Pioneer window: {NativeWindowSnapshotLog.Format(w)}");
                }

                return newWindows[0];
            }

            if (DateTime.UtcNow >= deadline) break;
            Thread.Sleep(PollInterval);
        }

        log("    no new Pioneer window appeared within the timeout. Current inventory:");
        if (lastSnapshot.Count == 0)
        {
            log("      (none)");
        }
        foreach (var w in lastSnapshot)
        {
            log($"      {NativeWindowSnapshotLog.Format(w)}");
        }

        return null;
    }

    /// <summary>
    /// Round 6 rewrite (W-T92 follow-up). Prefers the exact window
    /// TrySelectAndOpenReportRow already confirmed opened
    /// (_reportParametersWindowHandle, set by its own WaitForNewPioneerWindow
    /// call) - resolving a cached HANDLE instead of re-searching means this
    /// can never land on a DIFFERENT window than the one row selection
    /// actually saw appear. Falls back to a title-agnostic "any non-main
    /// Pioneer-owned window" poll only when there is no cached handle (the
    /// "Test date entry" button runs this with no row selection having
    /// happened first - see that method's own doc) or the cached handle no
    /// longer resolves to a live window.
    /// </summary>
    private AutomationElement? WaitForReportParametersWindow(Action<string> log, CancellationToken ct)
    {
        if (_reportParametersWindowHandle != IntPtr.Zero)
        {
            var cached = ResolveNativeHandleToElement(_reportParametersWindowHandle);
            if (cached is not null) return cached;

            log("  cached 'Report Parameters' window handle is no longer visible - falling back to a fresh search.");
        }

        AutomationElement? match = null;

        // Non-blocking review fix: reuses WaitUntilSync (same poll/timeout
        // idiom as EnsurePioneerForeground etc.) instead of a hand-rolled
        // deadline loop - the condition delegate both checks cancellation
        // (returning true to stop polling early, same as WaitUntilSync's
        // own "stop as soon as the condition is met" contract) and stashes
        // whatever FindNonMainPioneerWindowElement found into the
        // captured `match` local.
        WaitUntilSync(() =>
        {
            if (ct.IsCancellationRequested) return true;
            match = FindNonMainPioneerWindowElement();
            return match is not null;
        }, ReportParametersWindowLocateTimeout, PollInterval);

        return ct.IsCancellationRequested ? null : match;
    }

    /// <summary>Title-agnostic fallback used only when there's no confirmed handle from row selection (see WaitForReportParametersWindow's own doc): any visible Pioneer-owned top-level window that isn't the main ribbon window.</summary>
    private AutomationElement? FindNonMainPioneerWindowElement()
    {
        var mainHandle = _mainWindow is null ? IntPtr.Zero : SafeNativeHandle(_mainWindow);

        foreach (var snapshot in EnumerateVisibleTopLevelWindowsForProcess(_pioneerProcessId))
        {
            if (snapshot.Handle == IntPtr.Zero || snapshot.Handle == mainHandle) continue;

            var element = ResolveNativeHandleToElement(snapshot.Handle);
            if (element is not null) return element;
        }

        return null;
    }

    /// <summary>Converts a native HWND into a FlaUI AutomationElement (AutomationBase.FromHandle) - never throws, returns null for a stale/invalid/no-longer-visible handle.</summary>
    private AutomationElement? ResolveNativeHandleToElement(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return null;

        try
        {
            if (!IsWindowVisible(handle)) return null;
            return GetOrCreateAutomation().FromHandle(handle);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Round 6 (W-T92 follow-up, GOAL brief step 1): raw Win32 enumeration
    /// - EnumWindows + GetWindowThreadProcessId + IsWindowVisible -
    /// deliberately independent of FlaUI/UIA3Automation.GetDesktop() (the
    /// basis of EnumeratePioneerOwnedTopLevelWindows below), which is what
    /// missed the "Report Parameters" popup in Will's build da39140 run:
    /// that popup either never exposed a UIA Name at all, or FlaUI's own
    /// desktop-children snapshot simply hadn't caught up to it yet by the
    /// time the old title match polled it. Never reads a window's title
    /// TEXT - only its LENGTH (GetWindowTextLength, no GetWindowText call
    /// at all) - so nothing here can ever log or leak field content.
    /// </summary>
    private static List<NativeWindowSnapshot> EnumerateVisibleTopLevelWindowsForProcess(int processId)
    {
        var result = new List<NativeWindowSnapshot>();
        if (processId == 0) return result;

        try
        {
            EnumWindows((hWnd, _) =>
            {
                try
                {
                    if (!IsWindowVisible(hWnd)) return true;

                    GetWindowThreadProcessId(hWnd, out var pid);
                    if (pid != (uint)processId) return true;

                    var classNameBuilder = new StringBuilder(256);
                    GetClassName(hWnd, classNameBuilder, classNameBuilder.Capacity);

                    var owner = GetWindow(hWnd, GW_OWNER);
                    var titleLength = GetWindowTextLength(hWnd);

                    var width = 0;
                    var height = 0;
                    if (GetWindowRect(hWnd, out var rect))
                    {
                        width = rect.Right - rect.Left;
                        height = rect.Bottom - rect.Top;
                    }

                    result.Add(new NativeWindowSnapshot(hWnd, classNameBuilder.ToString(), titleLength, width, height, owner));
                }
                catch
                {
                    // Best-effort per-window - a window that can't be inspected is simply skipped.
                }

                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // Best-effort - an empty list here just means the caller's poll tries again.
        }

        return result;
    }

    /// <summary>What TryFindFallbackPreviewWindow found, for RunFinancialReport to react to — see that method's own doc for why "found a new window" and "found a new window that's actually a preview" have to be distinguished (W-T92 review fix, BLOCKING).</summary>
    private enum FallbackPreviewOutcome
    {
        /// <summary>No new Pioneer-owned window since the parameters window was located (or it's still open) - caller falls through to the ordinary "Timed out waiting for the report preview" failure.</summary>
        NotFound,

        /// <summary>A new window appeared and it exposes the same preview affordances FindPreviewWindow itself requires (LooksLikePreviewWindow) - safe to treat as the preview.</summary>
        Preview,

        /// <summary>A new window appeared but does NOT look like a preview (no Print Immediately/Export to PDF affordance) - an unexpected dialog, already logged (class + title length only) and best-effort dismissed via TryCloseWindowSafely. Caller must fail this report with a distinct reason rather than risk treating a random dialog as the preview.</summary>
        UnexpectedWindow
    }

    /// <summary>
    /// Round 4 (W-T92 follow-up, GOAL brief step 4: "If IsPreviewReady
    /// never trips but the Report Parameters window has closed and a new
    /// Pioneer-owned window appeared, treat that new window as the
    /// preview"). Same "new since a known-handles snapshot" idiom as
    /// WaitForNewPioneerWindow (row selection's own new-window confirmation
    /// check) - <paramref name="knownHandlesBeforeParameterEntry"/> is
    /// captured right after the Report Parameters window was located and
    /// foregrounded, before any date keystroke went out, so anything not
    /// in that set (and not the parameters window's own now-closed
    /// handle) counts as new. Never fires while the parameters window is
    /// still open - a window that appeared for some OTHER reason (an
    /// error dialog, say) while the parameters popup is still up is not
    /// the preview.
    ///
    /// BLOCKING review fix: the original version accepted ANY new window
    /// unconditionally and handed it straight to InvokeExportButton — an
    /// error/confirmation dialog would get mislabelled "the preview" and
    /// left open, breaking every report after it in the batch. Now every
    /// new window is checked against LooksLikePreviewWindow (the SAME
    /// affordance check FindPreviewWindow itself requires) before it's
    /// accepted; if MULTIPLE new windows appeared, the one WITH preview
    /// affordances wins. If none of them look like a preview, this logs
    /// the first one (class + title length only - never title text),
    /// best-effort dismisses it (TryCloseWindowSafely - WM_CLOSE first,
    /// Alt+F4 only if it's confirmed foreground), and returns
    /// UnexpectedWindow so RunFinancialReport can fail this one report
    /// cleanly instead of corrupting the rest of the batch.
    /// </summary>
    private (FallbackPreviewOutcome Outcome, AutomationElement? Window) TryFindFallbackPreviewWindow(
        AutomationElement reportParametersWindow, HashSet<IntPtr> knownHandlesBeforeParameterEntry, Action<string> log)
    {
        var parametersHandle = SafeNativeHandle(reportParametersWindow);
        var current = EnumeratePioneerOwnedTopLevelWindows();

        if (current.Any(w => w.Candidate.Handle == parametersHandle))
        {
            log("    fallback check: 'Report Parameters' window is still open - not treating any window as the preview.");
            return (FallbackPreviewOutcome.NotFound, null);
        }

        var newWindows = current
            .Where(w => w.Candidate.Handle != IntPtr.Zero
                        && w.Candidate.Handle != parametersHandle
                        && !knownHandlesBeforeParameterEntry.Contains(w.Candidate.Handle))
            .ToList();

        if (newWindows.Count == 0)
        {
            log("    fallback check: 'Report Parameters' window closed but no new Pioneer window was found.");
            return (FallbackPreviewOutcome.NotFound, null);
        }

        foreach (var (window, candidate) in newWindows)
        {
            if (!LooksLikePreviewWindow(window)) continue;

            log($"    fallback check: 'Report Parameters' window closed and a new Pioneer window with preview affordances appeared - treating it as the preview (path=fallback-new-window). class='{SafeClassName(window)}' title_len={candidate.Title.Length}");
            return (FallbackPreviewOutcome.Preview, window);
        }

        var (unexpectedWindow, unexpectedCandidate) = newWindows[0];
        log($"    fallback check: 'Report Parameters' window closed but the new Pioneer window has no preview affordances - treating it as unexpected, not the preview. class='{SafeClassName(unexpectedWindow)}' title_len={unexpectedCandidate.Title.Length}");
        TryCloseWindowSafely(unexpectedCandidate.Handle, log, "the unexpected window");

        return (FallbackPreviewOutcome.UnexpectedWindow, null);
    }

    // --- Strategy 2a: UIA deep search inside FinancialReportsWorkArea ---

    /// <summary>
    /// GOAL brief fix 2a: unlimited-depth RawViewWalker search scoped to
    /// the FinancialReportsWorkArea pane (capped at MaxRowSearchNodes),
    /// matching DataItem/ListItem/Custom/Edit/Text descendants by Name OR
    /// ValuePattern value OR LegacyIAccessible name/value — exact match
    /// only (ReportRowTextMatcher), never a prefix, so a row like
    /// "Inventory Valuation" can never match "Inventory Valuation (With
    /// Last Supplier)". On a match: ScrollIntoView if supported, then
    /// double-click its bounding-rectangle centre.
    /// </summary>
    private bool TryDeepUiaRowSelect(string rowText, Action<string> log)
    {
        log($"    strategy 1/3 (UIA deep search in '{FinancialReportsWorkAreaAutomationId}') for '{rowText}'...");
        _lastChooserScan = ChooserScanStats.None;

        var workArea = FindDescendantByAutomationId(_mainWindow!, FinancialReportsWorkAreaAutomationId);
        if (workArea is null)
        {
            log($"    '{FinancialReportsWorkAreaAutomationId}' pane not found.");
            return false;
        }

        var match = DeepFindRowElement(workArea, rowText);
        if (match is null)
        {
            var scan = _lastChooserScan;
            log($"    no matching row element found in the deep UIA search ({scan.ElementsVisited} element(s) searched, {scan.RowLikeElements} row-like).");
            return false;
        }

        try
        {
            if (match.Patterns.ScrollItem.IsSupported)
            {
                match.Patterns.ScrollItem.Pattern.ScrollIntoView();
            }
        }
        catch
        {
            // Best-effort - a row already fully on-screen doesn't need this.
        }

        // Select the row by name through UIA first (no keys, no scrolling); the
        // double-click below is what opens it (Will: each report has to be
        // double clicked to open the next window).
        try
        {
            if (match.Patterns.SelectionItem.IsSupported)
            {
                match.Patterns.SelectionItem.Pattern.Select();
                log("    [UIA deep search] row selected by name.");
            }
        }
        catch
        {
            // Best-effort - not every grid row supports selection by pattern.
        }

        Thread.Sleep(PollInterval);
        return TryDoubleClickElement(match, log, "UIA deep search");
    }

    private static AutomationElement? FindDescendantByAutomationId(AutomationElement root, string automationId)
    {
        try
        {
            return root.FindFirstDescendant(cf => cf.ByAutomationId(automationId));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>What the last row search saw (counts and catalog report names only); read by the not-found log line.</summary>
    private ChooserScanStats _lastChooserScan = ChooserScanStats.None;

    /// <summary>DFS via RawViewWalker (unbounded control-view depth — WinForms/third-party grids commonly hide rows from the CONTROL view), capped at MaxRowSearchNodes so a huge/broken tree can't hang the row-selection step. Records what it saw in <see cref="_lastChooserScan"/>.</summary>
    private AutomationElement? DeepFindRowElement(AutomationElement root, string rowText)
    {
        if (string.IsNullOrWhiteSpace(rowText)) return null;

        ITreeWalker walker;
        try
        {
            walker = GetOrCreateAutomation().TreeWalkerFactory.GetRawViewWalker();
        }
        catch
        {
            return null;
        }

        var visited = 0;
        var rowLike = 0;
        var known = new List<string>();
        var stack = new Stack<AutomationElement>();
        stack.Push(root);
        AutomationElement? found = null;

        while (stack.Count > 0 && visited < MaxRowSearchNodes)
        {
            var current = stack.Pop();
            visited++;

            if (!ReferenceEquals(current, root))
            {
                var texts = TryReadRowTexts(current);
                if (texts is not null)
                {
                    rowLike++;
                    foreach (var text in texts)
                    {
                        if (ReportChooserSelection.IsKnownReportName(text) && !known.Contains(ReportRowTextMatcher.Normalize(text), StringComparer.OrdinalIgnoreCase))
                        {
                            known.Add(ReportRowTextMatcher.Normalize(text));
                        }
                    }

                    if (ReportChooserSelection.AnyTextMatches(texts, rowText))
                    {
                        found = current;
                        break;
                    }
                }
            }

            try
            {
                var child = walker.GetFirstChild(current);
                while (child is not null && visited < MaxRowSearchNodes)
                {
                    stack.Push(child);
                    child = walker.GetNextSibling(child);
                }
            }
            catch
            {
                // Best-effort - a subtree that can't be walked is simply skipped.
            }
        }

        _lastChooserScan = new ChooserScanStats(true, visited, rowLike, known, found is null && visited >= MaxRowSearchNodes);
        return found;
    }

    /// <summary>
    /// Every readable text of a row-like element (Name, Value pattern, and the
    /// MSAA name and value separately): a grid cell's Name is often generic and
    /// its real text only in the Value, so no single text may end the check.
    /// Null when the element is not a row-like control type at all.
    /// </summary>
    private static List<string?>? TryReadRowTexts(AutomationElement element)
    {
        ControlType controlType;
        try { controlType = element.ControlType; } catch { return null; }
        if (!RowSearchControlTypes.Contains(controlType)) return null;

        var texts = new List<string?>(4);
        if (TryGetName(element, out var name)) texts.Add(name);
        if (TryGetValuePatternValue(element, out var value)) texts.Add(value);
        TryGetLegacyIAccessibleTexts(element, texts);
        return texts;
    }

    private static bool TryGetName(AutomationElement element, out string? name)
    {
        try
        {
            name = element.Name;
            return !string.IsNullOrEmpty(name);
        }
        catch
        {
            name = null;
            return false;
        }
    }

    private static bool TryGetValuePatternValue(AutomationElement element, out string? value)
    {
        try
        {
            if (element.Patterns.Value.IsSupported)
            {
                value = element.Patterns.Value.Pattern.Value.ValueOrDefault;
                return !string.IsNullOrEmpty(value);
            }
        }
        catch
        {
            // fall through
        }

        value = null;
        return false;
    }

    /// <summary>
    /// UNVERIFIED assumption (same risk posture as this file's own header
    /// doc): FlaUI's ILegacyIAccessiblePattern exposes Name/Value as
    /// AutomationProperty&lt;string&gt; (read via .ValueOrDefault, the same
    /// pattern this file already uses for SelectionItem.IsSelected) —
    /// confirmed present as pattern members in the referenced FlaUI.Core
    /// 4.0.0 package's own metadata, but not build/run-verified on this
    /// Mac (no dotnet/Windows here). If the exact property shape differs,
    /// this degrades to "always returns false" (caught below), which
    /// falls through to the next row-selection strategy rather than
    /// crashing the report.
    /// </summary>
    private static bool TryGetLegacyIAccessibleNameOrValue(AutomationElement element, out string? text)
    {
        try
        {
            if (element.Patterns.LegacyIAccessible.IsSupported)
            {
                var pattern = element.Patterns.LegacyIAccessible.Pattern;

                var name = SafeLegacyIAccessibleValue(() => pattern.Name.ValueOrDefault);
                if (!string.IsNullOrEmpty(name))
                {
                    text = name;
                    return true;
                }

                var value = SafeLegacyIAccessibleValue(() => pattern.Value.ValueOrDefault);
                if (!string.IsNullOrEmpty(value))
                {
                    text = value;
                    return true;
                }
            }
        }
        catch
        {
            // fall through
        }

        text = null;
        return false;
    }

    /// <summary>Adds the MSAA name AND value (both, not the first non-empty) to <paramref name="texts"/>.</summary>
    private static void TryGetLegacyIAccessibleTexts(AutomationElement element, List<string?> texts)
    {
        try
        {
            if (!element.Patterns.LegacyIAccessible.IsSupported) return;
            var pattern = element.Patterns.LegacyIAccessible.Pattern;
            var name = SafeLegacyIAccessibleValue(() => pattern.Name.ValueOrDefault);
            if (!string.IsNullOrEmpty(name)) texts.Add(name);
            var value = SafeLegacyIAccessibleValue(() => pattern.Value.ValueOrDefault);
            if (!string.IsNullOrEmpty(value)) texts.Add(value);
        }
        catch
        {
            // best-effort
        }
    }

    private static string? SafeLegacyIAccessibleValue(Func<string?> read)
    {
        try { return read(); }
        catch { return null; }
    }

    // --- Strategy 2b: grid keyboard navigation ---

    /// <summary>
    /// Strategy 2b (W-T97): type-to-search. Click once inside the grid to
    /// focus it, then the ReportChooserSelection key plan: Ctrl+Home and the
    /// whole report name typed so an incremental search lands on it. The
    /// selected / focused row is then read back and must be EXACTLY the
    /// requested report before Enter is sent. There is NO arrow-key stepping
    /// (Will saw the old Down-by-Down loop scroll past the report): if the
    /// read-back is not the report, this strategy stops with a log line and
    /// the next strategy (OCR) gets its turn. Enter is confirmed by a new
    /// Pioneer window, with a direct double-click on the verified row as the
    /// fallback (round 6: title-agnostic, see WaitForNewPioneerWindow).
    /// </summary>
    private bool TryGridKeyboardRowSelect(string rowText, IReadOnlyCollection<IntPtr> baselineHandles, Action<string> log, CancellationToken ct)
    {
        log($"    strategy 2/3 (type-to-search, no arrow keys) for '{rowText}'...");

        var workArea = FindDescendantByAutomationId(_mainWindow!, FinancialReportsWorkAreaAutomationId);
        if (workArea is null)
        {
            log($"    '{FinancialReportsWorkAreaAutomationId}' pane not found.");
            return false;
        }

        Rectangle workAreaRect;
        try { workAreaRect = workArea.BoundingRectangle; }
        catch { log("    could not read the work area's bounding rectangle."); return false; }

        if (workAreaRect.Width <= 0 || workAreaRect.Height <= 0)
        {
            log("    work area has no usable bounding rectangle.");
            return false;
        }

        var focusPoint = new Point(
            workAreaRect.X + (int)(workAreaRect.Width * 0.4),
            workAreaRect.Y + FirstDataRowOffsetFromWorkAreaTop);

        if (!TryClickPoint(focusPoint, log, "type-to-search")) return false;

        var plan = ReportChooserSelection.BuildTypeToSearchKeys(rowText);
        foreach (var step in plan)
        {
            ct.ThrowIfCancellationRequested();
            if (!EnsurePioneerForeground(log)) return false;

            switch (step.Key)
            {
                case ChooserKey.CtrlHome:
                    try { Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.HOME); }
                    catch { log("    Ctrl+Home could not be sent."); return false; }
                    Thread.Sleep(PollInterval);
                    break;

                case ChooserKey.TypeName:
                    if (!NativeInput.TypeKeystrokes(step.Text ?? string.Empty, (int)NativeInput.KeystrokeCharDelay.TotalMilliseconds, f => log($"    type-to-search: {f}")))
                    {
                        log("    the report name could not be typed.");
                        return false;
                    }

                    Thread.Sleep(PollInterval * 2);
                    var readback = ReportChooserSelection.Decide(CollectSelectedOrFocusedRowTexts(workArea), rowText);
                    if (readback != ChooserReadback.ExactMatch)
                    {
                        log(readback == ChooserReadback.OtherRow
                            ? "    type-to-search: a different row is selected - not pressing Enter."
                            : "    type-to-search: the selected row could not be read back - not pressing Enter.");
                        return false;
                    }

                    log("    type-to-search: the selected row reads back as the report.");
                    break;

                case ChooserKey.Enter:
                    try { Keyboard.Type(VirtualKeyShort.RETURN); }
                    catch { return false; }
                    break;
            }
        }

        if (WaitForNewPioneerWindow(baselineHandles, GridKeyboardEnterConfirmationTimeout, log, ct) is not null)
        {
            return true;
        }

        log("    no new Pioneer window appeared after Enter - falling back to a direct double-click on the verified row.");

        var focusedElement = SafeFocusedElement();
        return focusedElement is not null && TryDoubleClickElement(focusedElement, log, "type-to-search fallback");
    }

    /// <summary>Every readable text of the selected row (SelectionPattern) and of the focused element: Name, Value and MSAA name/value, so a cell with a generic Name still reads back by its Value.</summary>
    private List<string?> CollectSelectedOrFocusedRowTexts(AutomationElement workArea)
    {
        var texts = new List<string?>();
        try
        {
            if (workArea.Patterns.Selection.IsSupported)
            {
                var selection = workArea.Patterns.Selection.Pattern.Selection.ValueOrDefault;
                if (selection is { Length: > 0 })
                {
                    if (TryGetName(selection[0], out var selectedName)) texts.Add(selectedName);
                    if (TryGetValuePatternValue(selection[0], out var selectedValue)) texts.Add(selectedValue);
                    TryGetLegacyIAccessibleTexts(selection[0], texts);
                }
            }
        }
        catch
        {
            // fall through to the focused-element texts below
        }

        var focused = SafeFocusedElement();
        if (focused is not null)
        {
            if (TryGetName(focused, out var focusedName)) texts.Add(focusedName);
            if (TryGetValuePatternValue(focused, out var focusedValue)) texts.Add(focusedValue);
            TryGetLegacyIAccessibleTexts(focused, texts);
        }

        return texts;
    }

    private AutomationElement? SafeFocusedElement()
    {
        try { return GetOrCreateAutomation().FocusedElement(); }
        catch { return null; }
    }

    // --- Strategy 2c: OCR ---

    /// <summary>
    /// GOAL brief fix 2c: captures the FinancialReportsWorkArea pane via
    /// the SAME OCR engine the Verify-mode capture path already uses
    /// (Ocr/EscriptImageCapture.CaptureRegion + IOcrEngine — no new OCR
    /// dependency), then hands the recognized Words to the pure
    /// ReportGridOcrMatcher (Reports/ReportGridOcr.cs) to find the exact
    /// "Report Name" column line, and double-clicks its centre.
    ///
    /// Review fix (PR #11 blocker): the work-area rect is re-read AFTER
    /// RecognizeAsync's await returns and compared (WorkAreaStability) to
    /// the rect captured before it — if Pioneer's window moved/resized
    /// meanwhile, the pre-await rect is stale (still Pioneer-owned, so
    /// IsPointOwnedByPioneer alone wouldn't catch it, but a different
    /// row/pane could be under that offset now). One retry (fresh
    /// capture+OCR) is allowed; a second mismatch aborts the strategy
    /// rather than clicking on a guess. The matched OCR point is also
    /// scaled from the captured BITMAP's pixel space into the CURRENT
    /// rect's coordinate space (OcrCaptureScale — a no-op 1.0/1.0 scale
    /// in the ordinary case, see that class's doc) and verified to fall
    /// inside the current rect before the click.
    /// </summary>
    private async Task<bool> TryOcrRowSelect(string rowText, Action<string> log, CancellationToken ct)
    {
        log($"    strategy 3/3 (OCR) for '{rowText}'...");

        var workArea = FindDescendantByAutomationId(_mainWindow!, FinancialReportsWorkAreaAutomationId);
        if (workArea is null)
        {
            log($"    '{FinancialReportsWorkAreaAutomationId}' pane not found.");
            return false;
        }

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            Rectangle captureRect;
            try { captureRect = workArea.BoundingRectangle; }
            catch { log("    could not read the work area's bounding rectangle for OCR capture."); return false; }

            if (captureRect.Width <= 0 || captureRect.Height <= 0)
            {
                log("    work area has no usable bounding rectangle for OCR capture.");
                return false;
            }

            OcrTextResult ocrResult;
            int bitmapWidth;
            int bitmapHeight;
            try
            {
                using var bitmap = EscriptImageCapture.CaptureRegion(captureRect);
                bitmapWidth = bitmap.Width;
                bitmapHeight = bitmap.Height;
                ocrResult = await _ocrEngine.RecognizeAsync(bitmap, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                log($"    OCR capture/recognition failed: {ReportsLogUpload.Msg(ex)}");
                return false;
            }

            Rectangle currentRect;
            try { currentRect = workArea.BoundingRectangle; }
            catch { log("    could not re-read the work area's bounding rectangle after OCR."); return false; }

            if (WorkAreaStability.HasMoved(
                    captureRect.X, captureRect.Y, captureRect.Width, captureRect.Height,
                    currentRect.X, currentRect.Y, currentRect.Width, currentRect.Height))
            {
                if (attempt == 1)
                {
                    log("    work area moved during OCR - retrying once.");
                    continue;
                }

                log("    work area moved during OCR again on the retry - aborting the OCR strategy rather than clicking a stale offset.");
                return false;
            }

            var match = ReportGridOcrMatcher.FindReportNameLine(ocrResult.Words, rowText);
            if (match is null)
            {
                log($"    OCR did not find an exact 'Report Name' column match for '{rowText}'.");
                return false;
            }

            var (scaleX, scaleY) = OcrCaptureScale.ComputeScale(currentRect.Width, currentRect.Height, bitmapWidth, bitmapHeight);
            var (screenX, screenY) = OcrCaptureScale.ToScreenPoint(match.Value.CenterX, match.Value.CenterY, scaleX, scaleY, currentRect.X, currentRect.Y);
            var screenCenter = new Point((int)Math.Round(screenX), (int)Math.Round(screenY));

            if (!currentRect.Contains(screenCenter))
            {
                log("    matched OCR point fell outside the current work area rectangle - aborting rather than risk a wrong click.");
                return false;
            }

            return TryDoubleClickPoint(screenCenter, log, "OCR");
        }

        return false;
    }

    /// <summary>Synchronous wrapper for ReportRowSelectionSequencer's Func&lt;string, bool&gt; strategy slot - same "this file already blocks on async work from a sync helper" idiom used throughout this class.</summary>
    private bool TryOcrRowSelectSync(string rowText, Action<string> log, CancellationToken ct) =>
        TryOcrRowSelect(rowText, log, ct).GetAwaiter().GetResult();

    // --- Shared click helpers ---

    /// <summary>Double-clicks an element's bounding-rectangle centre — same foreground/click-point safety guards as TryActivateRibbonElement's single click (review fix precedent: re-check EnsurePioneerForeground AND independently confirm the window physically at the click point is Pioneer's, immediately before the click).</summary>
    private bool TryDoubleClickElement(AutomationElement element, Action<string> log, string strategyLabel)
    {
        Rectangle rect;
        try { rect = element.BoundingRectangle; }
        catch { log($"    [{strategyLabel}] could not read the element's bounding rectangle."); return false; }

        if (rect.Width <= 0 || rect.Height <= 0)
        {
            log($"    [{strategyLabel}] element has no usable bounding rectangle.");
            return false;
        }

        var center = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
        return TryDoubleClickPoint(center, log, strategyLabel);
    }

    /// <summary>Never double-clicks if the foreground window isn't Pioneer's, or if the window physically at the click point isn't Pioneer's (GOAL brief fix 2: "Never double-click if the foreground window is not Pioneer's").</summary>
    private bool TryDoubleClickPoint(Point point, Action<string> log, string strategyLabel)
    {
        if (!EnsurePioneerForeground(log))
        {
            log($"    [{strategyLabel}] skipping double-click - Pioneer lost focus");
            return false;
        }

        if (!IsPointOwnedByPioneer(point))
        {
            log($"    [{strategyLabel}] skipping double-click - the window at the click point is not Pioneer's");
            return false;
        }

        try
        {
            Mouse.LeftDoubleClick(point);
            log($"    [{strategyLabel}] double-clicked at ({point.X}, {point.Y})");
            return true;
        }
        catch (Exception ex)
        {
            log($"    [{strategyLabel}] double-click failed: {ReportsLogUpload.Msg(ex)}");
            return false;
        }
    }

    /// <summary>Single click, same foreground/click-point safety guards as TryDoubleClickPoint - used only to focus the grid before keyboard navigation (strategy 2b), never to activate a row by itself.</summary>
    private bool TryClickPoint(Point point, Action<string> log, string strategyLabel)
    {
        if (!EnsurePioneerForeground(log))
        {
            log($"    [{strategyLabel}] skipping click - Pioneer lost focus");
            return false;
        }

        if (!IsPointOwnedByPioneer(point))
        {
            log($"    [{strategyLabel}] skipping click - the window at the click point is not Pioneer's");
            return false;
        }

        try
        {
            Mouse.LeftClick(point);
            return true;
        }
        catch (Exception ex)
        {
            log($"    [{strategyLabel}] click failed: {ReportsLogUpload.Msg(ex)}");
            return false;
        }
    }

    // --- Row-selection diagnostic dump (GOAL brief fix 2: RAW view, depth 8) ---

    /// <summary>
    /// Extends the diagnostic-dump idea from WriteUiaDiagnosticDump to
    /// this step specifically: walks the RAW UIA view (not the depth-3
    /// CONTROL view the general dump uses) under FinancialReportsWorkArea
    /// to depth MaxRowDiagnosticDumpDepth, so a row-selection failure's
    /// log shows the grid's real structure — control types, class names,
    /// and which patterns each element actually supports. Names are
    /// redacted per ReportRowNameRedaction (catalog row name / column
    /// header allowlist), NOT UiaNameRedaction's control-type allowlist —
    /// see that class's own doc for why this dump needs a different rule.
    /// </summary>
    private void WriteRowSelectionDiagnosticDump(string rowText, Action<string> log)
    {
        try
        {
            log($"--- UIA diagnostic dump (report row '{rowText}') ---");

            if (_mainWindow is null)
            {
                log("Diagnostics: no main window reference to dump.");
                log("--- end diagnostic dump ---");
                return;
            }

            var workArea = FindDescendantByAutomationId(_mainWindow, FinancialReportsWorkAreaAutomationId);
            if (workArea is null)
            {
                log($"Diagnostics: '{FinancialReportsWorkAreaAutomationId}' pane not found - falling back to the general navigation dump.");
                WriteUiaDiagnosticDump($"report row '{rowText}'", log);
                return;
            }

            var snapshots = CaptureRawViewSnapshots(workArea, MaxRowDiagnosticDumpDepth);
            foreach (var line in UiaDumpFormatter.FormatElementDump(snapshots, MaxDiagnosticDumpLines, e => ReportRowNameRedaction.RedactIfNeeded(e.Name)))
            {
                log(line);
            }

            log("--- end diagnostic dump ---");
        }
        catch (Exception ex)
        {
            log($"Diagnostics: row selection dump failed - {ReportsLogUpload.Msg(ex)}");
        }
    }

    private List<UiaElementSnapshot> CaptureRawViewSnapshots(AutomationElement root, int maxDepth)
    {
        var result = new List<UiaElementSnapshot>();

        ITreeWalker walker;
        try { walker = GetOrCreateAutomation().TreeWalkerFactory.GetRawViewWalker(); }
        catch { return result; }

        CaptureRawViewRecursive(walker, root, 1, maxDepth, result);
        return result;
    }

    private static void CaptureRawViewRecursive(ITreeWalker walker, AutomationElement element, int depth, int maxDepth, List<UiaElementSnapshot> result)
    {
        if (depth > maxDepth) return;
        if (result.Count >= MaxRowDiagnosticDumpNodes) return;

        AutomationElement? child;
        try { child = walker.GetFirstChild(element); }
        catch { return; }

        while (child is not null)
        {
            if (result.Count >= MaxRowDiagnosticDumpNodes) return;

            var name = SafeName(child);
            if (!string.IsNullOrEmpty(name))
            {
                string controlType;
                try { controlType = child.ControlType.ToString(); } catch { controlType = "<unknown>"; }

                string automationId;
                try { automationId = child.AutomationId ?? string.Empty; } catch { automationId = string.Empty; }

                var className = SafeClassName(child);
                var patterns = SafeSupportedPatternsSummary(child);

                result.Add(new UiaElementSnapshot(controlType, name, automationId, className, depth, patterns));
            }

            CaptureRawViewRecursive(walker, child, depth + 1, maxDepth, result);

            try { child = walker.GetNextSibling(child); }
            catch { child = null; }
        }
    }

    private static string SafeSupportedPatternsSummary(AutomationElement element)
    {
        var supported = new List<string>();
        TryAddSupportedPattern(() => element.Patterns.Invoke.IsSupported, "Invoke", supported);
        TryAddSupportedPattern(() => element.Patterns.SelectionItem.IsSupported, "SelectionItem", supported);
        TryAddSupportedPattern(() => element.Patterns.Selection.IsSupported, "Selection", supported);
        TryAddSupportedPattern(() => element.Patterns.ScrollItem.IsSupported, "ScrollItem", supported);
        TryAddSupportedPattern(() => element.Patterns.Value.IsSupported, "Value", supported);
        TryAddSupportedPattern(() => element.Patterns.LegacyIAccessible.IsSupported, "LegacyIAccessible", supported);
        TryAddSupportedPattern(() => element.Patterns.ExpandCollapse.IsSupported, "ExpandCollapse", supported);
        return string.Join(",", supported);
    }

    private static void TryAddSupportedPattern(Func<bool> check, string name, List<string> supported)
    {
        try { if (check()) supported.Add(name); }
        catch { /* pattern probe best-effort */ }
    }

    // ------------------------------------------------------------------
    // DIAGNOSTICS (GOAL brief step 1 - "make the next run self-diagnosing")
    // ------------------------------------------------------------------

    /// <summary>
    /// Writes a compact, capped UIA dump into the run log via
    /// <paramref name="log"/> (ReportsCoordinator wires this to BOTH
    /// ReportsLog.Append and the run-&lt;timestamp&gt;.log - see
    /// ReportsCoordinator.RunAsync) whenever a navigation/lookup step
    /// fails: the main window's own identity, its descendants to depth 3,
    /// and every top-level window owned by Pioneer's process. PHI-safe by
    /// construction - see UiaDumpFormatter's class doc; never logs a
    /// field VALUE, only control names/types/ids. Best-effort: a failure
    /// while building the dump itself is logged and swallowed rather than
    /// turning a report failure into an unhandled exception.
    /// </summary>
    private void WriteUiaDiagnosticDump(string context, Action<string> log)
    {
        try
        {
            log($"--- UIA diagnostic dump ({context}) ---");

            if (_mainWindow is null)
            {
                log("Diagnostics: no main window reference to dump.");
                return;
            }

            var mainName = SafeName(_mainWindow);
            var mainClass = SafeClassName(_mainWindow);
            var mainHandle = SafeNativeHandle(_mainWindow);
            log(UiaDumpFormatter.FormatMainWindowHeader(mainName, mainClass, _pioneerProcessId, mainHandle));

            var snapshots = CaptureDescendantSnapshots(_mainWindow, MaxDiagnosticDumpDepth);
            foreach (var line in UiaDumpFormatter.FormatElementDump(snapshots, MaxDiagnosticDumpLines))
            {
                log(line);
            }

            var topLevel = EnumeratePioneerOwnedTopLevelWindows()
                .Select(w => new TopLevelWindowSnapshot(w.Candidate.Title, SafeClassName(w.Window)))
                .ToList();
            log("Top-level Pioneer-owned windows:");
            foreach (var line in UiaDumpFormatter.FormatTopLevelWindowList(topLevel))
            {
                log(line);
            }

            log("--- end diagnostic dump ---");
        }
        catch (Exception ex)
        {
            log($"Diagnostics: dump failed - {ReportsLogUpload.Msg(ex)}");
        }
    }

    private static List<UiaElementSnapshot> CaptureDescendantSnapshots(AutomationElement root, int maxDepth)
    {
        var result = new List<UiaElementSnapshot>();
        CaptureDescendantsRecursive(root, 1, maxDepth, result);
        return result;
    }

    /// <summary>Skips empty-name elements from the RESULT (GOAL brief: "skip empty-name elements") but still recurses into their children - a nameless container can still hold named descendants. Caps total captured elements well above MaxDiagnosticDumpLines so a huge tree can't make this best-effort walk itself slow, while still leaving UiaDumpFormatter the final say on how many lines are actually written.</summary>
    private static void CaptureDescendantsRecursive(AutomationElement element, int depth, int maxDepth, List<UiaElementSnapshot> result)
    {
        if (depth > maxDepth) return;
        if (result.Count >= MaxDiagnosticDumpLines * 2) return;

        AutomationElement[] children;
        try { children = element.FindAllChildren(); }
        catch { return; }

        foreach (var child in children)
        {
            if (result.Count >= MaxDiagnosticDumpLines * 2) return;

            var name = SafeName(child);
            if (!string.IsNullOrEmpty(name))
            {
                string controlType;
                try { controlType = child.ControlType.ToString(); } catch { controlType = "<unknown>"; }

                string automationId;
                try { automationId = child.AutomationId ?? string.Empty; } catch { automationId = string.Empty; }

                var className = SafeClassName(child);

                result.Add(new UiaElementSnapshot(controlType, name, automationId, className, depth));
            }

            CaptureDescendantsRecursive(child, depth + 1, maxDepth, result);
        }
    }

    private static string SafeName(AutomationElement element)
    {
        try { return element.Name ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static string SafeClassName(AutomationElement element)
    {
        try { return element.ClassName ?? string.Empty; }
        catch { return string.Empty; }
    }

    private bool InvokeSearchOrF12(Action<string> log)
    {
        var searchButton = FindDescendantByName(_mainWindow!, "Search");
        if (searchButton is not null && SelectOrInvoke(searchButton)) return true;

        log("Search button not found by name - falling back to F12 key.");
        try
        {
            Keyboard.Type(VirtualKeyShort.F12);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// <paramref name="searchRoot"/> is the actual window that owns the
    /// export control — the PDF export button lives on the report
    /// PREVIEW window's own toolbar (a separate top-level window from
    /// Pioneer's main ribbon window - see FindPreviewWindow), while the
    /// Excel export command lives inside the Payments screen hosted on
    /// _mainWindow itself. Passed explicitly rather than assumed, so this
    /// method never accidentally searches (or clicks into) the wrong
    /// window.
    /// </summary>
    /// <summary>Snapshots every visible top-level handle; a window not in it later "appeared after" this moment.</summary>
    private bool CaptureExportBaseline(Action<string> L, string moment)
    {
        try
        {
            _exportInvokeTask = null;
            _exportNeverTargets = ExcludedSaveAsHandles();
            _exportMainHandle = _mainWindow is null ? IntPtr.Zero : SafeNativeHandle(_mainWindow);

            var snapshot = CaptureSaveAsSnapshot();
            _exportBaselineHandles = snapshot.VisibleTopLevelHandles();
            _exportBaselinePioneerHandles = snapshot.VisibleHandles();
            L($"{_exportBaselineHandles.Count} top-level windows visible before {moment}.");
            L($"Pioneer before {moment}: {snapshot.PioneerOwned.Count} owned window(s) missing from the desktop list, {snapshot.PioneerChildren.Count(c => c.IsVisible)} visible child windows.");
            return true;
        }
        catch
        {
            ClearExportBaseline();
            return false;
        }
    }

    private void ClearExportBaseline()
    {
        _exportBaselineHandles = null;
        _exportBaselinePioneerHandles = null;
    }

    private bool InvokeExportButton(AutomationElement searchRoot, string primaryName, string toolTipContains, Action<string> log)
    {
        var ok = false;
        try
        {
            ok = InvokeExportButtonCore(searchRoot, primaryName, toolTipContains, log);
            return ok;
        }
        finally
        {
            // The baseline is only meaningful for the Save As step that follows a successful click.
            if (!ok) ClearExportBaseline();
        }
    }

    private bool InvokeExportButtonCore(AutomationElement searchRoot, string primaryName, string toolTipContains, Action<string> log)
    {
        // Round 8: never a plain SelectOrInvoke here - Invoke on an export
        // button blocks until the Save As dialog it opens is closed, which
        // hung the run silently at "Exporting to PDF..." with the dialog up.
        void L(string message) => log(SaveAsCandidateLog.Prefix + message);

        // Snapshot BEFORE the click: SaveAsAndVerify treats any window that is not in
        // here as "appeared after the export click" (the Save As dialog).
        // No snapshot, no click: without it a new dialog cannot be told from an old window.
        if (!CaptureExportBaseline(L, "the export click"))
        {
            log("Export NOT clicked - the pre-click window snapshot could not be taken.");
            return false;
        }

        var attempted = false;

        var button = FindDescendantByName(searchRoot, primaryName);
        if (button is not null)
        {
            if (InvokeWithoutBlocking(button, $"export button '{primaryName}'", L, exportClick: true)) return true;
            attempted = true;
        }

        // Fallback: some toolbar buttons expose only an icon Name with the
        // real label as a ToolTip (see GOAL brief: "the PDF button's
        // tooltip is 'Export to PDF'") - walk descendants looking for one
        // whose HelpText/Name contains the expected substring.
        try
        {
            var descendants = searchRoot.FindAllDescendants();
            foreach (var candidate in descendants)
            {
                string? name;
                try { name = candidate.Name; } catch { continue; }
                if (!string.IsNullOrEmpty(name) && name.Contains(toolTipContains, StringComparison.OrdinalIgnoreCase))
                {
                    // Never a second click once one was attempted: the first
                    // invoke may have thrown AFTER the dialog opened.
                    if (attempted && FindSaveAsDialog(CaptureSaveAsSnapshot()).Candidates > 0)
                    {
                        L("Save As dialog is already open after the first export attempt - not clicking another export control.");
                        return true;
                    }

                    if (InvokeWithoutBlocking(candidate, $"export control matching '{toolTipContains}'", L, exportClick: true)) return true;
                    attempted = true;
                }
            }
        }
        catch
        {
            // fall through to false below
        }

        log($"Could not find export control '{primaryName}'.");
        return false;
    }

    // ------------------------------------------------------------------
    // DATE PARAMETERS
    // ------------------------------------------------------------------

    /// <summary>
    /// Round 4 rewrite (W-T92 round 4 — Will's build-67a1566 report,
    /// verbatim: "it's making it to the report parameters screen, then it
    /// does something, then it starts scrolling through the months in the
    /// initial date window, probably pushing the down arrow. You need to
    /// use tab to get between fields"). Purely keyboard, macro-style,
    /// replayed against the SPECIFIC "Report Parameters" window
    /// <paramref name="parametersWindow"/> — see ReplayReportParameterKeyPlan
    /// and the pure Reports/ReportParameterKeys.cs plan builder it replays.
    /// </summary>
    private bool SetReportParameters(ReportRunItem item, AutomationElement parametersWindow, Action<string> log)
    {
        if (item.Entry.ParameterKind == ReportParameterKind.PaymentsSearch)
        {
            // Payments never reaches here - RunFinancialReport is never
            // called for a PaymentsSearch entry (ReportsCoordinator routes
            // it to RunPaymentsExport instead).
            return false;
        }

        var plan = ReportParameterKeyPlan.Build(item.Entry, item.Begin, item.End);
        return ReplayReportParameterKeyPlan(plan, parametersWindow, log);
    }

    /// <summary>
    /// Sends one ReportParameterKeyPlan (Reports/ReportParameterKeys.cs)
    /// keystroke-for-keystroke against <paramref name="parametersWindow"/>
    /// — never a UIA field lookup, never a click. Same per-key
    /// foreground-check convention as TryKeyboardKeyTipsNavigate:
    /// re-verify foreground == THIS SPECIFIC window (EnsureWindowForeground,
    /// not just "owned by Pioneer's process") immediately before every key,
    /// aborting rather than risk a keystroke landing on the wrong window. A
    /// small settle (KeyEntrySettleDelay) follows every key/action.
    ///
    /// Round 4 rewrite (W-T92 round 4 — see SetReportParameters' doc for
    /// Will's exact report). Rounds 3-5 assumed the popup's Begin/Date
    /// field is already focused the instant it opens and tried to force
    /// that assumption true with a click - that click (on whatever
    /// happened to have OS focus) is exactly what could land on a
    /// calendar-picker button or some other control and start "scrolling
    /// through months". This version never clicks and never calls
    /// SelectAll/Ctrl+V on the default path at all - it just sends each
    /// report's own LeadingTabs first (from ReportCatalogEntry, taken
    /// verbatim from Will's own working Macro Express recordings -
    /// Reports/recipes/README-macro-strings.txt), then types the date text
    /// itself. After each date, the focused field's value is read back via
    /// ValuePattern; a mismatch gets exactly ONE retry using the OLD
    /// clipboard-paste path (Ctrl+A, Ctrl+V - ClipboardHelper.TrySetText,
    /// retrying/STA-marshaled) on the SAME field, and a second mismatch
    /// aborts the whole plan without ever sending F12 - never run a report
    /// against a wrong date. Belt-and-braces: before the very first key of
    /// the plan, this still just LOGS whether NumLock is off
    /// (GetKeyState(VK_NUMLOCK)) - never toggled, since silently flipping a
    /// pharmacist's NumLock state would be its own surprise.
    ///
    /// Round 5 rewrite (W-T92, Will verbatim: "I have described the
    /// problem to you in immaculate detail and have given you even the
    /// exact keystrokes that are needed through the original macro file I
    /// sent you. Fucking figure it out."). Round 4's date text was bare
    /// "MMddyyyy" digits sent as KEYEVENTF_UNICODE packets - neither
    /// matches the macro. Will's macro types "MM-dd-yyyy"/"MM-dd-yy" (see
    /// ReportDateKeys) as real virtual-key + scan-code keystrokes (Macro
    /// Express's default "Text Type" mode is "simulate keystrokes", not
    /// Unicode input) - every Tab/date/F12 send below now goes through
    /// NativeInput's raw SendInput helpers (SendSpecialKey/TypeKeystrokes)
    /// instead of FlaUI.Core.Input.Keyboard/TypeUnicodeText, so every key
    /// this method sends carries both wVk and wScan, exactly like the
    /// macro's own physical-keyboard replay. The focused element's
    /// ClassName/Name/AutomationId (DescribeControl) is now logged after
    /// every key action, not just before Tab groups, so the next failure
    /// can be diagnosed from the run log alone.
    /// </summary>
    private bool ReplayReportParameterKeyPlan(IReadOnlyList<ReportParameterKeyAction> plan, AutomationElement parametersWindow, Action<string> log)
    {
        if (plan.Count == 0) return true;

        var typeCount = 0;
        foreach (var a in plan)
        {
            if (a.Kind == ReportParameterKeyActionKind.TypeText) typeCount++;
        }
        var typeSeen = 0;

        var numLockOn = (GetKeyState(VK_NUMLOCK) & 1) != 0;
        log($"  NumLock is {(numLockOn ? "ON" : "OFF")} before date entry.");

        var initialFocused = SafeFocusedElement();
        log($"  focused control before date entry: {DescribeControl(initialFocused)}");

        for (var i = 0; i < plan.Count; i++)
        {
            var action = plan[i];

            if (!EnsureWindowForeground(parametersWindow, log, "Report Parameters window"))
            {
                log("  aborting date entry - 'Report Parameters' window lost focus.");
                return false;
            }

            if (action.Kind == ReportParameterKeyActionKind.Tab
                && (i == 0 || plan[i - 1].Kind != ReportParameterKeyActionKind.Tab))
            {
                var tabCount = 1;
                while (i + tabCount < plan.Count && plan[i + tabCount].Kind == ReportParameterKeyActionKind.Tab) tabCount++;
                log($"  key Tab x{tabCount} (focused before: {DescribeControl(SafeFocusedElement())})");
            }

            try
            {
                switch (action.Kind)
                {
                    case ReportParameterKeyActionKind.Tab:
                        if (!NativeInput.SendSpecialKey((ushort)VirtualKeyShort.TAB, sendFailure => log($"  Tab: {sendFailure}")))
                        {
                            log("  Tab: SendInput reported a failed send.");
                        }
                        if (i + 1 >= plan.Count || plan[i + 1].Kind != ReportParameterKeyActionKind.Tab)
                        {
                            log($"  focused after Tab group: {DescribeControl(SafeFocusedElement())}");
                        }
                        break;

                    case ReportParameterKeyActionKind.ArrowDown:
                        log("  key ArrowDown");
                        if (!NativeInput.SendSpecialKey((ushort)VirtualKeyShort.DOWN, sendFailure => log($"  ArrowDown: {sendFailure}")))
                        {
                            log("  ArrowDown: SendInput reported a failed send.");
                        }
                        log($"  focused after ArrowDown: {DescribeControl(SafeFocusedElement())}");
                        break;

                    case ReportParameterKeyActionKind.TypeText:
                    {
                        // "Begin"/"End" for a two-date plan, "Date" for a
                        // single-date (AsOfDate) plan - derived from
                        // position, not stored on the action itself, so
                        // ReportParameterKeyPlan's own record-equality
                        // golden tests don't have to carry a label field.
                        var fieldLabel = typeCount <= 1 ? "Date" : (typeSeen == 0 ? "Begin" : "End");
                        typeSeen++;

                        var expected = action.Text ?? string.Empty;
                        log($"  text {expected}");
                        log("  sent as vk+scan keystrokes");

                        // Round 5 fix (W-T92, Will verbatim: "...given you
                        // even the exact keystrokes..."): Macro Express's
                        // default Text Type mode sends real VK+scan-code
                        // keystrokes, not KEYEVENTF_UNICODE packets - see
                        // NativeInput.TypeKeystrokes's own doc. SendInput's
                        // return value is still checked the same way
                        // (TypeKeystrokes returns false on any short send);
                        // a failed send is logged distinctly from a
                        // readback mismatch, but still falls through to the
                        // SAME readback+retry logic below - if nothing was
                        // actually typed, the readback will legitimately
                        // show Unavailable/Mismatch and the existing
                        // decision handles it honestly rather than this
                        // branch guessing.
                        if (!NativeInput.TypeKeystrokes(expected, (int)NativeInput.KeystrokeCharDelay.TotalMilliseconds, sendFailure => log($"  {fieldLabel}: {sendFailure}")))
                        {
                            log($"  {fieldLabel}: TypeKeystrokes reported a failed send - checking the readback anyway.");
                        }
                        Thread.Sleep(KeyEntrySettleDelay);

                        var readBack = TryReadFocusedFieldValue();
                        var decision = ReadbackEvaluator.Decide(readBack, expected);

                        if (decision == ReadbackDecision.Ok)
                        {
                            log($"  {fieldLabel} = {expected} ✓ (focused: {DescribeControl(SafeFocusedElement())})");
                            break;
                        }

                        if (decision == ReadbackDecision.Unavailable)
                        {
                            // Round 4 reviewer fix (blocking finding 2): Pioneer's
                            // date fields don't reliably expose ValuePattern (this
                            // file already needed a LegacyIAccessible fallback for
                            // row-text matching - see TryGetLegacyIAccessibleNameOrValue).
                            // TryReadFocusedFieldValue now tries that fallback too,
                            // so "Unavailable" here means BOTH failed to read
                            // anything at all - not that the value is wrong. The
                            // macro-faithful keys were already sent; there is no
                            // signal here to retry against, and treating an
                            // unreadable field as a mismatch would abort (and skip
                            // F12) on EVERY report, every run, which is worse than
                            // just proceeding.
                            log($"  {fieldLabel}: readback unavailable (focused: {DescribeControl(SafeFocusedElement())}) - continuing without a retry.");
                            break;
                        }

                        // ReadbackDecision.Mismatch - a real, different value came back.
                        log($"  {fieldLabel} read back as '{readBack}', expected '{expected}' - retrying once with clipboard paste (Ctrl+A, Ctrl+V).");

                        if (!EnsureWindowForeground(parametersWindow, log, "Report Parameters window"))
                        {
                            log("  aborting date entry - 'Report Parameters' window lost focus during retry.");
                            return false;
                        }

                        if (!ClipboardHelper.TrySetText(expected))
                        {
                            log($"  {fieldLabel}: could not set the clipboard for the paste retry - aborting rather than run the report against a wrong date.");
                            return false;
                        }

                        log("  key Ctrl+A");
                        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
                        Thread.Sleep(KeyEntrySettleDelay);

                        log("  key Ctrl+V");
                        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
                        Thread.Sleep(KeyEntrySettleDelay);

                        var retryReadBack = TryReadFocusedFieldValue();
                        var retryDecision = ReadbackEvaluator.Decide(retryReadBack, expected);

                        if (retryDecision == ReadbackDecision.Ok)
                        {
                            log($"  {fieldLabel} = {expected} ✓ (after paste retry, focused: {DescribeControl(SafeFocusedElement())})");
                        }
                        else if (retryDecision == ReadbackDecision.Unavailable)
                        {
                            log($"  {fieldLabel}: readback still unavailable after the paste retry (focused: {DescribeControl(SafeFocusedElement())}) - continuing without aborting.");
                        }
                        else
                        {
                            log($"  {fieldLabel} still reads back as '{retryReadBack}' after the retry (focused: {DescribeControl(SafeFocusedElement())}) - aborting rather than run the report against a wrong date.");
                            return false;
                        }
                        break;
                    }

                    case ReportParameterKeyActionKind.AltKey:
                    {
                        var letter = (action.Text ?? string.Empty).ToUpperInvariant();
                        if (letter.Length != 1 || !Enum.TryParse<VirtualKeyShort>("KEY_" + letter, out var letterKey))
                        {
                            log($"  Alt+key: unsupported accelerator '{letter}' - aborting rather than guess.");
                            return false;
                        }

                        var before = FocusSignature(SafeFocusedElement());
                        log($"  key Alt+{letter.ToLowerInvariant()} (focused before: {DescribeControl(SafeFocusedElement())})");
                        Keyboard.TypeSimultaneously(VirtualKeyShort.ALT, letterKey);
                        Thread.Sleep(KeyEntrySettleDelay);

                        var afterElement = SafeFocusedElement();
                        var after = FocusSignature(afterElement);
                        if (AltKeyMovedFocus(before, after))
                        {
                            log($"  focused after Alt+{letter.ToLowerInvariant()}: {DescribeControl(afterElement)}");
                            break;
                        }

                        // Alt+letter did not move focus: fall back to the Tabs the monthly runs use.
                        log($"  Alt+{letter.ToLowerInvariant()} did not move focus - falling back to Tab x{action.FallbackTabs}.");
                        for (var t = 0; t < action.FallbackTabs; t++)
                        {
                            if (!EnsureWindowForeground(parametersWindow, log, "Report Parameters window"))
                            {
                                log("  aborting date entry - 'Report Parameters' window lost focus.");
                                return false;
                            }

                            if (!NativeInput.SendSpecialKey((ushort)VirtualKeyShort.TAB, sendFailure => log($"  Tab: {sendFailure}")))
                            {
                                log("  Tab: SendInput reported a failed send.");
                            }

                            Thread.Sleep(KeyEntrySettleDelay);
                        }

                        log($"  focused after the Tab fallback: {DescribeControl(SafeFocusedElement())}");
                        break;
                    }

                    case ReportParameterKeyActionKind.F12:
                        if (!NativeInput.SendSpecialKey((ushort)VirtualKeyShort.F12, sendFailure => log($"  F12: {sendFailure}")))
                        {
                            log("  F12: SendInput reported a failed send.");
                        }
                        log("  key F12");
                        log($"  focused after F12: {DescribeControl(SafeFocusedElement())}");
                        break;

                    case ReportParameterKeyActionKind.SelectAll:
                    case ReportParameterKeyActionKind.PasteText:
                    default:
                        // Never produced by ReportParameterKeyPlan.Build -
                        // SelectAll/PasteText are sent directly by the
                        // TypeText mismatch-retry branch above, never
                        // queued as their own plan step.
                        log($"  unexpected plan action '{action.Kind}' - ignoring.");
                        break;
                }
            }
            catch (Exception ex)
            {
                log($"  key action '{action.Kind}' failed: {ReportsLogUpload.Msg(ex)}");
                return false;
            }

            Thread.Sleep(KeyEntrySettleDelay);
        }

        return true;
    }

    /// <summary>Class, id and on-screen rectangle of an element - enough to tell two same-looking date fields apart. Null when nothing is focused.</summary>
    private static string? FocusSignature(AutomationElement? element)
    {
        if (element is null) return null;

        string rect;
        try { rect = element.BoundingRectangle.ToString(); } catch { rect = string.Empty; }
        return DescribeControl(element) + "|" + rect;
    }

    /// <summary>True when the focused control after Alt+letter differs from the one before (a null "after" counts as not moved).</summary>
    private static bool AltKeyMovedFocus(string? before, string? after) => ReportFocusMove.Moved(before, after);

    /// <summary>
    /// ClassName + Name + AutomationId of an element, for the "focused
    /// control before/after" log lines the GOAL brief asks for (step 2:
    /// "Log every keystroke/paste with the focused control's name before
    /// and after"). Round 5 addition (W-T92, GOAL brief step 4): ClassName
    /// too, logged after EVERY key action (each Tab group, each date,
    /// F12) - this is what actually lets the next failure be diagnosed
    /// from Documents\Pioneer Reports\&lt;yyyy-MM&gt;\run-*.log without a live
    /// UIA session, since Name/AutomationId alone were never enough to
    /// tell "the right date field" apart from "some other control the
    /// popup happened to focus". Never throws, never returns an empty
    /// string - always something loggable.
    /// </summary>
    private static string DescribeControl(AutomationElement? element)
    {
        if (element is null) return "(none)";

        var name = TryGetName(element, out var n) ? n : null;
        string automationId;
        try { automationId = element.AutomationId; } catch { automationId = string.Empty; }
        string className;
        try { className = element.ClassName; } catch { className = string.Empty; }

        if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(automationId) && string.IsNullOrEmpty(className)) return "(unnamed)";
        return $"class='{className}' name='{name}' id='{automationId}'";
    }

    /// <summary>Reads back whatever currently has keyboard focus via ValuePattern - the actual verification the GOAL brief asks for ("read it back through UI Automation ValuePattern"). Null (not empty string) means unreadable, distinct from a real empty value.</summary>
    /// <summary>
    /// Round 4 reviewer fix (blocking finding 2): ValuePattern-only left
    /// EVERY readback null on a field that doesn't expose it - this file
    /// already needed the LegacyIAccessible fallback for row-text matching
    /// (TryGetLegacyIAccessibleNameOrValue, used by TrySelectAndOpenReportRow)
    /// because Pioneer's own controls don't reliably expose ValuePattern, so
    /// the date fields in "Report Parameters" are entirely plausible
    /// candidates for the same gap. Falls back to it here too before giving
    /// up (returning null, which ReadbackEvaluator.Decide treats as
    /// Unavailable, not Mismatch - see ReplayReportParameterKeyPlan's
    /// TypeText case).
    /// </summary>
    private string? TryReadFocusedFieldValue()
    {
        var focused = SafeFocusedElement();
        if (focused is null) return null;
        if (TryGetValuePatternValue(focused, out var value)) return value;
        return TryGetLegacyIAccessibleNameOrValue(focused, out var legacyText) ? legacyText : null;
    }

    private bool SetPaymentsDateRange(ReportRunItem item, Action<string> log)
    {
        var editFields = _mainWindow!.FindAllDescendants(cf => cf.ByControlType(ControlType.Edit));
        if (editFields.Length < 2)
        {
            log("Could not find the 'Payment Confirmed Between' fields.");
            return false;
        }

        return SetDateValue(editFields[0], item.Begin) && SetDateValue(editFields[1], item.End);
    }

    /// <summary>ValuePattern.SetValue first; keyboard fallback (click, Ctrl+A, type mm/dd/yyyy) per the GOAL brief. Still used by SetPaymentsDateRange only — RunFinancialReport's own date entry goes through ReplayReportParameterKeyPlan instead (Round 4, W-T92 follow-up — see that method's doc for why a UIA field lookup + ValuePattern was the actual bug on the Report Parameters popup).</summary>
    private static bool SetDateValue(AutomationElement field, DateTime value)
    {
        var text = value.ToString("MM/dd/yyyy");
        try
        {
            if (field.Patterns.Value.IsSupported)
            {
                field.Patterns.Value.Pattern.SetValue(text);
                return true;
            }
        }
        catch
        {
            // fall through to keyboard fallback
        }

        try
        {
            field.Focus();
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
            Keyboard.Type(text);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------
    // ELEMENT LOOKUP
    // ------------------------------------------------------------------

    private static AutomationElement? FindDescendantByName(AutomationElement root, string name, ControlType? controlType = null)
    {
        if (string.IsNullOrEmpty(name)) return null;

        try
        {
            return controlType is { } type
                ? root.FindFirstDescendant(cf => cf.ByName(name).And(cf.ByControlType(type)))
                : root.FindFirstDescendant(cf => cf.ByName(name));
        }
        catch
        {
            return null;
        }
    }

    private static bool SelectOrInvoke(AutomationElement element)
    {
        try
        {
            if (element.Patterns.SelectionItem.IsSupported)
            {
                element.Patterns.SelectionItem.Pattern.Select();
                return true;
            }

            if (element.Patterns.Invoke.IsSupported)
            {
                element.Patterns.Invoke.Pattern.Invoke();
                return true;
            }

            element.Click(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ------------------------------------------------------------------
    // WAIT / POLL HELPERS
    // ------------------------------------------------------------------

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            bool result;
            try { result = condition(); }
            catch { result = false; }

            if (result) return true;

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    /// True once no "Please wait while the report is generated..." modal
    /// is present on any Pioneer-owned window AND the report preview has
    /// appeared as its own top-level window (see FindPreviewWindow) — its
    /// AutomationElement/native handle are captured into
    /// _previewWindowElement/_previewWindowHandle as a side effect, since
    /// this is the ONLY moment the preview can be reliably identified
    /// (review fix, safety blocker 2: ClosePreview must target this exact
    /// captured handle later, never "whatever is foreground then").
    /// </summary>
    private bool IsPreviewReady()
    {
        foreach (var (window, _) in EnumeratePioneerOwnedTopLevelWindows())
        {
            if (FindDescendantByName(window, "Please wait") is not null) return false;
        }

        var preview = FindPreviewWindow();
        if (preview is null) return false;

        _previewWindowElement = preview;
        _previewWindowHandle = SafeNativeHandle(preview);
        return _previewWindowHandle != IntPtr.Zero;
    }

    /// <summary>
    /// Round 7 (W-T92, Will 2026-09-30, verbatim: "when saving the report,
    /// it needs to wait until it is run. The window will show 'Please wait
    /// while the report is generated...' in the bottom left and then
    /// change to 'The report has completed' when it is done. The app needs
    /// to watch for this and not try to save the report until that has
    /// happened, otherwise the report will save empty."). Polls every
    /// PollInterval (~250ms) for Pioneer's own bottom-left status text —
    /// scoped to THIS report's own preview window, with a logged fallback
    /// to _mainWindow (FindReportCompletionStatusElement; see that
    /// method's own doc for why never any OTHER Pioneer window) — feeding
    /// whatever it reads through ReportCompletionStatus.Decide, the pure
    /// decision this loop is a thin, build/run-unverifiable-on-this-Mac
    /// shim around (see that class's own doc). Logs every
    /// Generating/Completed/other transition with a UTC timestamp so a
    /// run's log shows exactly when the report actually finished, not just
    /// that it eventually did. Returns true only once Decide says Proceed;
    /// false (never saves) on TimedOut, after logging the last status text
    /// actually seen. If the status element is never found at all during
    /// the wait, a one-time diagnostic dump of every Edit/Text/StatusBar
    /// element's AutomationId/ClassName/ControlType (never a Name/value —
    /// see WriteStatusElementDiagnosticDump) is written before returning
    /// false, so the real status control can be re-identified/re-tuned
    /// from the log alone.
    ///
    /// Reviewer round 7 re-review BLOCKING fix: _mainWindow is resolved
    /// ONCE per BATCH (ReportsCoordinator.RunAsync calls FindMainWindow
    /// once before its loop of up to 6 reports, never refreshed per
    /// report) — so a "completed" reading reached only via the
    /// _mainWindow fallback could be a stale leftover from a PRIOR
    /// report's run still on screen, satisfying report N+1's very first
    /// poll tick cold. A fallback Completed reading is now trusted (passed
    /// to Decide as completedIsTrusted: true) ONLY once THIS call has
    /// actually observed a Generating reading first (sawGeneratingThisRun,
    /// from either window — a real report visibly starts to generate
    /// before it finishes); until then it's treated exactly like "not
    /// found yet" (KeepWaiting, then TimedOut — never Proceed), logged
    /// once via loggedUntrustedFallbackCompleted. A Completed reading from
    /// _previewWindowElement itself is always trusted, same as before —
    /// that window is guaranteed fresh for this specific report.
    /// </summary>
    private async Task<bool> WaitForReportCompletionStatus(Action<string> log, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        string? lastStatusText = null;
        var lastCompletedIsTrusted = true;
        string? lastLoggedPhase = null;
        string? lastLoggedFallbackText = null;
        var everFound = false;
        var sawGeneratingThisRun = false;
        var loggedUntrustedFallbackCompleted = false;

        log("Waiting for Pioneer's report-completion status (bottom-left) before saving...");

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var (element, text, fromMainWindowFallback) = FindReportCompletionStatusElement();
            if (element is not null)
            {
                everFound = true;
                lastStatusText = text;

                // Reviewer round 7 re-review non-blocking fix: dedupe this
                // line by matched TEXT (same idea as lastLoggedPhase below),
                // not once per poll tick - it would otherwise repeat every
                // ~250ms for up to 180s whenever the fallback is in play.
                if (fromMainWindowFallback && text != lastLoggedFallbackText)
                {
                    log("  report-completion status matched in the PioneerRx main window (not the preview window) - falling back.");
                    lastLoggedFallbackText = text;
                }

                if (ReportCompletionStatus.IsGenerating(text)) sawGeneratingThisRun = true;

                lastCompletedIsTrusted = !fromMainWindowFallback || sawGeneratingThisRun;

                if (fromMainWindowFallback
                    && ReportCompletionStatus.IsCompleted(text)
                    && !lastCompletedIsTrusted
                    && !loggedUntrustedFallbackCompleted)
                {
                    log("  main-window 'completed' ignored until 'generating' observed this run.");
                    loggedUntrustedFallbackCompleted = true;
                }

                var phase = ReportCompletionStatus.IsCompleted(text) ? "completed"
                    : ReportCompletionStatus.IsGenerating(text) ? "generating"
                    : "other";
                if (phase != lastLoggedPhase)
                {
                    log($"  report status ({DateTime.UtcNow:O}): {phase} - '{text}'");
                    lastLoggedPhase = phase;
                }
            }

            var decision = ReportCompletionStatus.Decide(lastStatusText, lastCompletedIsTrusted, stopwatch.Elapsed, ReportCompletionStatusTimeout);

            if (decision == ReportCompletionDecision.Proceed)
            {
                log($"Report has completed (elapsed={stopwatch.Elapsed.TotalSeconds:0.0}s) - proceeding to save.");
                return true;
            }

            if (decision == ReportCompletionDecision.TimedOut)
            {
                if (!everFound)
                {
                    log("Report-completion status element was never found - dumping status/editable elements once.");
                    WriteStatusElementDiagnosticDump(log);
                }

                log($"Timed out after {ReportCompletionStatusTimeout.TotalSeconds:0}s waiting for the report to finish generating - last status text seen: '{lastStatusText ?? "<none>"}'. Not saving.");
                return false;
            }

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>ControlTypes eligible for FindReportCompletionStatusElement's search and WriteStatusElementDiagnosticDump's fallback dump — a plain text/status-bar label is where Pioneer would expose this kind of transient message; restricted (not a full-tree walk) so this never accidentally matches an unrelated Edit field's current value.</summary>
    private static readonly ControlType[] ReportStatusSearchControlTypes = { ControlType.Text, ControlType.StatusBar };

    /// <summary>
    /// Reviewer round 7 BLOCKING fix: this used to search EVERY Pioneer-
    /// owned top-level window (EnumeratePioneerOwnedTopLevelWindows), so
    /// report N's own preview window — left open by ClosePreview being
    /// best-effort (TryCloseWindowSafely can leave a window open) and by
    /// RunFinancialReport's failure paths never calling ClosePreview at
    /// all — could still be showing "The report has completed" and
    /// satisfy report N+1's very first 250ms poll tick, saving report
    /// N+1 before it had even started generating (the exact "report will
    /// save empty" bug this whole round exists to prevent — same class of
    /// bug as the documented TryFindFallbackPreviewWindow fix). Scoped now
    /// to _previewWindowElement, THIS report's own confirmed preview
    /// window — reliably fresh by the time this is ever called: it's only
    /// reachable after RunFinancialReport's previewReady gate passed,
    /// which is exactly the code (IsPreviewReady / the fallback path) that
    /// just (re)set _previewWindowElement/_previewWindowHandle for this
    /// specific report. Falls back to _mainWindow ONLY if the status text
    /// isn't found in the preview window and IS found there instead —
    /// never any other Pioneer-owned window. Both searches are depth- and
    /// node-capped (ReportStatusSearchMaxDepth/ReportStatusSearchMaxNodes)
    /// rather than an unbounded FindAllDescendants, since this runs on
    /// every ~250ms tick for up to 180s (reviewer non-blocking fix).
    ///
    /// Reviewer round 7 re-review BLOCKING fix: _mainWindow is resolved
    /// ONCE per BATCH (not refreshed per report — see
    /// WaitForReportCompletionStatus's own doc), so returning a
    /// fallback match no longer implies it's safe to Proceed on by
    /// itself; the FromMainWindowFallback flag lets the caller apply its
    /// own "only trust this once a Generating reading has been seen this
    /// run" rule (ReportCompletionStatus.Decide's completedIsTrusted
    /// overload) rather than this method logging/deciding that here.
    /// </summary>
    private (AutomationElement? Element, string? Text, bool FromMainWindowFallback) FindReportCompletionStatusElement()
    {
        if (_previewWindowElement is not null)
        {
            var previewMatch = FindStatusPhraseInWindow(_previewWindowElement, ReportStatusSearchMaxDepth);
            if (previewMatch is { } found) return (found.Element, found.Text, false);
        }

        if (_mainWindow is not null)
        {
            var mainMatch = FindStatusPhraseInWindow(_mainWindow, ReportStatusSearchMaxDepth);
            if (mainMatch is { } foundInMain) return (foundInMain.Element, foundInMain.Text, true);
        }

        return (null, null, false);
    }

    /// <summary>
    /// Depth- and node-capped walk of <paramref name="root"/>'s Text/
    /// StatusBar descendants, collecting every candidate reading and
    /// handing them to ReportCompletionStatus.SelectStatusText — reviewer
    /// non-blocking fix: a Completed reading always wins over a Generating
    /// one, regardless of which one UIA happens to enumerate first, rather
    /// than this method returning on whichever phrase it meets first.
    /// </summary>
    private static (AutomationElement Element, string Text)? FindStatusPhraseInWindow(AutomationElement root, int maxDepth)
    {
        var candidates = new List<(AutomationElement Element, string Text)>();
        var visitedNodes = 0;
        CollectStatusPhraseCandidates(root, 1, maxDepth, candidates, ref visitedNodes);
        if (candidates.Count == 0) return null;

        var selectedText = ReportCompletionStatus.SelectStatusText(candidates.Select(c => c.Text));
        if (selectedText is null) return null;

        foreach (var candidate in candidates)
        {
            if (candidate.Text == selectedText) return candidate;
        }

        return null;
    }

    /// <summary>Reviewer round 7 re-review non-blocking fix: <paramref name="visitedNodes"/> caps total nodes visited (ReportStatusSearchMaxNodes) in addition to the existing depth cap (<paramref name="maxDepth"/>) — this walk runs on every ~250ms poll tick for up to 180s, so a wide (not just deep) window tree still can't make a single tick expensive.</summary>
    private static void CollectStatusPhraseCandidates(AutomationElement element, int depth, int maxDepth, List<(AutomationElement Element, string Text)> result, ref int visitedNodes)
    {
        if (depth > maxDepth) return;
        if (visitedNodes >= ReportStatusSearchMaxNodes) return;

        AutomationElement[] children;
        try { children = element.FindAllChildren(); }
        catch { return; }

        foreach (var child in children)
        {
            if (visitedNodes >= ReportStatusSearchMaxNodes) return;
            visitedNodes++;

            ControlType controlType;
            try { controlType = child.ControlType; } catch { controlType = default; }

            if (Array.IndexOf(ReportStatusSearchControlTypes, controlType) >= 0)
            {
                string? name;
                try { name = child.Name; } catch { name = null; }

                if (!string.IsNullOrEmpty(name)
                    && (ReportCompletionStatus.IsGenerating(name) || ReportCompletionStatus.IsCompleted(name)))
                {
                    result.Add((child, name));
                }
            }

            CollectStatusPhraseCandidates(child, depth + 1, maxDepth, result, ref visitedNodes);
        }
    }

    /// <summary>
    /// Round 7 (W-T92): when WaitForReportCompletionStatus's search for the
    /// bottom-left status text finds nothing at all, this walks every
    /// Pioneer-owned top-level window's Edit/Text/StatusBar descendants
    /// (depth-capped, same MaxDiagnosticDumpDepth/MaxDiagnosticDumpLines
    /// limits as the other diagnostic dumps in this file) and logs ONLY
    /// ControlType/AutomationId/ClassName for each — reuses
    /// UiaDumpFormatter.FormatElementDump, which already redacts every
    /// non-chrome-allowlisted ControlType's Name via UiaNameRedaction
    /// (Edit/Text/StatusBar are never on that allowlist), so the real
    /// status text is never written to the log by this path either. Kept
    /// as its own method (not a reuse of WriteUiaDiagnosticDump) since it
    /// filters to status/editable control types only, across every
    /// Pioneer-owned top-level window, not just _mainWindow's own tree.
    /// </summary>
    private void WriteStatusElementDiagnosticDump(Action<string> log)
    {
        try
        {
            log("--- report-completion status element dump ---");

            foreach (var (window, candidate) in EnumeratePioneerOwnedTopLevelWindows())
            {
                log($"  window: '{MainWindowTitleRedaction.RedactIfNeeded(candidate.Title)}' class='{SafeClassName(window)}'");

                var snapshots = CaptureStatusElementSnapshots(window, MaxDiagnosticDumpDepth);
                foreach (var line in UiaDumpFormatter.FormatElementDump(snapshots, MaxDiagnosticDumpLines))
                {
                    log(line);
                }
            }

            log("--- end report-completion status element dump ---");
        }
        catch (Exception ex)
        {
            log($"Diagnostics: report-completion status dump failed - {ReportsLogUpload.Msg(ex)}");
        }
    }

    private static readonly HashSet<ControlType> StatusDiagnosticControlTypes = new()
    {
        ControlType.Edit, ControlType.Text, ControlType.StatusBar
    };

    private static List<UiaElementSnapshot> CaptureStatusElementSnapshots(AutomationElement root, int maxDepth)
    {
        var result = new List<UiaElementSnapshot>();
        CaptureStatusElementsRecursive(root, 1, maxDepth, result);
        return result;
    }

    private static void CaptureStatusElementsRecursive(AutomationElement element, int depth, int maxDepth, List<UiaElementSnapshot> result)
    {
        if (depth > maxDepth) return;
        if (result.Count >= MaxDiagnosticDumpLines * 2) return;

        AutomationElement[] children;
        try { children = element.FindAllChildren(); }
        catch { return; }

        foreach (var child in children)
        {
            if (result.Count >= MaxDiagnosticDumpLines * 2) return;

            ControlType controlType;
            string controlTypeName;
            try { controlType = child.ControlType; controlTypeName = controlType.ToString(); }
            catch { controlType = default; controlTypeName = "<unknown>"; }

            if (StatusDiagnosticControlTypes.Contains(controlType))
            {
                var name = SafeName(child);

                string automationId;
                try { automationId = child.AutomationId ?? string.Empty; } catch { automationId = string.Empty; }

                var className = SafeClassName(child);

                result.Add(new UiaElementSnapshot(controlTypeName, name, automationId, className, depth));
            }

            CaptureStatusElementsRecursive(child, depth + 1, maxDepth, result);
        }
    }

    /// <summary>
    /// Enumerates top-level desktop windows belonging to Pioneer's own
    /// process (_pioneerProcessId, captured by FindMainWindow) — the
    /// shared building block behind FindPreviewWindow and the
    /// status-text/diagnostic searches, so none of them consider a window
    /// belonging to some other running application (review fix, safety
    /// blocker 1's root cause). The Save As dialog and its replace prompt
    /// are found by the native-handle path instead
    /// (EnumerateAllTopLevelWindowsForSaveAs + SaveAsDialogMatcher).
    /// </summary>
    private List<(AutomationElement Window, WindowCandidate Candidate)> EnumeratePioneerOwnedTopLevelWindows()
    {
        var result = new List<(AutomationElement, WindowCandidate)>();
        try
        {
            var automation = GetOrCreateAutomation();
            var desktop = automation.GetDesktop();
            foreach (var window in desktop.FindAllChildren())
            {
                var processId = SafeProcessId(window);
                if (processId != _pioneerProcessId) continue;

                string? name;
                try { name = window.Name; } catch { name = null; }

                var handle = SafeNativeHandle(window);
                result.Add((window, new WindowCandidate(name ?? string.Empty, processId, handle)));
            }
        }
        catch
        {
            // Best-effort - an empty list here just means the callers
            // above find nothing and fail the report, never guess.
        }

        return result;
    }

    /// <summary>
    /// The report preview is its OWN top-level window (a separate window
    /// from Pioneer's main ribbon window - confirmed by its toolbar icons
    /// in the GOAL brief: Home/Print Immediately/Export to PDF/etc.), so
    /// this explicitly excludes _mainWindow's own handle before matching
    /// on those toolbar icon names - a false match here would make
    /// InvokeExportButton search (and ClosePreview eventually try to
    /// close) the wrong window.
    /// </summary>
    private AutomationElement? FindPreviewWindow()
    {
        var mainHandle = _mainWindow is null ? IntPtr.Zero : SafeNativeHandle(_mainWindow);

        foreach (var (window, candidate) in EnumeratePioneerOwnedTopLevelWindows())
        {
            if (candidate.Handle != IntPtr.Zero && candidate.Handle == mainHandle) continue;

            if (LooksLikePreviewWindow(window)) return window;
        }

        return null;
    }

    /// <summary>
    /// W-T92 review fix: the one place FindPreviewWindow and
    /// TryFindFallbackPreviewWindow both decide whether a window is
    /// actually the report preview - see PreviewWindowAffordances
    /// (Reports/AutomationWindowSelection.cs) for why this exists and why
    /// it's the SAME two toolbar-icon names for both callers.
    /// </summary>
    private bool LooksLikePreviewWindow(AutomationElement window) =>
        PreviewWindowAffordances.HasAffordance(
            FindDescendantByName(window, PreviewWindowAffordances.PrintImmediately) is not null,
            FindDescendantByName(window, PreviewWindowAffordances.ExportToPdf) is not null);

    private bool IsResultsTabReady()
    {
        var resultsTab = FindDescendantByName(_mainWindow!, "Results", ControlType.TabItem);
        if (resultsTab is null) return false;

        try
        {
            return resultsTab.Patterns.SelectionItem.IsSupported
                ? resultsTab.Patterns.SelectionItem.Pattern.IsSelected.ValueOrDefault
                : true;
        }
        catch
        {
            return true;
        }
    }

    // ------------------------------------------------------------------
    // SAVE AS  (W-T92 round 8 rewrite - every step logs with a "save-as:" prefix)
    // ------------------------------------------------------------------

    /// <summary>A confirmed Save As dialog (SaveAsDialogDetector): the top-level window plus its own file-name Edit (always identified), Save button and Cancel button (Zero when absent) HWNDs found by Win32 child enumeration.</summary>
    private sealed record SaveAsDialogMatch(IntPtr Handle, SaveAsCandidate Candidate, IntPtr EditHandle, IntPtr SaveButtonHandle, IntPtr CancelButtonHandle, SaveAsRoute Route);

    /// <summary>Result of one look at the desktop: the dialog to act on (null = none), how many windows qualified, and why.</summary>
    private sealed record SaveAsFindResult(SaveAsDialogMatch? Match, int Candidates, string Note);

    private enum SaveAsOutcome
    {
        Saved,
        Failed,

        /// <summary>No window passed the strict test within the timeout; NOTHING was sent to Pioneer.</summary>
        NotRecognised
    }

    /// <summary>Every visible top-level handle just before the export click; a window not in here "appeared after the click".</summary>
    private HashSet<IntPtr>? _exportBaselineHandles;

    /// <summary>The same moment, wider: the top-level handles plus Pioneer's own owned and child windows that were visible. What the Pioneer-owned / Pioneer-child route calls "new" is measured against this.</summary>
    private HashSet<IntPtr>? _exportBaselinePioneerHandles;

    /// <summary>Pioneer's main window, the preview and Search Drawers as they were just before the export click (read once, while Pioneer still answers): never a Save As target.</summary>
    private List<IntPtr> _exportNeverTargets = new();

    /// <summary>Pioneer's main window handle at the export click, for the "is Pioneer answering" probe (no UI Automation call while it may be busy).</summary>
    private IntPtr _exportMainHandle = IntPtr.Zero;

    /// <summary>The export click's UIA invoke when it was still running after ExportInvokeWait (null: it finished, or the export was keyed). Only read for the log.</summary>
    private Task<bool>? _exportInvokeTask;

    /// <summary>Ceiling on the whole Save As wait, however long Pioneer stays unresponsive after the export click.</summary>
    private static readonly TimeSpan SaveAsBusyHardCap = TimeSpan.FromSeconds(180);

    private const uint WM_NULL = 0x0000;
    private const uint PioneerProbeTimeoutMs = 500;

    private const uint WM_SETTEXT = 0x000C;
    private const uint WM_GETTEXT = 0x000D;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint SendMessageTimeoutMs = 2000;

    /// <summary>Cap on candidate lines in a "dialog not found" inventory so a crowded desktop cannot flood the run log.</summary>
    private const int MaxSaveAsInventoryLines = 60;

    /// <summary>
    /// Round 8. Finds the Save As dialog, types the FULL path into its File
    /// name box, presses Save, answers a replace prompt with Yes, then waits
    /// until the dialog is closed AND the file exists with size &gt; 0. Every
    /// wait is bounded (dialog: SaveAsDialogTimeout, save: SaveVerifyTimeout)
    /// and every failure path logs a "save-as:" line saying exactly which
    /// step stalled - never a silent hang. A dialog we opened but could not
    /// finish is cancelled (WM_CLOSE to that exact handle) so it cannot wedge
    /// the next report.
    /// </summary>
    private async Task<SaveAsOutcome> SaveAsAndVerify(string fullPath, Action<string> log, CancellationToken ct)
    {
        void L(string message) => log(SaveAsCandidateLog.Prefix + message);
        var total = Stopwatch.StartNew();

        try
        {
            if (!SaveAsPathBuilder.TryNormalize(fullPath, out var targetPath, out var pathProblem))
            {
                L($"FAILED - {pathProblem}.");
                return SaveAsOutcome.Failed;
            }

            DateTime? preExistingWriteUtc = null;
            try
            {
                if (File.Exists(targetPath)) preExistingWriteUtc = File.GetLastWriteTimeUtc(targetPath);
            }
            catch
            {
                // Best-effort - only used to tell a stale file from a fresh save.
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? ".");
            }
            catch (Exception ex)
            {
                L($"FAILED - could not create the output folder ({ex.GetType().Name}).");
                return SaveAsOutcome.Failed;
            }

            L($"target='{targetPath}' (file already exists: {(preExistingWriteUtc is null ? "no" : "yes")}).");

            if (_exportBaselineHandles is null)
            {
                L("FAILED - there is no pre-click window snapshot (the export click did not happen or the snapshot failed), so there is no new dialog to wait for. Nothing was typed or clicked.");
                return SaveAsOutcome.Failed;
            }

            // The never-targets as they stand NOW, not only as first captured: the POS path
            // takes its first capture at Alt+O, before its report window exists. Plain fields
            // only - no UI Automation call here, Pioneer may still be busy with the export click.
            _exportNeverTargets = SaveAsDialogDetector.RefreshNeverTargets(_exportNeverTargets, _exportMainHandle, _previewWindowHandle, _searchDrawersHandle).ToList();

            // ---- step 1: find the dialog (Win32 test, see SaveAsDialogDetector) --
            L($"step 1/5: waiting up to {SaveAsDialogTimeout.TotalSeconds:0}s (time while Pioneer's window is not responding is not counted, up to {SaveAsBusyHardCap.TotalSeconds:0}s in all) for a NEW Save As dialog - a top-level window from any process, or a window owned by or hosted inside Pioneer (class #32770, title one of {string.Join("/", SaveAsDialogDetector.AllowedTitles.Select(t => "'" + t + "'"))}, containing a file-name Edit and a Save button; pre-click snapshot {_exportBaselineHandles.Count} windows; pioneer main pid={_pioneerProcessId})...");
            SaveAsDialogMatch? dialog;
            var lastSnapshot = SaveAsWindowSnapshot.OfTopLevel(new List<SaveAsCandidate>());
            var dialogWatch = Stopwatch.StartNew();
            var waitClock = new SaveAsWaitClock(SaveAsDialogTimeout, SaveAsBusyHardCap);
            var lastTick = TimeSpan.Zero;
            var pioneerResponding = true;
            var nextProgress = TimeSpan.FromSeconds(5);
            var lastCandidates = 0;
            var lastNote = string.Empty;
            var ambiguousPolls = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                lastSnapshot = CaptureSaveAsSnapshot();
                var found = FindSaveAsDialog(lastSnapshot);
                dialog = found.Match;
                lastCandidates = found.Candidates;
                lastNote = found.Note;
                if (dialog is not null) break;

                // Several windows qualify and Pioneer's cannot be told apart: acting on any of them could write into another app. Give it one more look, then stop.
                ambiguousPolls = found.Candidates > 1 ? ambiguousPolls + 1 : 0;
                if (ambiguousPolls >= 2) break;

                // The 20s only runs while Pioneer answers: a Pioneer that is still busy with the
                // export click cannot have shown its dialog yet, so that time is waited through.
                pioneerResponding = IsPioneerResponding();
                var now = dialogWatch.Elapsed;
                waitClock.Add(now - lastTick, pioneerResponding);
                lastTick = now;
                if (waitClock.Expired) break;

                if (now >= nextProgress)
                {
                    log(SaveAsCandidateLog.FormatWaitingSummary(lastSnapshot.TopLevel, _exportBaselineHandles, _pioneerProcessId, GetForegroundWindow(), now.TotalSeconds));
                    log(SaveAsCandidateLog.FormatPioneerState(lastSnapshot, _exportBaselinePioneerHandles, waitClock, pioneerResponding, ExportInvokeState()));
                    nextProgress += TimeSpan.FromSeconds(now < TimeSpan.FromSeconds(30) ? 5 : 15);
                }

                await Task.Delay(PollInterval, ct).ConfigureAwait(false);
            }

            if (dialog is null)
            {
                if (lastCandidates > 1)
                {
                    L($"FAILED - {lastCandidates} windows qualified as a Save As dialog ({lastNote}), so none was chosen. NOTHING was typed or clicked, and no window was closed.");
                }
                else
                {
                    L($"FAILED - no new Save As dialog appeared ({waitClock.Describe()}). NOTHING was typed or clicked, and no window was closed.");
                }

                L($"candidates that qualified at the last look: {lastCandidates}.");
                LogSaveAsWindowTable(lastSnapshot.TopLevel, log);
                LogPioneerInventory(lastSnapshot, pioneerResponding, log);
                _unsafeToContinue = true;
                return SaveAsOutcome.NotRecognised;
            }

            L($"step 2/5: dialog found after {dialogWatch.Elapsed.TotalSeconds:0.0}s, {SaveAsRouteText.Describe(dialog.Route)}: hwnd=0x{dialog.Handle.ToInt64():X} class='{dialog.Candidate.ClassName}' title={SaveAsWindowTable.TitleText(dialog.Candidate.Title)} process='{ProcessNameOf(dialog.Candidate.ProcessId)}' pid={dialog.Candidate.ProcessId} ownerPid={dialog.Candidate.OwnerProcessId} "
              + $"(pioneer main pid={_pioneerProcessId}); foreground={(GetForegroundWindow() == dialog.Handle ? "yes" : "no")}; candidates={lastCandidates} ({lastNote}); file name box found; Save button found{(dialog.CancelButtonHandle == IntPtr.Zero ? "; no Cancel button" : "; Cancel button found")}.");

            // Let the dialog finish painting; EnterNameAndSave then re-validates it before writing anything.
            await Task.Delay(DialogSettleDelay, ct).ConfigureAwait(false);

            try
            {
                return await FinishSaveAsAsync(dialog, targetPath, preExistingWriteUtc, total, log, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stop pressed mid-save: do not leave our Save As dialog open.
                CancelSaveAsDialog(dialog, log);
                throw;
            }
        }
        finally
        {
            ClearExportBaseline();
        }
    }

    /// <summary>Steps 3-5 of SaveAsAndVerify (file name, Save, wait for dialog close + file on disk) for an already-found dialog.</summary>
    private async Task<SaveAsOutcome> FinishSaveAsAsync(
        SaveAsDialogMatch dialog, string targetPath, DateTime? preExistingWriteUtc, Stopwatch total, Action<string> log, CancellationToken ct)
    {
        void L(string message) => log(SaveAsCandidateLog.Prefix + message);

        // ---- steps 3+4: write the name (WM_SETTEXT + read-back), click Save (BM_CLICK). No keys. --
        L("step 3/5: writing the full path into the dialog's own File name box (WM_SETTEXT, then read back)...");
        L("step 4/5: pressing Save (BM_CLICK on the dialog's own Save button; keyboard fallback only while the dialog is the foreground window)...");
        var entry = SaveAsActions.EnterNameAndSave(new NativeSaveAsHost(), dialog.Candidate, dialog.EditHandle, dialog.SaveButtonHandle, targetPath, L);
        if (entry == SaveAsEntryResult.StaleWindow)
        {
            L("FAILED - the dialog changed before anything was written; nothing was sent.");
            LogSaveAsWindowTable(EnumerateAllTopLevelWindowsForSaveAs(), log);
            _unsafeToContinue = true;
            return SaveAsOutcome.Failed;
        }

        if (entry != SaveAsEntryResult.Clicked && entry != SaveAsEntryResult.ClickedByKeyboard)
        {
            L($"FAILED - {entry}; cancelling the dialog (nothing was saved).");
            CancelSaveAsDialog(dialog, log);
            return SaveAsOutcome.Failed;
        }

        // ---- step 5: replace prompt, dialog closes, file lands -----------
        var saveAsHandle = dialog.Handle;
        L($"step 5/5: waiting up to {SaveVerifyTimeout.TotalSeconds:0}s for the dialog to close and the file to be written...");
        var waitWatch = Stopwatch.StartNew();
        var answeredPrompts = new HashSet<IntPtr>();
        var state = SaveCompletionState.WaitingForDialogToClose;
        SaveCompletionState? lastLoggedState = null;
        long length = 0;
        var dialogOpen = true;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            TryAnswerOverwritePrompt(saveAsHandle, answeredPrompts, L);

            dialogOpen = IsWindow(saveAsHandle) && IsWindowVisible(saveAsHandle);

            var exists = false;
            length = 0;
            try
            {
                var info = new FileInfo(targetPath);
                if (info.Exists)
                {
                    exists = true;
                    length = info.Length;

                    // A file left over from an earlier run whose timestamp has not moved is not proof of a fresh save.
                    if (preExistingWriteUtc is { } before && info.LastWriteTimeUtc == before) exists = false;
                }
            }
            catch
            {
                // Transient lock/IO error - treated as "not there yet" for this tick.
            }

            state = SaveCompletion.Evaluate(dialogOpen, exists, length);
            if (state != lastLoggedState)
            {
                L($"state={state} (t={waitWatch.Elapsed.TotalSeconds:0.0}s, file bytes={length}).");
                lastLoggedState = state;
            }

            if (state == SaveCompletionState.Done)
            {
                L($"OK - saved {length} bytes to '{targetPath}' (save-as total {total.Elapsed.TotalSeconds:0.0}s).");
                return SaveAsOutcome.Saved;
            }

            if (waitWatch.Elapsed >= SaveVerifyTimeout) break;

            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }

        L($"FAILED - {SaveCompletion.DescribeTimeout(state)} after {SaveVerifyTimeout.TotalSeconds:0}s (path='{targetPath}').");
        if (dialogOpen)
        {
            LogSaveAsWindowTable(EnumerateAllTopLevelWindowsForSaveAs(), log);
            CancelSaveAsDialog(dialog, log);
        }

        return SaveAsOutcome.Failed;
    }

    /// <summary>
    /// Raw Win32 EnumWindows over EVERY top-level window (not just Pioneer's
    /// pid): the Save As dialog may be owned by a Pioneer window yet live in
    /// another process, and FlaUI's desktop-children list does not reliably
    /// include owned dialogs. Titles are read into memory only so the pure
    /// matcher can classify them; SaveAsCandidateLog decides what is logged.
    /// </summary>
    private static List<SaveAsCandidate> EnumerateAllTopLevelWindowsForSaveAs()
    {
        var result = new List<SaveAsCandidate>();

        try
        {
            EnumWindows((hWnd, _) =>
            {
                try
                {
                    var visible = IsWindowVisible(hWnd);
                    GetWindowThreadProcessId(hWnd, out var pid);

                    var className = new StringBuilder(256);
                    GetClassName(hWnd, className, className.Capacity);

                    var title = string.Empty;
                    var titleLength = GetWindowTextLength(hWnd);
                    if (titleLength > 0)
                    {
                        var titleBuilder = new StringBuilder(titleLength + 2);
                        GetWindowText(hWnd, titleBuilder, titleBuilder.Capacity);
                        title = titleBuilder.ToString();
                    }

                    var owner = GetWindow(hWnd, GW_OWNER);
                    uint ownerPid = 0;
                    if (owner != IntPtr.Zero) GetWindowThreadProcessId(owner, out ownerPid);

                    result.Add(new SaveAsCandidate(title, className.ToString(), (int)pid, hWnd, owner, (int)ownerPid, visible));
                }
                catch
                {
                    // Best-effort per window - one that cannot be inspected is skipped.
                }

                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // Best-effort - an empty list just means the caller polls again.
        }

        return result;
    }

    /// <summary>
    /// The dialog accepted by SaveAsDialogDetector (Win32 only), whichever
    /// process or owner it has: visible, NOT in the pre-click snapshot, class
    /// #32770, title in the fixed allowlist, and containing an Edit and a Save
    /// button at any depth. Anything else is never returned.
    /// </summary>
    private SaveAsFindResult FindSaveAsDialog(SaveAsWindowSnapshot now)
    {
        try
        {
            // Both routes (SaveAsDialogDetector.Locate): a new top-level window from any process, or a
            // window owned by / hosted inside Pioneer. Same evidence either way; the route is logged.
            var selection = SaveAsDialogDetector.Locate(
                now, _exportBaselineHandles, _exportBaselinePioneerHandles, _exportNeverTargets, _pioneerProcessId, handle => EnumerateChildControls(handle));
            var chosen = selection.Chosen;
            if (chosen is null) return new SaveAsFindResult(null, selection.CandidateCount, selection.Note);

            return new SaveAsFindResult(
                new SaveAsDialogMatch(chosen.Window.Handle, chosen.Window, chosen.FileNameEdit.Handle, chosen.SaveButton.Handle, chosen.CancelButton?.Handle ?? IntPtr.Zero, chosen.Route),
                selection.CandidateCount, selection.Note);
        }
        catch
        {
            // Treated as "not found yet" - the caller keeps polling until its own deadline.
            return new SaveAsFindResult(null, 0, "error while looking");
        }
    }

    /// <summary>
    /// One look at the desktop for the Save As step: the desktop window list
    /// (EnumWindows) plus, for Pioneer's process only, the windows of its UI
    /// thread(s) that the desktop list did not return (EnumThreadWindows) and the
    /// descendant windows of every Pioneer window (EnumChildWindows). Win32 only -
    /// no UI Automation, so a busy Pioneer cannot stall it. Titles are read into
    /// memory for the pure detector; what may be logged is decided there.
    /// </summary>
    private SaveAsWindowSnapshot CaptureSaveAsSnapshot()
    {
        var topLevel = EnumerateAllTopLevelWindowsForSaveAs();
        var owned = new List<SaveAsCandidate>();
        var children = new List<SaveAsCandidate>();
        var pioneerPid = _pioneerProcessId;
        if (pioneerPid == 0) return new SaveAsWindowSnapshot(topLevel, owned, children);

        try
        {
            var known = new HashSet<IntPtr>(topLevel.Select(c => c.Handle));
            var roots = new List<IntPtr>();
            var threads = new HashSet<uint>();
            foreach (var c in topLevel)
            {
                if (c.ProcessId != pioneerPid || c.Handle == IntPtr.Zero) continue;
                roots.Add(c.Handle);
                var threadId = GetWindowThreadProcessId(c.Handle, out _);
                if (threadId != 0) threads.Add(threadId);
            }

            foreach (var threadId in threads)
            {
                EnumThreadWindows(threadId, (hWnd, _) =>
                {
                    try
                    {
                        if (!known.Add(hWnd)) return true;
                        var owner = GetWindow(hWnd, GW_OWNER);
                        var window = DescribePioneerWindow(hWnd, owner);
                        if (window.ProcessId != pioneerPid) return true;
                        owned.Add(window);
                        roots.Add(hWnd);
                    }
                    catch
                    {
                        // One unreadable window is skipped.
                    }

                    return true;
                }, IntPtr.Zero);
            }

            foreach (var root in roots)
            {
                EnumChildWindows(root, (hWnd, _) =>
                {
                    try
                    {
                        // A child's "owner" here is the Pioneer window that hosts it.
                        if (known.Add(hWnd)) children.Add(DescribePioneerWindow(hWnd, root));
                    }
                    catch
                    {
                        // One unreadable child is skipped.
                    }

                    return true;
                }, IntPtr.Zero);
            }
        }
        catch
        {
            // Best-effort - the top-level list alone is what the detector had before this route existed.
        }

        return new SaveAsWindowSnapshot(topLevel, owned, children);
    }

    /// <summary>
    /// W-T98: the window list for the Search Drawers search only. The plain enumeration
    /// (polled every few hundred ms elsewhere) stays free of process lookups; here the
    /// executable name is filled in only for Pioneer's own pid and for windows titled like
    /// Search Drawers. A null name just means that window can only match by pid / owner.
    /// </summary>
    private List<SaveAsCandidate> EnumerateWindowsForSearchDrawers()
    {
        var all = EnumerateAllTopLevelWindowsForSaveAs();
        var names = new Dictionary<int, string?>();
        for (var i = 0; i < all.Count; i++)
        {
            var c = all[i];
            var isPioneer = _pioneerProcessId != 0 && c.ProcessId == _pioneerProcessId;
            if (!isPioneer && !(c.IsVisible && PosSummaryPlan.TitleContains(c.Title, PosSummaryPlan.SearchDrawersTitle))) continue;
            all[i] = c with { ProcessName = ProcessNameOf(c.ProcessId, names) };
        }

        return all;
    }

    /// <summary>Executable name (no path) of a process, cached per call; null when it cannot be read.</summary>
    private static string? ProcessNameOf(int pid, Dictionary<int, string?> cache)
    {
        if (pid <= 0) return null;
        if (cache.TryGetValue(pid, out var cached)) return cached;

        string? name = null;
        try
        {
            using var process = Process.GetProcessById(pid);
            name = process.ProcessName;
        }
        catch
        {
            // Exited or not readable - no name.
        }

        cache[pid] = name;
        return name;
    }

    private static SaveAsCandidate DescribePioneerWindow(IntPtr hWnd, IntPtr ownerOrHost)
    {
        var visible = IsWindowVisible(hWnd);
        GetWindowThreadProcessId(hWnd, out var pid);

        var className = new StringBuilder(256);
        GetClassName(hWnd, className, className.Capacity);

        // Fixed buffer, GetWindowText only: for another process's window this reads the
        // caption the window manager holds and sends no message, so a busy Pioneer cannot stall it.
        var titleBuilder = new StringBuilder(256);
        GetWindowText(hWnd, titleBuilder, titleBuilder.Capacity);

        uint ownerPid = 0;
        if (ownerOrHost != IntPtr.Zero) GetWindowThreadProcessId(ownerOrHost, out ownerPid);
        return new SaveAsCandidate(titleBuilder.ToString(), className.ToString(), (int)pid, hWnd, ownerOrHost, (int)ownerPid, visible);
    }

    /// <summary>
    /// Timeout diagnostics, logged after the window table: Pioneer's own
    /// top-level, owned and child windows that are dialog-class, Save-titled or
    /// new since the click (class, owner pid, visible, whether they hold a
    /// file-name Edit and a Save button), then one summary line. See
    /// SaveAsPioneerInventory for exactly what text can reach the log.
    /// </summary>
    private void LogPioneerInventory(SaveAsWindowSnapshot snapshot, bool pioneerResponding, Action<string> log)
    {
        try
        {
            var picked = SaveAsPioneerInventory.Pick(snapshot, _exportBaselinePioneerHandles, _pioneerProcessId);
            var rows = picked
                .Take(SaveAsPioneerInventory.MaxRows)
                .Select(p => new SaveAsPioneerRow(p.Window, p.Kind, EnumerateChildControls(p.Window.Handle)))
                .ToList();
            var omitted = Math.Max(0, picked.Count - rows.Count);
            foreach (var line in SaveAsPioneerInventory.Format(rows, omitted, snapshot, _exportBaselinePioneerHandles, _pioneerProcessId, pioneerResponding, ExportInvokeState()))
            {
                log(line);
            }
        }
        catch
        {
            // Best-effort diagnostics only.
        }
    }

    /// <summary>Pioneer's main window and the report preview can never be the Save As dialog.</summary>
    private List<IntPtr> ExcludedSaveAsHandles()
    {
        var excluded = new List<IntPtr>();
        if (_mainWindow is not null) excluded.Add(SafeNativeHandle(_mainWindow));
        if (_previewWindowHandle != IntPtr.Zero) excluded.Add(_previewWindowHandle);
        if (_searchDrawersHandle != IntPtr.Zero) excluded.Add(_searchDrawersHandle);
        return excluded;
    }

    /// <summary>Every descendant control of a window via Win32 EnumChildWindows: class, control id, parent, and text (text is only used to recognise the Save button, never logged).</summary>
    private static List<SaveAsChild> EnumerateChildControls(IntPtr parent)
    {
        var result = new List<SaveAsChild>();
        try
        {
            EnumChildWindows(parent, (hWnd, _) =>
            {
                try
                {
                    var className = new StringBuilder(128);
                    GetClassName(hWnd, className, className.Capacity);
                    var text = new StringBuilder(64);
                    GetWindowText(hWnd, text, text.Capacity);
                    result.Add(new SaveAsChild(hWnd, GetParent(hWnd), className.ToString(), GetDlgCtrlID(hWnd), text.ToString()));
                }
                catch
                {
                    // One unreadable child is skipped.
                }

                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // Best-effort - an empty list means "no evidence", which rejects the window.
        }

        return result;
    }

    private readonly Dictionary<int, string> _processNameCache = new();

    /// <summary>Process executable name (no path, no title) for the window table; "?" when it cannot be read.</summary>
    private string ProcessNameOf(int pid)
    {
        if (_processNameCache.TryGetValue(pid, out var cached)) return cached;
        string name;
        try
        {
            using var process = Process.GetProcessById(pid);
            name = process.ProcessName;
        }
        catch
        {
            name = "?";
        }

        _processNameCache[pid] = name;
        return name;
    }

    /// <summary>
    /// Timeout diagnostics: one row per visible top-level window (class,
    /// process name, pid, owner pid, title only if allowlisted, whether it was
    /// in the pre-click snapshot) and, for #32770 windows, the verdict, the
    /// classes of their descendants and their Buttons' captions. See
    /// SaveAsWindowTable for exactly what text can ever reach the log.
    /// </summary>
    private void LogSaveAsWindowTable(IReadOnlyList<SaveAsCandidate> all, Action<string> log)
    {
        try
        {
            var rows = new List<SaveAsWindowRow>();
            foreach (var c in all.Where(c => c.IsVisible && c.Handle != IntPtr.Zero))
            {
                var children = SaveAsDialogMatcher.IsDialogClass(c.ClassName) ? EnumerateChildControls(c.Handle) : null;
                rows.Add(new SaveAsWindowRow(c, ProcessNameOf(c.ProcessId), children));
            }

            foreach (var line in SaveAsWindowTable.Format(rows, _exportBaselineHandles, _pioneerProcessId)) log(line);
        }
        catch
        {
            // Best-effort diagnostics only.
        }
    }

    /// <summary>The user32-backed host for SaveAsActions (Save As entry, preview close).</summary>
    private sealed class NativeSaveAsHost : ISaveAsNativeHost
    {
        public bool IsWindow(IntPtr handle) => PioneerReportDriver.IsWindow(handle);

        public bool IsVisible(IntPtr handle) => IsWindowVisible(handle);

        public bool IsChildOf(IntPtr parent, IntPtr child) => IsChild(parent, child);

        public int ProcessIdOf(IntPtr handle)
        {
            GetWindowThreadProcessId(handle, out var pid);
            return (int)pid;
        }

        public string ClassOf(IntPtr handle)
        {
            var sb = new StringBuilder(256);
            GetClassName(handle, sb, sb.Capacity);
            return sb.ToString();
        }

        public bool IsForeground(IntPtr handle) => handle != IntPtr.Zero && GetForegroundWindow() == handle;

        public bool SetText(IntPtr edit, string text)
        {
            try
            {
                return SendMessageTimeoutSetText(edit, WM_SETTEXT, IntPtr.Zero, text, SMTO_ABORTIFHUNG, SendMessageTimeoutMs, out _) != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }

        public string? GetText(IntPtr edit)
        {
            try
            {
                var buffer = new StringBuilder(2048);
                var sent = SendMessageTimeoutGetText(edit, WM_GETTEXT, (IntPtr)buffer.Capacity, buffer, SMTO_ABORTIFHUNG, SendMessageTimeoutMs, out _);
                return sent == IntPtr.Zero ? null : buffer.ToString();
            }
            catch
            {
                return null;
            }
        }

        public bool ClickButton(IntPtr button)
        {
            try { return PostMessage(button, BM_CLICK, IntPtr.Zero, IntPtr.Zero); }
            catch { return false; }
        }

        public bool PostClose(IntPtr handle)
        {
            try { return PostMessage(handle, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); }
            catch { return false; }
        }

        public bool BringToForeground(IntPtr handle)
        {
            try
            {
                BringHandleToForeground(handle);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool FocusControl(IntPtr dialog, IntPtr control)
        {
            try
            {
                // WM_NEXTDLGCTL with lParam LOWORD true: the dialog manager moves focus to exactly that control.
                if (!PostMessage(dialog, WM_NEXTDLGCTL, control, (IntPtr)1)) return false;
                return WaitUntilSync(() => IsFocused(control), TimeSpan.FromSeconds(1), PollInterval);
            }
            catch
            {
                return false;
            }
        }

        public bool IsFocused(IntPtr control)
        {
            try
            {
                var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
                var threadId = GetWindowThreadProcessIdRaw(control);
                return threadId != 0 && GetGUIThreadInfo(threadId, ref info) && info.hwndFocus == control;
            }
            catch
            {
                return false;
            }
        }

        public bool SelectAllKeys()
        {
            try
            {
                Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
                Thread.Sleep(100);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool TypeCharacter(char character)
        {
            try
            {
                return NativeInput.TypeKeystrokes(character.ToString(), (int)NativeInput.KeystrokeCharDelay.TotalMilliseconds);
            }
            catch
            {
                return false;
            }
        }

        public bool SendAltS()
        {
            try
            {
                Keyboard.TypeSimultaneously(VirtualKeyShort.ALT, VirtualKeyShort.KEY_S);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool SendAltF4()
        {
            try
            {
                Keyboard.TypeSimultaneously(VirtualKeyShort.ALT, VirtualKeyShort.F4);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool WaitUntil(Func<bool> condition, TimeSpan timeout) => WaitUntilSync(condition, timeout, PollInterval);
    }

    private static string SafeControlTypeName(AutomationElement element)
    {
        try { return element.ControlType.ToString(); }
        catch { return string.Empty; }
    }

    private static string SafeAutomationId(AutomationElement element)
    {
        try { return element.AutomationId ?? string.Empty; }
        catch { return string.Empty; }
    }

    /// <summary>
    /// "If duplicate, overwrite": answers a Pioneer-owned "already exists,
    /// replace it?" prompt (other than the Save As dialog itself, class
    /// #32770, recognised by SaveAsDialogMatcher.IsReplacePrompt) by pressing
    /// its Yes button. Any other Pioneer dialog with a Yes button is logged
    /// once and left alone.
    /// </summary>
    private void TryAnswerOverwritePrompt(IntPtr saveAsHandle, HashSet<IntPtr> handled, Action<string> L)
    {
        try
        {
            foreach (var candidate in EnumerateAllTopLevelWindowsForSaveAs())
            {
                if (handled.Contains(candidate.Handle)) continue;
                if (!SaveAsDialogMatcher.IsPossibleOverwritePrompt(candidate, _pioneerProcessId, saveAsHandle)) continue;

                var window = ResolveNativeHandleToElement(candidate.Handle);
                if (window is null) continue;

                var yes = FindDescendantByName(window, "Yes", ControlType.Button) ?? FindDescendantByName(window, "&Yes", ControlType.Button);
                if (yes is null) continue;

                var bodyTexts = window.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(SafeName).ToList();
                if (!SaveAsDialogMatcher.IsReplacePrompt(candidate, saveAsHandle, bodyTexts))
                {
                    L($"Pioneer dialog with a Yes button is not a replace prompt (class='{candidate.ClassName}', title_len={(candidate.Title ?? string.Empty).Length}) - leaving it alone.");
                    handled.Add(candidate.Handle);
                    continue;
                }

                L($"replace prompt found (class='{candidate.ClassName}', title_len={(candidate.Title ?? string.Empty).Length}) - answering Yes; it is tied to our Save As dialog and the target is the file we chose.");
                InvokeWithoutBlocking(yes, "Yes button", L);
                handled.Add(candidate.Handle);
            }
        }
        catch
        {
            // Best-effort - if the prompt is still there at the deadline, the failure log lists it.
        }
    }

    /// <summary>
    /// UIA Invoke on a control that opens a MODAL dialog (the toolbar's
    /// Export to PDF button!) does not return until that dialog is closed -
    /// run on the thread pool and wait a bounded time. Returns true when it
    /// completed successfully OR is still running after the wait (the modal
    /// dialog is up, or Pioneer is still busy with the click and has not shown
    /// it yet); false only when it finished and reported failure. Never
    /// invoked twice. <paramref name="exportClick"/>: this is the export click
    /// itself, so a still-running invoke is kept for the Save As wait's log.
    /// </summary>
    private bool InvokeWithoutBlocking(AutomationElement element, string label, Action<string> L, bool exportClick = false)
    {
        var task = Task.Run(() => SelectOrInvoke(element));

        try
        {
            if (task.Wait(ExportInvokeWait)) return task.Result;
        }
        catch (Exception ex)
        {
            L($"{label}: invoke threw ({ex.GetType().Name}).");
            return false;
        }

        // Still running means Pioneer has not returned from the click yet: either its
        // dialog is up, or it is still busy and has shown nothing so far. The Save As
        // wait tells the two apart (see SaveAsWaitClock) and logs this task's state.
        if (exportClick) _exportInvokeTask = task;
        L($"{label}: invoke still running after {ExportInvokeWait.TotalSeconds:0}s (Pioneer has not returned from the click: its dialog is open, or it is still busy - continuing without waiting for it).");
        return true;
    }

    /// <summary>For the log only: whether the export click's UIA invoke has returned.</summary>
    private string ExportInvokeState()
    {
        var task = _exportInvokeTask;
        if (task is null) return "not pending";
        if (!task.IsCompleted) return "still running";
        return task.Status == TaskStatus.RanToCompletion ? (task.Result ? "returned ok" : "returned failure") : "faulted";
    }

    /// <summary>
    /// True when Pioneer's main window answers a WM_NULL within PioneerProbeTimeoutMs,
    /// i.e. its UI thread is pumping messages (a modal dialog loop does; a long
    /// export does not). True as well when there is nothing to probe, so an
    /// unknown state never lengthens the wait.
    /// </summary>
    private bool IsPioneerResponding()
    {
        try
        {
            var handle = _exportMainHandle;
            if (handle == IntPtr.Zero || !IsWindow(handle)) return true;
            return SendMessageTimeoutProbe(handle, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, PioneerProbeTimeoutMs, out _) != IntPtr.Zero;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Never leave Pioneer stuck on a Save As box: SaveAsActions.CancelDialog presses the
    /// confirmed dialog's own Cancel button, then WM_CLOSE to the same handle, each only
    /// after re-checking the handle is still a window of the pid and class it was confirmed with.
    /// </summary>
    private void CancelSaveAsDialog(SaveAsDialogMatch dialog, Action<string> log)
    {
        var result = SaveAsActions.CancelDialog(new NativeSaveAsHost(), dialog.Candidate, dialog.CancelButtonHandle, SaveAsCancelConfirmTimeout, m => log(SaveAsCandidateLog.Prefix + m));
        if (result == SaveAsCancelResult.StillOpen) _unsafeToContinue = true;
    }

    /// <summary>
    /// Everything the next round needs when the dialog was not found / did
    /// not finish: every top-level window (title, class, pid, owner,
    /// visibility - titles of non-Pioneer windows by length only), then the
    /// control ids inside up to three Pioneer-related standard dialogs
    /// (control type / AutomationId / class only - no control names or values).
    /// </summary>
    private void LogSaveAsInventory(IReadOnlyList<SaveAsCandidate> all, Action<string> log)
    {
        var pioneerRelated = all.Count(c => SaveAsDialogMatcher.BelongsToPioneer(c, _pioneerProcessId));
        log($"{SaveAsCandidateLog.Prefix}inventory: {all.Count} top-level windows, {pioneerRelated} Pioneer-related by pid/owner (pid={_pioneerProcessId}); listing up to {MaxSaveAsInventoryLines}, Pioneer-related first:");
        foreach (var line in SaveAsCandidateLog.FormatAll(all, _pioneerProcessId, MaxSaveAsInventoryLines))
        {
            log(line);
        }

        var dialogs = all
            .Where(c => c.IsVisible
                        && SaveAsDialogMatcher.BelongsToPioneer(c, _pioneerProcessId)
                        && SaveAsDialogMatcher.IsDialogClass(c.ClassName))
            .Take(3);

        foreach (var dialog in dialogs)
        {
            try
            {
                var window = ResolveNativeHandleToElement(dialog.Handle);
                if (window is null) continue;

                log($"{SaveAsCandidateLog.Prefix}  controls in 0x{dialog.Handle.ToInt64():X}:");
                var controls = window.FindAllDescendants(cf =>
                    cf.ByControlType(ControlType.Edit).Or(cf.ByControlType(ControlType.ComboBox)).Or(cf.ByControlType(ControlType.Button)));
                foreach (var control in controls.Take(40))
                {
                    log($"{SaveAsCandidateLog.Prefix}    {SafeControlTypeName(control)} id='{SafeAutomationId(control)}' class='{SafeClassName(control)}' name_len={SafeName(control).Length}");
                }
            }
            catch
            {
                // Best-effort diagnostics only.
            }
        }
    }

    /// <summary>
    /// Review fix (safety blocker 2), generalized (W-T92 date-entry review
    /// fix - non-blocking item): the shared WM_CLOSE-primary/Alt+F4-fallback
    /// close logic, originally inline in ClosePreview only. Never blindly
    /// Alt+F4s "whatever is currently focused" - primary path is a
    /// WM_CLOSE posted straight to <paramref name="handle"/>'s own HWND
    /// (targeted, works regardless of focus); Alt+F4 is only ever used as
    /// a last-resort fallback, and only when PreviewCloseDecision confirms
    /// the OS foreground window IS that exact handle right now. Now also
    /// used by TryFindFallbackPreviewWindow to safely dismiss an unexpected
    /// (non-preview) window that appeared after F12, without risking
    /// Alt+F4 landing on whatever else is focused.
    /// </summary>
    private void TryCloseWindowSafely(IntPtr handle, Action<string> log, string windowLabel)
    {
        if (handle == IntPtr.Zero || !IsWindow(handle)) return;

        var primaryCloseSucceeded = false;
        try
        {
            primaryCloseSucceeded = PostMessage(handle, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            primaryCloseSucceeded = false;
        }

        if (primaryCloseSucceeded) return;

        var foreground = GetForegroundWindow();
        if (IsWindow(handle) && PreviewCloseDecision.ShouldFallBackToAltF4(primaryCloseSucceeded, handle, foreground))
        {
            try
            {
                Keyboard.TypeSimultaneously(VirtualKeyShort.ALT, VirtualKeyShort.F4);
            }
            catch
            {
                // Best-effort only - see each caller's own doc for why a
                // window left open here isn't itself a failed report.
            }
        }
        else
        {
            log($"Could not confirm {windowLabel} to close it safely - leaving it open rather than risk closing the wrong window.");
        }
    }

    /// <summary>
    /// Closes the SPECIFIC preview window captured by IsPreviewReady
    /// (_previewWindowHandle) - never "whatever is focused". WM_CLOSE to that
    /// HWND first (after IsWindow and a check that it is a Pioneer-process
    /// window); Alt+F4 only if it is STILL open after the confirm timeout AND
    /// still the foreground window. See PreviewCloser. Returns the outcome.
    /// </summary>
    private PreviewCloseOutcome ClosePreview(Action<string> log)
    {
        var handle = _previewWindowHandle;
        var outcome = PreviewCloser.Close(new NativeSaveAsHost(), handle, _pioneerProcessId, PreviewCloseConfirmTimeout, m => log(SaveAsCandidateLog.Prefix + m));

        _previewWindowElement = null;
        _previewWindowHandle = IntPtr.Zero;
        return outcome;
    }

    /// <summary>
    /// Round 8: ClosePreview plus a logged result; a still-open preview gets
    /// a window inventory. Returns true only when the preview is confirmed
    /// closed (or was already gone).
    /// </summary>
    private bool ClosePreviewAndConfirm(Action<string> log)
    {
        void L(string message) => log(SaveAsCandidateLog.Prefix + message);

        if (_previewWindowHandle == IntPtr.Zero)
        {
            L("preview window handle unknown - nothing to close.");
            return false;
        }

        switch (ClosePreview(log))
        {
            case PreviewCloseOutcome.ClosedByMessage:
                L("report preview closed (WM_CLOSE, confirmed).");
                return true;
            case PreviewCloseOutcome.ClosedByAltF4:
                L("report preview closed (Alt+F4, confirmed).");
                return true;
            case PreviewCloseOutcome.AlreadyClosed:
                L("report preview was already closed.");
                return true;
            default:
                L("report preview STILL open - leaving it. Windows now open:");
                LogSaveAsInventory(EnumerateAllTopLevelWindowsForSaveAs(), log);
                return false;
        }
    }
}
