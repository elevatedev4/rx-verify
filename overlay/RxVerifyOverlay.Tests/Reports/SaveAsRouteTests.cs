using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RxVerifyOverlay.Reports;
using Xunit;

namespace RxVerifyOverlay.Tests.Reports;

/// <summary>
/// 2026-12-02 (Save As not recognised): the second detection route - a Save As
/// dialog that is owned by or hosted inside Pioneer and is not a new top-level
/// window - plus the wait clock and the Pioneer inventory, all on synthetic
/// window trees. Every title, handle and path here is made up; no FlaUI/UIA/Win32.
/// </summary>
public class SaveAsRouteTests
{
    private const int PioneerPid = 1234;
    private const int OtherPid = 9999;
    private const string Dlg = "#32770";
    private const string WinForms = "WindowsForms10.Window.8.app.0.synthetic";

    // Handles of the synthetic desktop.
    private const long Main = 1;
    private const long OtherApp = 2;
    private const long Preview = 3;
    private const long Drawers = 4;
    private const long ReportWindow = 5;
    private const long Panel = 50;
    private const long Dialog = 60;
    private const long FileNameEdit = 613;
    private const long SaveButton = 614;
    private const long CancelButton = 615;

    /// <summary>A synthetic desktop: windows by handle, each with its parent (0 = top-level), and the lists a snapshot is made of.</summary>
    private sealed class Desktop
    {
        private sealed record Node(long Handle, long Parent, string Class, int ControlId, string Text, int Pid, bool Visible);

        private readonly Dictionary<long, Node> _nodes = new();
        public readonly List<SaveAsCandidate> TopLevel = new();
        public readonly List<SaveAsCandidate> Owned = new();
        public readonly List<SaveAsCandidate> Children = new();

        public SaveAsWindowSnapshot Snapshot => new(TopLevel.ToList(), Owned.ToList(), Children.ToList());

        private SaveAsCandidate Add(List<SaveAsCandidate> list, long handle, string title, string cls, int pid, long ownerOrHost, bool visible, long parent)
        {
            _nodes[handle] = new Node(handle, parent, cls, 0, title, pid, visible);
            var ownerPid = ownerOrHost != 0 && _nodes.TryGetValue(ownerOrHost, out var o) ? o.Pid : 0;
            var c = new SaveAsCandidate(title, cls, pid, new IntPtr(handle), new IntPtr(ownerOrHost), ownerPid, visible);
            list.Add(c);
            return c;
        }

        /// <summary>A window the desktop window list returns.</summary>
        public SaveAsCandidate Top(long handle, string title, string cls = WinForms, int pid = PioneerPid, long owner = 0, bool visible = true) =>
            Add(TopLevel, handle, title, cls, pid, owner, visible, parent: 0);

        /// <summary>A window of Pioneer's UI thread that the desktop window list does not return.</summary>
        public SaveAsCandidate OwnedOnly(long handle, string title, string cls = Dlg, int pid = PioneerPid, long owner = Main, bool visible = true) =>
            Add(Owned, handle, title, cls, pid, owner, visible, parent: 0);

        /// <summary>A window hosted inside <paramref name="host"/> (a descendant window).</summary>
        public SaveAsCandidate Hosted(long handle, string title, long host, string cls = Dlg, int pid = PioneerPid, bool visible = true) =>
            Add(Children, handle, title, cls, pid, host, visible, parent: host);

        /// <summary>A plain control inside a window (not a candidate itself).</summary>
        public void Control(long handle, long parent, string cls, int id = 0, string text = "")
        {
            var pid = _nodes.TryGetValue(parent, out var p) ? p.Pid : PioneerPid;
            _nodes[handle] = new Node(handle, parent, cls, id, text, pid, true);
        }

        /// <summary>The controls of a real Windows file dialog, under <paramref name="dialog"/>.</summary>
        public void SaveDialogControls(long dialog, long offset = 0)
        {
            Control(609 + offset, dialog, "ReBarWindow32");
            Control(610 + offset, 609 + offset, "UniversalSearchBand");
            Control(616 + offset, 610 + offset, "Edit");                    // the toolbar's search box
            Control(611 + offset, dialog, "ComboBoxEx32", 1148);
            Control(612 + offset, 611 + offset, "ComboBox", 1148);
            Control(FileNameEdit + offset, 612 + offset, "Edit", 1001);     // File name:
            Control(SaveButton + offset, dialog, "Button", 1, "&Save");
            Control(CancelButton + offset, dialog, "Button", 2, "Cancel");
        }

        public bool IsDescendant(long ancestor, long handle)
        {
            for (var depth = 0; depth < 32 && _nodes.TryGetValue(handle, out var n) && n.Parent != 0; depth++)
            {
                if (n.Parent == ancestor) return true;
                handle = n.Parent;
            }

            return false;
        }

        /// <summary>Every descendant of a window, as EnumChildWindows returns them.</summary>
        public IReadOnlyList<SaveAsChild> ChildrenOf(IntPtr parent) =>
            _nodes.Values
                .Where(n => IsDescendant(parent.ToInt64(), n.Handle))
                .OrderBy(n => n.Handle)
                .Select(n => new SaveAsChild(new IntPtr(n.Handle), new IntPtr(n.Parent), n.Class, n.ControlId, n.Text))
                .ToList();

