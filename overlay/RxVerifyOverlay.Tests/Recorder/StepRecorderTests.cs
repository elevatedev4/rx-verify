using System;
using System.Collections.Generic;
using System.Linq;
using RxVerifyOverlay.Recorder;
using Xunit;

namespace RxVerifyOverlay.Tests.Recorder;

/// <summary>What a recording may contain: structure only, names only by the label rule, typing and other apps collapsed. Synthetic data only.</summary>
public class StepRecorderTests
{
    private static StepRecorder New(FakeRecorderSource source, bool names = true) =>
        new(source, RecFakes.PioneerNames, names);

    private static List<string> Lines(StepRecorder rec, bool names = true) =>
        rec.Finish().Select(s => s.Render(names)).ToList();

    // ---- scope / what a click records ----

    [Fact]
    public void ClickRecordsStructureOfThePioneerControl()
    {
        var src = new FakeRecorderSource();
        src.Targets[(10, 20)] = RecFakes.Target("MenuItem", id: "mnuTop", name: "Reports",
            ancestors: new[] { RecFakes.Anc("MenuItem", "mnuMain"), RecFakes.Anc("Window", "frmMain") });
        var rec = New(src);

        rec.Process(new RawClick(1500, 10, 20, RecMouseButton.Left));
        var lines = Lines(rec);

        var line = Assert.Single(lines);
        Assert.StartsWith("[00:01.5] click left proc=Pioneer win=WindowsForms10.Window.8.app.0.141b42a_r6_ad1 MenuItem", line);
        Assert.Contains("id=mnuTop", line);
        Assert.Contains("path=Window#frmMain/MenuItem#mnuMain", line);
        Assert.EndsWith("label=\"Reports\"", line);
    }

    [Fact]
    public void RightClickAndDoubleClickAreNamed()
    {
        var src = new FakeRecorderSource();
        src.Targets[(10, 20)] = RecFakes.Target("Button", id: "btnGo", name: "Go");
        src.Targets[(11, 21)] = src.Targets[(10, 20)];
        src.Targets[(300, 300)] = RecFakes.Target("Button", id: "btnOther", name: "Other");
        var rec = New(src);

        rec.Process(new RawClick(1000, 10, 20, RecMouseButton.Right));
        rec.Process(new RawClick(2000, 10, 20, RecMouseButton.Left));
        rec.Process(new RawClick(2200, 11, 21, RecMouseButton.Left)); // second click of a double click
        rec.Process(new RawClick(5000, 300, 300, RecMouseButton.Left));
        var lines = Lines(rec);

        Assert.Equal(3, lines.Count);
        Assert.Contains("click right", lines[0]);
        Assert.Contains("click double", lines[1]);
        Assert.StartsWith("[00:02.0]", lines[1]);
        Assert.Contains("click left", lines[2]);
    }

    [Fact]
    public void WindowEventsRecordProcessClassOwnerAndHideTheTitle()
    {
        var src = new FakeRecorderSource();
        src.Windows[7] = new RecWindowInfo(RecFakes.PioneerPid, "SaveDlgClass", "WindowsForms10.Window.8", true, 31, Array.Empty<int>());
        src.Windows[8] = new RecWindowInfo(RecFakes.PioneerPid, "WindowsForms10.Window.8", null, false, 9, Array.Empty<int>());
        var rec = New(src);

        rec.Process(new RawWindow(100, RecWindowChange.Opened, 7));
        rec.Process(new RawWindow(200, RecWindowChange.Foreground, 8));
        rec.Process(new RawWindow(300, RecWindowChange.Closed, 7));
        var lines = Lines(rec);

        Assert.Equal("[00:00.1] window opened proc=Pioneer class=SaveDlgClass belongsTo=WindowsForms10.Window.8 title=<hidden, 31 chars>", lines[0]);
        Assert.Contains("window foreground", lines[1]);
        Assert.Contains("belongsTo=none title=<hidden, 9 chars>", lines[1]);
        Assert.Contains("window closed", lines[2]);
    }