        public bool Exists(long handle) => _nodes.ContainsKey(handle);
        public string ClassOf(long handle) => _nodes.TryGetValue(handle, out var n) ? n.Class : string.Empty;
        public int PidOf(long handle) => _nodes.TryGetValue(handle, out var n) ? n.Pid : 0;
        public bool VisibleOf(long handle) => _nodes.TryGetValue(handle, out var n) && n.Visible;
    }

    /// <summary>ISaveAsNativeHost over a synthetic desktop: records what was written and clicked, and where.</summary>
    private sealed class DesktopHost : ISaveAsNativeHost
    {
        private readonly Desktop _desktop;
        public readonly Dictionary<long, string> Text = new();
        public readonly List<long> Clicked = new();
        public readonly List<string> Keys = new();
        public IntPtr Foreground = IntPtr.Zero;

        public DesktopHost(Desktop desktop) => _desktop = desktop;

        public bool IsWindow(IntPtr handle) => _desktop.Exists(handle.ToInt64());
        public bool IsVisible(IntPtr handle) => _desktop.VisibleOf(handle.ToInt64());
        public int ProcessIdOf(IntPtr handle) => _desktop.PidOf(handle.ToInt64());
        public string ClassOf(IntPtr handle) => _desktop.ClassOf(handle.ToInt64());
        public bool IsChildOf(IntPtr parent, IntPtr child) => _desktop.IsDescendant(parent.ToInt64(), child.ToInt64());
        public bool IsForeground(IntPtr handle) => Foreground == handle;
        public bool SetText(IntPtr edit, string text) { Text[edit.ToInt64()] = text; return true; }
        public string? GetText(IntPtr edit) => Text.TryGetValue(edit.ToInt64(), out var t) ? t : string.Empty;
        public bool ClickButton(IntPtr button) { Clicked.Add(button.ToInt64()); return true; }
        public bool BringToForeground(IntPtr handle) => false;
        public bool FocusControl(IntPtr dialog, IntPtr control) => false;
        public bool IsFocused(IntPtr control) => false;
        public bool SelectAllKeys() { Keys.Add("Ctrl+A"); return true; }
        public bool TypeCharacter(char character) { Keys.Add("char"); return true; }
        public bool SendAltS() { Keys.Add("Alt+S"); return true; }
        public bool PostClose(IntPtr handle) { Keys.Add("WM_CLOSE"); return true; }
        public bool SendAltF4() { Keys.Add("Alt+F4"); return true; }
        public bool WaitUntil(Func<bool> condition, TimeSpan timeout) => condition();
    }

    private static HashSet<IntPtr> Handles(params long[] handles) => new(handles.Select(h => new IntPtr(h)));

    /// <summary>Pioneer's main window with a hosted panel, and one other application: the desktop just before the export click.</summary>
    private static Desktop BeforeTheClick()
    {
        var d = new Desktop();
        d.Top(Main, "Synthetic Pharmacy System - main");
        d.Top(OtherApp, "Synthetic other application", "OtherAppClass", OtherPid);
        d.Hosted(Panel, string.Empty, Main, WinForms);
        return d;
    }

    private static SaveAsSelection Locate(Desktop d, HashSet<IntPtr> topBaseline, HashSet<IntPtr> pioneerBaseline, params long[] neverTargets) =>
        SaveAsDialogDetector.Locate(d.Snapshot, topBaseline, pioneerBaseline, Handles(neverTargets), PioneerPid, d.ChildrenOf);

    public class NewRouteTests
    {
        [Fact]
        public void ASaveAsDialogHostedInsidePioneerIsFoundAsAChildWindow()
        {
            var d = BeforeTheClick();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();

            // After the click: no new top-level window at all (the 2026-12-02 log), but a dialog hosted inside the main window.
            d.Hosted(Dialog, "Save As", Main);
            d.SaveDialogControls(Dialog);

            Assert.Empty(SaveAsDialogDetector.FindAll(d.Snapshot.TopLevel, top, d.ChildrenOf));

            var selection = Locate(d, top, pioneer, Main);

            Assert.NotNull(selection.Chosen);
            Assert.Equal(new IntPtr(Dialog), selection.Chosen!.Window.Handle);
            Assert.Equal(SaveAsRoute.PioneerChildWindow, selection.Chosen.Route);
            Assert.Equal(new IntPtr(FileNameEdit), selection.Chosen.FileNameEdit.Handle);
            Assert.Equal(new IntPtr(SaveButton), selection.Chosen.SaveButton.Handle);
            Assert.Equal(new IntPtr(CancelButton), selection.Chosen.CancelButton!.Value.Handle);
            Assert.Equal(1, selection.CandidateCount);
            Assert.StartsWith("found as child window of Pioneer", SaveAsRouteText.Describe(selection.Chosen.Route));
        }

        [Fact]
        public void ASaveAsDialogOnlyInPioneersOwnWindowListIsFoundAsAnOwnedWindow()
        {
            var d = BeforeTheClick();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();

            d.OwnedOnly(Dialog, "Save Print Output As");
            d.SaveDialogControls(Dialog);

            var selection = Locate(d, top, pioneer, Main);

            Assert.Equal(new IntPtr(Dialog), selection.Chosen!.Window.Handle);
            Assert.Equal(SaveAsRoute.PioneerOwnedWindow, selection.Chosen.Route);
            Assert.StartsWith("found as owned window of Pioneer", SaveAsRouteText.Describe(selection.Chosen.Route));
        }

        [Fact]
        public void AnOrdinaryNewTopLevelDialogStillUsesTheTopLevelRoute()
        {
            var d = BeforeTheClick();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();

            d.Top(Dialog, "Save As", Dlg, PioneerPid, owner: Main);
            d.SaveDialogControls(Dialog);

            var selection = Locate(d, top, pioneer, Main);

            Assert.Equal(new IntPtr(Dialog), selection.Chosen!.Window.Handle);
            Assert.Equal(SaveAsRoute.TopLevel, selection.Chosen.Route);
            Assert.Equal(1, selection.CandidateCount);
            Assert.Equal("found as a new top-level window", SaveAsRouteText.Describe(selection.Chosen.Route));
        }

        [Fact]
        public void AWindowInBothListsIsJudgedOnceByTheTopLevelRoute()
        {
            var d = BeforeTheClick();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();

            d.Top(Dialog, "Save As", Dlg, PioneerPid, owner: Main);
            d.SaveDialogControls(Dialog);
            d.Owned.Add(d.TopLevel.Last());

            var selection = Locate(d, top, pioneer, Main);

            Assert.Equal(1, selection.CandidateCount);
            Assert.Equal(SaveAsRoute.TopLevel, selection.Chosen!.Route);
        }

        [Fact]
        public void ADialogPageNestedInsideAnAcceptedDialogIsNotASecondCandidate()
        {
            var d = BeforeTheClick();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();

            d.Top(Dialog, "Save As", Dlg, PioneerPid, owner: Main);
            d.SaveDialogControls(Dialog);
            d.Hosted(70, "Save", Dialog);
            d.SaveDialogControls(70, offset: 100);

            var selection = Locate(d, top, pioneer, Main);

            Assert.Equal(new IntPtr(Dialog), selection.Chosen!.Window.Handle);
            Assert.Equal(1, selection.CandidateCount);
        }
    }

    public class SafetyTests
    {
        [Fact]
        public void PioneersMainWindowAndThePreviewAreNeverChosenWhateverTheyLookLike()
        {
            // Worst case on purpose: the preview is a new dialog-class window titled "Save" holding an Edit and a Save button.
            var d = BeforeTheClick();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.Hosted(Preview, "Save", Main);
            d.SaveDialogControls(Preview);
            d.OwnedOnly(77, "Save As");
            d.SaveDialogControls(77, offset: 100);

            Assert.Null(Locate(d, top, pioneer, Main, Preview, 77).Chosen);
            Assert.Empty(SaveAsDialogDetector.FindPioneerHosted(d.Snapshot, pioneer, Handles(Main, Preview, 77), PioneerPid, d.ChildrenOf));

            // Not excluded, they would have qualified - the exclusion is what stopped them.
            Assert.Equal(2, SaveAsDialogDetector.FindPioneerHosted(d.Snapshot, pioneer, Handles(Main), PioneerPid, d.ChildrenOf).Count);
        }

        [Fact]
        public void AWindowThatContainsThePreviewIsNeverChosen()
        {
            var d = BeforeTheClick();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.Hosted(Dialog, "Save As", Main);
            d.SaveDialogControls(Dialog);
            d.Control(Preview, Dialog, WinForms);

            Assert.Null(Locate(d, top, pioneer, Main, Preview).Chosen);
        }

        [Fact]
        public void AHostedDialogThatWasThereBeforeTheClickIsNotNew()
        {
            var d = BeforeTheClick();
            d.Hosted(Dialog, "Save As", Main);
            d.SaveDialogControls(Dialog);
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();

            Assert.Contains(new IntPtr(Dialog), pioneer);
            Assert.Null(Locate(d, top, pioneer, Main).Chosen);

            // No snapshot at all: nothing can be proven new, so nothing is accepted.
            Assert.Null(SaveAsDialogDetector.Locate(d.Snapshot, top, null, Handles(Main), PioneerPid, d.ChildrenOf).Chosen);
        }

        [Fact]
        public void OnlyPioneersOwnProcessCountsOnTheHostedRoute()
        {
            var d = BeforeTheClick();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.Hosted(Dialog, "Save As", Main, pid: OtherPid);
            d.SaveDialogControls(Dialog);

            Assert.Null(Locate(d, top, pioneer, Main).Chosen);
            Assert.Empty(SaveAsDialogDetector.FindPioneerHosted(d.Snapshot, pioneer, Handles(Main), 0, d.ChildrenOf));
        }