    [Fact]
    public void OtherAppsAreOneLineWithNoDetail()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Button", id: "btnX", name: "Secret", pid: RecFakes.OtherPid);
        src.Targets[(2, 2)] = RecFakes.Target("Edit", pid: RecFakes.OtherPid);
        src.Targets[(10, 10)] = RecFakes.Target("Button", id: "btnGo", name: "Go");
        src.Focused = RecFakes.Target("Edit", id: "txtBrowser", pid: RecFakes.OtherPid);
        src.Windows[9] = new RecWindowInfo(RecFakes.OtherPid, "Chrome_WidgetWin_1", null, false, 20, Array.Empty<int>());
        var rec = New(src);

        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));
        rec.Process(new RawClick(1100, 2, 2, RecMouseButton.Right));
        rec.Process(new RawKey(1200, "Ctrl+P"));
        rec.Process(new RawTyped(1300));
        rec.Process(new RawWindow(1400, RecWindowChange.Foreground, 9));
        rec.Process(new RawClick(3000, 10, 10, RecMouseButton.Left));
        var lines = Lines(rec);

        Assert.Equal(2, lines.Count);
        Assert.Equal("[00:01.0] activity in another app", lines[0]);
        Assert.Contains("click left proc=Pioneer", lines[1]);
        Assert.DoesNotContain("chrome", string.Join("\n", lines));
        Assert.DoesNotContain("txtBrowser", string.Join("\n", lines));
    }

    [Fact]
    public void PioneerDialogsFileDialogsAndRxVerifyItselfAreRecordedInDetail()
    {
        var src = new FakeRecorderSource();
        // A dialog in another process that a Pioneer window opened.
        src.Targets[(1, 1)] = RecFakes.Target("Button", id: "btnSave", name: "Save", pid: RecFakes.OtherPid, ownerPids: new[] { RecFakes.PioneerPid });
        // A common file dialog (#32770) from some other process.
        src.Targets[(2, 2)] = RecFakes.Target("Button", id: "1", name: "Open", pid: RecFakes.OtherPid, topClass: "#32770");
        // Rx Verify's own window.
        src.Targets[(3, 3)] = RecFakes.Target("Button", id: "ReportsBtn", name: "Reports", pid: RecFakes.SelfPid);
        var rec = New(src);

        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));
        rec.Process(new RawClick(2000, 2, 2, RecMouseButton.Left));
        rec.Process(new RawClick(3000, 3, 3, RecMouseButton.Left));
        var lines = Lines(rec);

        Assert.Equal(3, lines.Count);
        Assert.All(lines, l => Assert.StartsWith("[", l));
        Assert.DoesNotContain(lines, l => l.Contains("another app"));
        Assert.Contains("win=#32770", lines[1]);
        Assert.Contains("proc=RxVerifyOverlay", lines[2]);
    }

    [Fact]
    public void ClicksOnTheStopPillAndTheRecordButtonAreNotRecorded()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Window", id: RecorderIds.Pill, pid: RecFakes.SelfPid);
        src.Targets[(2, 2)] = RecFakes.Target("Button", id: RecorderIds.RecordButton, name: "Stop recording", pid: RecFakes.SelfPid);
        src.Targets[(3, 3)] = RecFakes.Target("Text", pid: RecFakes.SelfPid, topHwnd: 0x999); // the pill's text, found by window
        var rec = new StepRecorder(src, RecFakes.PioneerNames, true, hwnd => hwnd == 0x999);

        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));
        rec.Process(new RawClick(1100, 2, 2, RecMouseButton.Left));
        rec.Process(new RawClick(1200, 3, 3, RecMouseButton.Left));
        rec.Process(new RawWindow(1300, RecWindowChange.Opened, 0x999));

        Assert.Empty(rec.Finish());
    }

    // ---- keys and typing ----

    [Fact]
    public void NamedKeysAreRecordedByNameWithTheFocusedControlType()
    {
        var src = new FakeRecorderSource { Focused = RecFakes.Target("Edit", id: "txtFind") };
        var rec = New(src);

        rec.Process(new RawKey(1000, "Alt+O"));
        rec.Process(new RawKey(2000, "Shift+Tab"));
        rec.Process(new RawKey(3000, "F5"));
        var lines = Lines(rec);

        Assert.Equal(3, lines.Count);
        Assert.Contains("key Alt+O proc=Pioneer", lines[0]);
        Assert.Contains("in Edit id=txtFind", lines[0]);
        Assert.Contains("key Shift+Tab", lines[1]);
        Assert.Contains("key F5", lines[2]);
    }

    [Fact]
    public void ARunOfTypingIsOneLineWithTheCountAndTheControlNotTheText()
    {
        var src = new FakeRecorderSource { Focused = RecFakes.Target("Edit", id: "txtName") };
        var rec = New(src);

        // "jane doe 1234" typed: 13 characters, only counted.
        for (var i = 0; i < RecFakes.FakeTyped.Length; i++) rec.Process(new RawTyped(1000 + i * 80));
        rec.Process(new RawKey(5000, "Enter"));
        var lines = Lines(rec);

        Assert.Equal(2, lines.Count);
        Assert.Equal("[00:01.0] typed 13 chars into Edit id=txtName", lines[0]);
        Assert.Contains("key Enter", lines[1]);
    }

    [Fact]
    public void TypingIntoADifferentControlStartsANewLine()
    {
        var src = new FakeRecorderSource { Focused = RecFakes.Target("Edit", id: "txtFirst") };
        var rec = New(src);

        rec.Process(new RawTyped(1000));
        rec.Process(new RawTyped(1100));
        src.Focused = RecFakes.Target("Edit", id: "txtSecond");
        rec.Process(new RawTyped(1200));
        var lines = Lines(rec);

        Assert.Equal(new[]
        {
            "[00:01.0] typed 2 chars into Edit id=txtFirst",
            "[00:01.2] typed 1 chars into Edit id=txtSecond"
        }, lines);
    }

    [Fact]
    public void AClickEndsATypingRun()
    {
        var src = new FakeRecorderSource { Focused = RecFakes.Target("Edit", id: "txtName") };
        src.Targets[(5, 5)] = RecFakes.Target("Button", id: "btnGo", name: "Go");
        var rec = New(src);

        rec.Process(new RawTyped(1000));
        rec.Process(new RawClick(2000, 5, 5, RecMouseButton.Left));
        rec.Process(new RawTyped(3000));
        var lines = Lines(rec);

        Assert.Equal(3, lines.Count);
        Assert.StartsWith("[00:01.0] typed 1 chars", lines[0]);
        Assert.Contains("click left", lines[1]);
        Assert.StartsWith("[00:03.0] typed 1 chars", lines[2]);
    }

    [Fact]
    public void TypedIntoAControlWithAPatientLikeIdHidesTheId()
    {
        var src = new FakeRecorderSource { Focused = RecFakes.Target("Edit", id: RecFakes.FakeRx) };
        var rec = New(src);

        rec.Process(new RawTyped(1000));
        var line = Assert.Single(Lines(rec));

        Assert.Equal("[00:01.0] typed 1 chars into Edit id=<hidden id, 10 chars>", line);
    }

    // ---- the label rule ----

    [Theory]
    [InlineData("MenuItem", "Reports", true)]
    [InlineData("Button", "Print", true)]
    [InlineData("SplitButton", "Run", true)]
    [InlineData("TabItem", "Summary", false)]       // tab captions can carry a patient or order name
    [InlineData("CheckBox", "Include refills", true)]
    [InlineData("RadioButton", "Detailed", true)]
    [InlineData("Hyperlink", "Help", true)]
    [InlineData("Edit", "Reports", false)]          // not an allowed control type
    [InlineData("DataItem", "Reports", false)]
    [InlineData("Text", "Reports", false)]
    [InlineData("Button", "DOE, JANE", false)]       // comma
    [InlineData("Button", "Rx 1234567", false)]      // 3+ digit run
    [InlineData("Button", "DOB 01/02/1960", false)]  // digits and a date
    [InlineData("Button", "Jan 5/6", false)]         // date-like "/" with short digit runs
    [InlineData("Button", "Page 1", true)]           // short digit run is fine
    [InlineData("Button", @"C:\Users\X\Downloads\report.pdf", false)] // file path
    [InlineData("Button", "jane@example.test", false)]
    [InlineData("Button", "A name that is much longer than forty characters", false)]
    [InlineData("Button", "", false)]
    public void LabelRuleDecidesPerElementAndName(string controlType, string name, bool kept)
    {
        var result = RecorderLabelRule.Keep(true, true, controlType, Array.Empty<RecAncestor>(), name);
        Assert.Equal(kept ? name : null, result);
    }

    [Fact]
    public void LabelRuleKeepsExactly40CharsAndHidesLonger()
    {
        var forty = new string('a', 40);
        Assert.Equal(forty, RecorderLabelRule.Keep(true, true, "Button", Array.Empty<RecAncestor>(), forty));
        Assert.Null(RecorderLabelRule.Keep(true, true, "Button", Array.Empty<RecAncestor>(), forty + "a"));
    }

    [Theory]
    [InlineData("DataGrid")]
    [InlineData("Table")]
    [InlineData("List")]
    [InlineData("Tree")]
    [InlineData("Edit")]
    [InlineData("Document")]
    public void LabelInsideAGridLikeAncestorIsHidden(string ancestorType)
    {
        var ancestors = new[] { RecFakes.Anc("Pane"), RecFakes.Anc(ancestorType), RecFakes.Anc("Window") };
        Assert.Null(RecorderLabelRule.Keep(true, true, "Button", ancestors, "Reports"));
    }

    [Fact]
    public void LabelInsideACustomGridIsHiddenButAPlainCustomIsNot()
    {
        var customGrid = new[] { RecFakes.Anc("Custom", id: "rxGrid1") };
        var customGridByClass = new[] { RecFakes.Anc("Custom", cls: "DevExpress.GridControl") };
        var plainCustom = new[] { RecFakes.Anc("Custom", id: "toolbarHost") };
        Assert.Null(RecorderLabelRule.Keep(true, true, "Button", customGrid, "Reports"));
        Assert.Null(RecorderLabelRule.Keep(true, true, "Button", customGridByClass, "Reports"));
        Assert.Equal("Reports", RecorderLabelRule.Keep(true, true, "Button", plainCustom, "Reports"));
    }

    [Fact]
    public void AllowedMenuLabelIsKeptInTheStep()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("MenuItem", id: "mnuTop", name: "Reports");
        var rec = New(src);

        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));
        var line = Assert.Single(Lines(rec));

        Assert.EndsWith("label=\"Reports\"", line);
    }

    [Fact]
    public void LabelInsideAGridIsHiddenInTheStep()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Button", id: "btnRow", name: "Reports",
            ancestors: new[] { RecFakes.Anc("Table", "grdRx"), RecFakes.Anc("Window") });
        var rec = New(src);

        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));
        var line = Assert.Single(Lines(rec));

        Assert.EndsWith("label=<hidden, 7 chars>", line);
        Assert.DoesNotContain("Reports", line);
    }

    [Fact]
    public void DigitsAndCommasHideTheLabelInTheStep()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Button", name: RecFakes.FakeName);
        src.Targets[(2, 2)] = RecFakes.Target("Button", name: RecFakes.FakeRx);
        var rec = New(src);

        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));
        rec.Process(new RawClick(5000, 2, 2, RecMouseButton.Left));
        var lines = Lines(rec);

        Assert.EndsWith("label=<hidden, 9 chars>", lines[0]);
        Assert.EndsWith("label=<hidden, 10 chars>", lines[1]);
    }

    [Fact]
    public void WithTheBoxOffEveryLabelIsHiddenAndTheNameIsNeverStored()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("MenuItem", id: "mnuTop", name: "Reports");
        var rec = New(src, names: false);

        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));
        var steps = rec.Finish();

        Assert.Null(Assert.Single(steps).KeptLabel);
        // Even if the preview asks for names, a recording made with the box off cannot reveal them.
        Assert.EndsWith("label=<hidden, 7 chars>", steps[0].Render(includeLabels: true));
        Assert.DoesNotContain("Reports", steps[0].Render(true));
    }

    [Fact]
    public void WithTheBoxOnTheRenderCanStillHideNamesLater()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("MenuItem", id: "mnuTop", name: "Reports");
        var rec = New(src, names: true);

        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));
        var step = Assert.Single(rec.Finish());

        Assert.Contains("\"Reports\"", step.Render(true));
        Assert.DoesNotContain("Reports", step.Render(false));
    }

    // ---- no patient-like text anywhere ----

    [Fact]
    public void NoFakePatientTextOrAnyPieceOfItAppearsInAnyStep()
    {
        var src = new FakeRecorderSource();
        src.Processes[RecFakes.PioneerPid] = "Pioneer";
        var hostileAncestors = new[]
        {
            RecFakes.Anc("Edit", RecFakes.FakeName, RecFakes.FakeRx),
            RecFakes.Anc("Table", RecFakes.FakeDob, RecFakes.FakePath),
            RecFakes.Anc("Window", "frmMain")
        };
        // Grid cell and list row names, edit contents, a file path in a dialog, a Rx number as an id, patient text as a class.
        src.Targets[(1, 1)] = RecFakes.Target("DataItem", id: RecFakes.FakeRx, name: RecFakes.FakeName, cls: RecFakes.FakeName, ancestors: hostileAncestors);
        src.Targets[(2, 2)] = RecFakes.Target("Edit", id: RecFakes.FakeDob, name: RecFakes.FakeTyped, cls: RecFakes.FakePath, ancestors: hostileAncestors);
        src.Targets[(3, 3)] = RecFakes.Target("Hyperlink", id: RecFakes.FakePath, name: RecFakes.FakePath, topClass: RecFakes.FakeName);
        src.Targets[(4, 4)] = RecFakes.Target("Button", id: "btnA", name: RecFakes.FakeDob, ancestors: hostileAncestors);
        src.Targets[(5, 5)] = RecFakes.Target("MenuItem", id: "mnuB", name: RecFakes.FakeName);
        src.Targets[(6, 6)] = RecFakes.Target("Text", name: RecFakes.FakeRx, pid: RecFakes.OtherPid, topClass: RecFakes.FakePath);
        src.Focused = RecFakes.Target("Edit", id: RecFakes.FakeName, name: RecFakes.FakeTyped, cls: RecFakes.FakeTyped);
        src.Windows[1] = new RecWindowInfo(RecFakes.PioneerPid, RecFakes.FakeName, RecFakes.FakePath, true, RecFakes.FakeTyped.Length, Array.Empty<int>());
        src.Windows[2] = new RecWindowInfo(RecFakes.OtherPid, RecFakes.FakeRx, null, false, 4, Array.Empty<int>());
        src.Processes[RecFakes.SelfPid] = RecFakes.FakeName; // even a process name is sanitized

        var rec = New(src);
        long t = 1000;
        for (var i = 1; i <= 6; i++)
        {
            rec.Process(new RawClick(t, i, i, RecMouseButton.Left));
            t += 2000;
        }
        foreach (var _ in RecFakes.FakeTyped) rec.Process(new RawTyped(t += 50));
        rec.Process(new RawKey(t += 2000, "Ctrl+P"));
        rec.Process(new RawWindow(t += 2000, RecWindowChange.Opened, 1));
        rec.Process(new RawWindow(t += 2000, RecWindowChange.Foreground, 2));

        foreach (var includeNames in new[] { true, false })
        {
            var steps = rec.Finish();
            var text = string.Join("\n", steps.Select(s => s.Render(includeNames)));
            RecFakes.AssertNoLeak(text, "step list names=" + includeNames);
        }
    }

    [Fact]
    public void ThePathShowsAtMostEightNearestAncestorsAndMarksTheRest()
    {
        var ancestors = Enumerable.Range(0, 10).Select(i => RecFakes.Anc("Pane", "p" + i)).ToList();
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Button", ancestors: ancestors);
        var rec = New(src);

        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));
        var line = Assert.Single(Lines(rec));

        Assert.Contains("path=…/Pane#p7/Pane#p6/Pane#p5/Pane#p4/Pane#p3/Pane#p2/Pane#p1/Pane#p0", line);
        Assert.DoesNotContain("p8", line);
    }

    [Fact]
    public void AFailingSourceBecomesOtherAppActivityAndNeverThrows()
    {
        var src = new FakeRecorderSource { Throw = true };
        var rec = New(src);

        rec.Process(new RawClick(1000, 1, 1, RecMouseButton.Left));
        rec.Process(new RawKey(2000, "Enter"));
        rec.Process(new RawTyped(3000));
        rec.Process(new RawWindow(4000, RecWindowChange.Opened, 5));

        var lines = Lines(rec);
        Assert.Equal(new[] { "[00:01.0] activity in another app" }, lines);
    }

    [Fact]
    public void StepsStopBeingKeptAtTheCapAndSayso()
    {
        var src = new FakeRecorderSource();
        src.Targets[(1, 1)] = RecFakes.Target("Button", id: "btnA", name: "A");
        var rec = New(src);

        for (var i = 0; i < StepRecorder.MaxSteps + 10; i++)
        {
            rec.Process(new RawClick(i * 1000L, 1, 1, i % 2 == 0 ? RecMouseButton.Left : RecMouseButton.Right));
        }

        Assert.True(rec.Capped);
        Assert.Equal(StepRecorder.MaxSteps, rec.Finish().Count);
    }
}