        [Theory]
        [InlineData("Save As", WinForms, true)]              // a form, not a dialog-class window
        [InlineData("Synthetic report options", Dlg, true)]  // title not on the allowlist
        [InlineData("", Dlg, true)]                          // untitled dialog page
        [InlineData("Save As", Dlg, false)]                  // hidden
        public void TheHostedRouteAsksForTheSameWindowEvidenceAsTheTopLevelRoute(string title, string cls, bool visible)
        {
            var d = BeforeTheClick();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.Hosted(Dialog, title, Main, cls, visible: visible);
            d.SaveDialogControls(Dialog);

            Assert.Null(Locate(d, top, pioneer, Main).Chosen);
        }

        [Fact]
        public void AHostedDialogWithoutAFileNameBoxOrWithoutSaveIsNotChosen()
        {
            var noEdit = BeforeTheClick();
            var top = noEdit.Snapshot.VisibleTopLevelHandles();
            var pioneer = noEdit.Snapshot.VisibleHandles();
            noEdit.Hosted(Dialog, "Save As", Main);
            noEdit.Control(SaveButton, Dialog, "Button", 1, "&Save");
            noEdit.Control(700, Dialog, "Edit", 7);
            Assert.Null(Locate(noEdit, top, pioneer, Main).Chosen);

            var noSave = BeforeTheClick();
            noSave.Hosted(Dialog, "Save As", Main);
            noSave.Control(FileNameEdit, Dialog, "Edit", 1001);
            noSave.Control(701, Dialog, "Button", 1, "OK");
            Assert.Null(Locate(noSave, top, pioneer, Main).Chosen);
        }

        [Fact]
        public void TwoPioneerCandidatesAreAmbiguousSoNoneIsChosen()
        {
            var d = BeforeTheClick();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.Hosted(Dialog, "Save As", Main);
            d.SaveDialogControls(Dialog);
            d.Hosted(80, "Export", Panel);
            d.SaveDialogControls(80, offset: 100);

            var selection = Locate(d, top, pioneer, Main);

            Assert.Null(selection.Chosen);
            Assert.Equal(2, selection.CandidateCount);
            Assert.Contains("more than one is Pioneer-related", selection.Note);
        }

        [Fact]
        public void ATopLevelPioneerDialogPlusAHostedOneElsewhereIsAmbiguous()
        {
            var d = BeforeTheClick();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.Top(Dialog, "Save As", Dlg, PioneerPid, owner: Main);
            d.SaveDialogControls(Dialog);
            d.Hosted(80, "Save As", Main);
            d.SaveDialogControls(80, offset: 100);

            Assert.Null(Locate(d, top, pioneer, Main).Chosen);
        }

        [Fact]
        public void AnotherApplicationsSaveDialogDoesNotBeatOrBlockPioneersHostedOne()
        {
            var d = BeforeTheClick();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.Top(90, "Save As", Dlg, OtherPid, owner: OtherApp);
            d.SaveDialogControls(90, offset: 200);
            d.Hosted(Dialog, "Save As", Main);
            d.SaveDialogControls(Dialog);

            var selection = Locate(d, top, pioneer, Main);

            Assert.Equal(new IntPtr(Dialog), selection.Chosen!.Window.Handle);
            Assert.Equal(2, selection.CandidateCount);
            Assert.Equal(SaveAsRoute.PioneerChildWindow, selection.Chosen.Route);
        }

        [Fact]
        public void NothingNewMeansNothingChosen()
        {
            var d = BeforeTheClick();
            var selection = Locate(d, d.Snapshot.VisibleTopLevelHandles(), d.Snapshot.VisibleHandles(), Main);

            Assert.Null(selection.Chosen);
            Assert.Equal(0, selection.CandidateCount);
        }

        [Fact]
        public void NeverTargetsRefreshedBeforeTheWaitCoverAReportWindowThatOpenedAfterTheFirstCapture()
        {
            // POS Summary: the first capture is at Alt+O, when only the main window and Search Drawers exist.
            var capturedAtAltO = Handles(Main, Drawers);

            // The report window opens afterwards. Worst case on purpose: it is only in Pioneer's own window
            // list, dialog-class, titled "Save", new since the snapshot, with an Edit and a Save button.
            var d = BeforeTheClick();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.OwnedOnly(ReportWindow, "Save");
            d.SaveDialogControls(ReportWindow);

            // With the list as first captured it would qualify...
            Assert.NotNull(SaveAsDialogDetector.Locate(d.Snapshot, top, pioneer, capturedAtAltO, PioneerPid, d.ChildrenOf).Chosen);

            // ...refreshed with the windows known when the wait begins, it never does.
            var refreshed = SaveAsDialogDetector.RefreshNeverTargets(
                capturedAtAltO, new IntPtr(Main), new IntPtr(ReportWindow), new IntPtr(Drawers));

            Assert.True(Handles(Main, Drawers, ReportWindow).SetEquals(refreshed));
            Assert.Equal(3, refreshed.Count);
            Assert.Null(SaveAsDialogDetector.Locate(d.Snapshot, top, pioneer, refreshed, PioneerPid, d.ChildrenOf).Chosen);
        }

        [Fact]
        public void RefreshingNeverTargetsNeverDropsOneAndIgnoresZeroHandles()
        {
            var refreshed = SaveAsDialogDetector.RefreshNeverTargets(Handles(Main, Preview), IntPtr.Zero, new IntPtr(Preview), IntPtr.Zero);
            Assert.True(Handles(Main, Preview).SetEquals(refreshed));
            Assert.Equal(2, refreshed.Count);

            var fromNothing = SaveAsDialogDetector.RefreshNeverTargets(null, new IntPtr(Main), IntPtr.Zero, new IntPtr(Main));
            Assert.Equal(new[] { new IntPtr(Main) }, fromNothing);

            Assert.Empty(SaveAsDialogDetector.RefreshNeverTargets(null));
        }
    }

    public class WaitClockTests
    {
        private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan Cap = TimeSpan.FromSeconds(180);

        [Fact]
        public void TimeWhilePioneerIsNotRespondingDoesNotUseUpTheBudget()
        {
            var clock = new SaveAsWaitClock(Budget, Cap);

            clock.Add(TimeSpan.FromSeconds(60), pioneerResponding: false);
            Assert.False(clock.Expired);

            clock.Add(TimeSpan.FromSeconds(19), pioneerResponding: true);
            Assert.False(clock.Expired);

            clock.Add(TimeSpan.FromSeconds(1), pioneerResponding: true);
            Assert.True(clock.Expired);
            Assert.Equal(TimeSpan.FromSeconds(20), clock.Responsive);
            Assert.Equal(TimeSpan.FromSeconds(60), clock.Busy);
            Assert.Equal(TimeSpan.FromSeconds(80), clock.Total);
        }

        [Fact]
        public void AResponsivePioneerGetsExactlyTheBudgetAsBefore()
        {
            var clock = new SaveAsWaitClock(Budget, Cap);
            clock.Add(TimeSpan.FromSeconds(19.9), pioneerResponding: true);
            Assert.False(clock.Expired);
            clock.Add(TimeSpan.FromSeconds(0.25), pioneerResponding: true);
            Assert.True(clock.Expired);
        }

        [Fact]
        public void TheWholeWaitIsCappedHoweverLongPioneerStaysBusy()
        {
            var clock = new SaveAsWaitClock(Budget, Cap);
            clock.Add(TimeSpan.FromSeconds(179), pioneerResponding: false);
            Assert.False(clock.Expired);
            clock.Add(TimeSpan.FromSeconds(1), pioneerResponding: false);
            Assert.True(clock.Expired);
        }

        [Fact]
        public void NegativeOrZeroStepsAreIgnoredAndTheDescriptionNamesBothParts()
        {
            var clock = new SaveAsWaitClock(Budget, Cap);
            clock.Add(TimeSpan.FromSeconds(-5), pioneerResponding: true);
            clock.Add(TimeSpan.Zero, pioneerResponding: false);
            Assert.Equal(TimeSpan.Zero, clock.Total);

            clock.Add(TimeSpan.FromSeconds(28), pioneerResponding: false);
            clock.Add(TimeSpan.FromSeconds(20), pioneerResponding: true);
            var text = clock.Describe();
            Assert.Contains("waited 48s", text);
            Assert.Contains("20s with Pioneer responding", text);
            Assert.Contains("28s with Pioneer not responding", text);
        }
    }

    public class InventoryTests
    {
        private const string SyntheticSensitiveTitle = "SYNTHETIC-TITLE-THAT-MUST-NOT-BE-LOGGED 000";

        private static (Desktop Desktop, HashSet<IntPtr> PioneerBaseline) FailingDesktop()
        {
            var d = BeforeTheClick();
            d.Hosted(51, SyntheticSensitiveTitle, Main, "Edit");
            var baseline = d.Snapshot.VisibleHandles();

            // A form titled "Save As" hosted inside Pioneer: it is not dialog-class, so the detector refuses it - the inventory must show it.
            d.Hosted(Dialog, "Save As", Main, WinForms);
            d.Control(700, Dialog, "WindowsForms10.EDIT.app.0.synthetic", 0, SyntheticSensitiveTitle);
            d.Control(701, Dialog, "WindowsForms10.BUTTON.app.0.synthetic", 0, "&Save");
            d.Hosted(52, SyntheticSensitiveTitle, Main, WinForms);
            return (d, baseline);
        }

        private static IReadOnlyList<string> Lines(Desktop d, HashSet<IntPtr> baseline, bool responding = true, string invoke = "still running")
        {
            var picked = SaveAsPioneerInventory.Pick(d.Snapshot, baseline, PioneerPid);
            var rows = picked.Take(SaveAsPioneerInventory.MaxRows)
                .Select(p => new SaveAsPioneerRow(p.Window, p.Kind, d.ChildrenOf(p.Window.Handle))).ToList();
            return SaveAsPioneerInventory.Format(rows, Math.Max(0, picked.Count - rows.Count), d.Snapshot, baseline, PioneerPid, responding, invoke);
        }

        [Fact]
        public void TheInventoryListsPioneersChildWindowsWithClassOwnerAndControls()
        {
            var (d, baseline) = FailingDesktop();
            var lines = Lines(d, baseline);

            var row = Assert.Single(lines, l => l.Contains("hwnd=0x3C "));
            Assert.Contains("pioneer child", row);
            Assert.Contains($"class='{WinForms}'", row);
            Assert.Contains($"ownerPid={PioneerPid}", row);
            Assert.Contains("visible=yes", row);
            Assert.Contains("title='Save As'", row);
            Assert.Contains("in_pre_click_snapshot=no", row);
            Assert.Contains("file_name_edit=no", row);
            Assert.Contains("save_button=no", row);
            Assert.Contains("edit_like_controls=1", row);
            Assert.Contains("any_control_captioned_save=yes", row);
        }

        [Fact]
        public void DialogLikeWindowsComeFirstThenNewOnesThenPioneersVisibleTopLevelWindows()
        {
            var (d, baseline) = FailingDesktop();
            var picked = SaveAsPioneerInventory.Pick(d.Snapshot, baseline, PioneerPid);

            Assert.Equal(new long[] { Dialog, 52, Main }, picked.Select(p => p.Window.Handle.ToInt64()).ToArray());
            Assert.Equal(
                new[] { SaveAsPioneerInventory.KindChild, SaveAsPioneerInventory.KindChild, SaveAsPioneerInventory.KindTopLevel },
                picked.Select(p => p.Kind).ToArray());
        }

        [Fact]
        public void OwnedWindowsAreNamedByHowTheyWereSeen()
        {
            var d = BeforeTheClick();
            var baseline = d.Snapshot.VisibleHandles();
            d.Top(20, "Synthetic owned tool window", WinForms, PioneerPid, owner: Main);
            d.OwnedOnly(21, "Save As", visible: false);
            d.Top(22, "Synthetic helper", "HelperClass", OtherPid, owner: Main);

            var picked = SaveAsPioneerInventory.Pick(d.Snapshot, baseline, PioneerPid).ToDictionary(p => p.Window.Handle.ToInt64(), p => p.Kind);

            Assert.Equal(SaveAsPioneerInventory.KindTopLevel, picked[Main]);
            Assert.Equal(SaveAsPioneerInventory.KindOwned, picked[20]);
            Assert.Equal(SaveAsPioneerInventory.KindOwnedNotInDesktopList, picked[21]);
            Assert.Equal(SaveAsPioneerInventory.KindOwned, picked[22]);
            Assert.False(picked.ContainsKey(OtherApp));
        }

        [Fact]
        public void TitlesAndControlTextNeverReachTheInventory()
        {
            var (d, baseline) = FailingDesktop();
            var all = string.Join("\n", Lines(d, baseline));

            Assert.DoesNotContain("SYNTHETIC-TITLE", all);
            Assert.DoesNotContain("Synthetic Pharmacy System", all);
            Assert.Contains($"title=<hidden, {SyntheticSensitiveTitle.Length} chars>", all);
            Assert.All(Lines(d, baseline), l => Assert.StartsWith(SaveAsPioneerInventory.Prefix, l));
        }

        [Fact]
        public void TheSummaryIsTheLastLineAndCountsEverything()
        {
            var (d, baseline) = FailingDesktop();
            var lines = Lines(d, baseline, responding: false, invoke: "still running");
            var last = lines[^1];

            Assert.Contains($"pioneer summary (pid={PioneerPid})", last);
            Assert.Contains("1 top-level/owned windows (1 visible)", last);
            Assert.Contains("0 owned window(s) missing from the desktop list", last);
            Assert.Contains("4 child windows (4 visible)", last);
            Assert.Contains("new since the export click: 2", last);
            Assert.Contains("dialog-class or Save-titled: 1", last);
            Assert.Contains("main window responding=no", last);
            Assert.Contains("export invoke=still running", last);
        }

        [Fact]
        public void TheRowCountIsCappedAndTheRestIsCounted()
        {
            var d = BeforeTheClick();
            var baseline = d.Snapshot.VisibleHandles();
            for (var i = 0; i < 30; i++) d.Hosted(300 + i, string.Empty, Main, WinForms);

            var lines = Lines(d, baseline);

            Assert.Equal(SaveAsPioneerInventory.MaxRows, lines.Count(l => l.Contains(" hwnd=0x")));
            Assert.Contains(lines, l => l.Contains($"+{31 - SaveAsPioneerInventory.MaxRows} more Pioneer windows of interest not listed"));
            Assert.Contains("new since the export click: 30", lines[^1]);
        }

        [Fact]
        public void AnEmptyInventorySaysSoAndStillEndsWithTheSummary()
        {
            var d = new Desktop();
            d.Top(OtherApp, "Synthetic other application", "OtherAppClass", OtherPid);

            var lines = Lines(d, d.Snapshot.VisibleHandles());

            Assert.Contains(lines, l => l.Contains("no Pioneer window is dialog-class, Save-titled or new since the click"));
            Assert.Contains("pioneer summary", lines[^1]);
        }

        [Fact]
        public void ThePeriodicPioneerStateLineHasCountsAndYesNoOnly()
        {
            var (d, baseline) = FailingDesktop();
            var clock = new SaveAsWaitClock(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(180));
            clock.Add(TimeSpan.FromSeconds(28), pioneerResponding: false);
            clock.Add(TimeSpan.FromSeconds(2), pioneerResponding: true);

            var line = SaveAsCandidateLog.FormatPioneerState(d.Snapshot, baseline, clock, pioneerResponding: false, exportInvokeState: "still running");

            Assert.StartsWith(SaveAsCandidateLog.Prefix + "pioneer state: main window responding=no (not responding for 28s of the 30s waited)", line);
            Assert.Contains("export invoke=still running", line);
            Assert.Contains("owned windows missing from the desktop list: 0 (0 new)", line);
            Assert.Contains("child windows: 4 (2 new since the export click)", line);
            Assert.DoesNotContain("SYNTHETIC", line);
        }
    }

    /// <summary>
    /// The two daily reports go through the same Save As code: Sales Summary by
    /// the financial-report path (preview window, then export) and POS Summary
    /// from Search Drawers (report window, then export). Each is run here from
    /// "window found" to "name written and Save clicked", by both routes.
    /// </summary>
    public class DailyReportSavePathTests
    {
        private static readonly DateTime Day = new(2026, 10, 3);
        private static readonly string Folder = Path.Combine("synthetic-output", "2026-10_EOM reports");

        private static (SaveAsEntryResult Result, DesktopHost Host, List<string> Log) Save(Desktop d, SaveAsDetection found, string path)
        {
            var host = new DesktopHost(d);
            var log = new List<string>();
            var result = SaveAsActions.EnterNameAndSave(host, found.Window, found.FileNameEdit.Handle, found.SaveButton.Handle, path, log.Add);
            return (result, host, log);
        }

        private static void AssertSavedInto(Desktop d, SaveAsDetection found, string path)
        {
            var (result, host, _) = Save(d, found, path);

            Assert.Equal(SaveAsEntryResult.Clicked, result);
            Assert.Equal(new Dictionary<long, string> { [FileNameEdit] = path }, host.Text);
            Assert.Equal(new[] { SaveButton }, host.Clicked);
            Assert.Empty(host.Keys);
        }

        /// <summary>Sales Summary: Pioneer's main window with the report preview as its own top-level window, both there before the export click.</summary>
        private static Desktop SalesSummaryBeforeExport()
        {
            var d = BeforeTheClick();
            d.Top(Preview, "Synthetic report preview", WinForms, PioneerPid, owner: Main);
            d.Hosted(55, string.Empty, Preview, WinForms);
            return d;
        }

        /// <summary>POS Summary: main window, Search Drawers and the "Sales Summary Report" window the export is clicked in.</summary>
        private static (Desktop Desktop, SaveAsCandidate Report) PosSummaryBeforeExport()
        {
            var d = BeforeTheClick();
            d.Top(Drawers, "Synthetic - " + PosSummaryPlan.SearchDrawersTitle, WinForms, PioneerPid, owner: Main);
            var beforeAltO = d.Snapshot.VisibleTopLevelHandles();
            d.Top(ReportWindow, PosSummaryPlan.ReportWindowTitle, WinForms, PioneerPid, owner: Drawers);

            var drawers = PosSummaryPlan.FindSearchDrawers(d.Snapshot.TopLevel, PioneerPid, new IntPtr(Drawers));
            Assert.Equal(new IntPtr(Drawers), drawers!.Value.Handle);
            var report = PosSummaryPlan.FindReportWindow(d.Snapshot.TopLevel, PioneerPid, beforeAltO, Handles(Main, Drawers));
            Assert.Equal(new IntPtr(ReportWindow), report!.Value.Handle);
            return (d, report.Value);
        }

        [Fact]
        public void SalesSummarySavesThroughAnOrdinaryTopLevelSaveAsDialog()
        {
            var d = SalesSummaryBeforeExport();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.Top(Dialog, "Save As", Dlg, PioneerPid, owner: Preview);
            d.SaveDialogControls(Dialog);

            var selection = Locate(d, top, pioneer, Main, Preview);

            Assert.Equal(SaveAsRoute.TopLevel, selection.Chosen!.Route);
            var path = DailySalesPlan.FilePath(Folder, DailyReportKind.Sales, Day);
            Assert.EndsWith("Sales_10-03-26.pdf", path);
            AssertSavedInto(d, selection.Chosen, path);
        }

        [Fact]
        public void SalesSummarySavesThroughASaveAsDialogHostedInsideThePreview()
        {
            var d = SalesSummaryBeforeExport();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.Hosted(Dialog, "Save As", Preview);
            d.SaveDialogControls(Dialog);

            var selection = Locate(d, top, pioneer, Main, Preview);

            Assert.Equal(new IntPtr(Dialog), selection.Chosen!.Window.Handle);
            Assert.Equal(SaveAsRoute.PioneerChildWindow, selection.Chosen.Route);
            AssertSavedInto(d, selection.Chosen, DailySalesPlan.FilePath(Folder, DailyReportKind.Sales, Day));
        }

        [Fact]
        public void PosSummarySavesThroughAnOrdinaryTopLevelSaveAsDialog()
        {
            var (d, report) = PosSummaryBeforeExport();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.Top(Dialog, "Save Print Output As", Dlg, PioneerPid, owner: ReportWindow);
            d.SaveDialogControls(Dialog);

            var selection = Locate(d, top, pioneer, Main, report.Handle.ToInt64(), Drawers);

            Assert.Equal(SaveAsRoute.TopLevel, selection.Chosen!.Route);
            var path = DailySalesPlan.FilePath(Folder, DailyReportKind.Pos, Day);
            Assert.EndsWith("POS_10-03-26.pdf", path);
            AssertSavedInto(d, selection.Chosen, path);
        }

        [Fact]
        public void PosSummarySavesThroughASaveAsDialogHostedInsideTheReportWindow()
        {
            var (d, report) = PosSummaryBeforeExport();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.Hosted(Dialog, "Save As", ReportWindow);
            d.SaveDialogControls(Dialog);

            var selection = Locate(d, top, pioneer, Main, report.Handle.ToInt64(), Drawers);

            Assert.Equal(SaveAsRoute.PioneerChildWindow, selection.Chosen!.Route);
            AssertSavedInto(d, selection.Chosen, DailySalesPlan.FilePath(Folder, DailyReportKind.Pos, Day));
        }

        [Fact]
        public void TheReportWindowsThemselvesAreNeverTheSaveTarget()
        {
            // Nothing new after the click: the report window, Search Drawers and the main window must all be left alone.
            var (d, report) = PosSummaryBeforeExport();
            var selection = Locate(d, d.Snapshot.VisibleTopLevelHandles(), d.Snapshot.VisibleHandles(), Main, report.Handle.ToInt64(), Drawers);

            Assert.Null(selection.Chosen);
            Assert.Equal(0, selection.CandidateCount);
        }

        [Fact]
        public void AHostedDialogThatChangedBeforeTheWriteGetsNothingSent()
        {
            var d = SalesSummaryBeforeExport();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.Hosted(Dialog, "Save As", Preview);
            d.SaveDialogControls(Dialog);
            var found = Locate(d, top, pioneer, Main, Preview).Chosen!;

            // The dialog is gone by the time we write: a different desktop without it.
            var later = SalesSummaryBeforeExport();
            var (result, host, _) = Save(later, found, DailySalesPlan.FilePath(Folder, DailyReportKind.Sales, Day));

            Assert.Equal(SaveAsEntryResult.StaleWindow, result);
            Assert.Empty(host.Text);
            Assert.Empty(host.Clicked);
            Assert.Empty(host.Keys);
        }

        [Fact]
        public void AHostedDialogNeverGetsKeystrokesBecauseItIsNeverTheForegroundWindow()
        {
            var d = SalesSummaryBeforeExport();
            var top = d.Snapshot.VisibleTopLevelHandles();
            var pioneer = d.Snapshot.VisibleHandles();
            d.Hosted(Dialog, "Save As", Preview);
            d.SaveDialogControls(Dialog);
            var found = Locate(d, top, pioneer, Main, Preview).Chosen!;

            var host = new RefusingHost(d);
            var result = SaveAsActions.EnterNameAndSave(
                host, found.Window, found.FileNameEdit.Handle, found.SaveButton.Handle, DailySalesPlan.FilePath(Folder, DailyReportKind.Sales, Day), _ => { });

            Assert.Equal(SaveAsEntryResult.NotForeground, result);
            Assert.Empty(host.Keys);
        }

        /// <summary>A desktop where the direct write does not get through, to prove no key follows on a hosted dialog.</summary>
        private sealed class RefusingHost : ISaveAsNativeHost
        {
            private readonly DesktopHost _inner;
            public List<string> Keys => _inner.Keys;

            public RefusingHost(Desktop desktop) => _inner = new DesktopHost(desktop) { Foreground = new IntPtr(Preview) };

            public bool IsWindow(IntPtr handle) => _inner.IsWindow(handle);
            public bool IsVisible(IntPtr handle) => _inner.IsVisible(handle);
            public int ProcessIdOf(IntPtr handle) => _inner.ProcessIdOf(handle);
            public string ClassOf(IntPtr handle) => _inner.ClassOf(handle);
            public bool IsChildOf(IntPtr parent, IntPtr child) => _inner.IsChildOf(parent, child);
            public bool IsForeground(IntPtr handle) => _inner.IsForeground(handle);
            public bool SetText(IntPtr edit, string text) => false;
            public string? GetText(IntPtr edit) => null;
            public bool ClickButton(IntPtr button) => false;
            public bool BringToForeground(IntPtr handle) => false;
            public bool FocusControl(IntPtr dialog, IntPtr control) => false;
            public bool IsFocused(IntPtr control) => false;
            public bool SelectAllKeys() => _inner.SelectAllKeys();
            public bool TypeCharacter(char character) => _inner.TypeCharacter(character);
            public bool SendAltS() => _inner.SendAltS();
            public bool PostClose(IntPtr handle) => _inner.PostClose(handle);
            public bool SendAltF4() => _inner.SendAltF4();
            public bool WaitUntil(Func<bool> condition, TimeSpan timeout) => condition();
        }
    }
}
