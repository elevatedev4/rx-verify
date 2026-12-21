using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using RxVerifyOverlay.Diagnose;
using Xunit;

namespace RxVerifyOverlay.Tests.Diagnose;

/// <summary>
/// Diagnose capture over fake window/UIA trees whose titles, names, values, ids and paths are
/// synthetic patient-like strings. None of them (nor any 3+ character piece of them) may
/// reach the capture output. Synthetic data only.
/// </summary>
public class DiagnoseCaptureTests
{
    private static DiagnoseCaptureResult Capture(FakeSource src, CancellationToken ct = default) =>
        new DiagnoseCapture(src, FakeSource.PioneerNames).Run(ct);

    [Fact]
    public void NoFakePatientStringOrPieceOfOneAppearsInTheCapture()
    {
        var result = Capture(FakeSource.Build());
        var text = string.Join("\n", result.Lines);

        Assert.True(result.Lines.Count > 20); // the trees were really walked, not skipped
        Fakes.AssertNoLeak(text, "capture lines");
    }

    [Fact]
    public void TitlesAndUiaTextBecomeTheirLengthOnly()
    {
        var text = string.Join("\n", Capture(FakeSource.Build()).Lines);

        // Main window caption "DOE, JANE - Rx 1234567" is 22 chars.
        Assert.Contains("title=<hidden, 22 chars>", text);
        // A grid cell's Name/Value/HelpText/ItemStatus: 9 / 14 / 10 / 31.
        Assert.Contains("name=<hidden, 9 chars> value=<hidden, 14 chars> help=<hidden, 10 chars> status=<hidden, 31 chars>", text);
        // Save As caption "Save As - C:\Users\X\Downloads\report.pdf" is 41 chars.
        Assert.Contains("title=<hidden, 41 chars>", text);
    }

    [Fact]
    public void IdsFollowRuleFour()
    {
        var text = string.Join("\n", Capture(FakeSource.Build()).Lines);

        Assert.Contains("id=MainForm ", text);
        Assert.Contains("id=gridResults ", text);
        Assert.Contains("id=btnSave ", text);
        Assert.Contains("id=txtPatient ", text);
        Assert.Contains("id=<hidden id, 10 chars>", text);   // "Rx 1234567"
        Assert.Contains("id=<hidden id, 14 chars>", text);   // "DOB 01/02/1960"
        Assert.Contains("id=<hidden id, 31 chars>", text);   // the path
        Assert.Contains("id=<hidden id, 13 chars>", text);   // "row_DOE, JANE"
        Assert.Contains("id=<hidden id, 4 chars>", text);    // Save As File name box, id "1001"
    }

    [Fact]
    public void EveryVisibleTopLevelWindowIsListedWithItsFacts()
    {
        var result = Capture(FakeSource.Build());
        var windows = result.Lines.Where(l => l.StartsWith("W 0x", StringComparison.Ordinal)).ToList();

        Assert.Equal(3, windows.Count);
        Assert.Equal(3, result.WindowCount);

        var main = Assert.Single(windows, l => l.StartsWith("W 0x2A0 ", StringComparison.Ordinal));
        Assert.Contains("proc=PioneerPharmacy pid=4100", main);
        Assert.Contains("belongsTo=none", main);
        Assert.Contains("bounds=10,20,800x600", main);
        Assert.Contains("enabled=yes fg=no walk=yes", main);

        var saveAs = Assert.Single(windows, l => l.StartsWith("W 0x2B0 ", StringComparison.Ordinal));
        Assert.Contains("class=#32770", saveAs);
        Assert.Contains("proc=chrome pid=7200", saveAs);   // a shell dialog hosted in another process
        Assert.Contains("belongsTo=0x2A0 pid=4100", saveAs);
        Assert.Contains("fg=yes walk=yes", saveAs);

        var other = Assert.Single(windows, l => l.StartsWith("W 0x2C0 ", StringComparison.Ordinal));
        Assert.Contains("walk=no", other);
    }

    [Fact]
    public void OnlyPioneerWindowsAndWindowsOwnedByThemAreWalked()
    {
        var result = Capture(FakeSource.Build());
        var trees = result.Lines.Where(l => l.StartsWith("TREE ", StringComparison.Ordinal)).ToList();

        Assert.Equal(2, result.WalkedWindowCount);
        Assert.Contains("TREE 0x2A0", trees);
        Assert.Contains("TREE 0x2B0", trees);
        Assert.DoesNotContain("TREE 0x2C0", trees);
    }

    [Fact]
    public void TheForegroundDialogIsWalkedBeforeThePioneerMainWindow()
    {
        var trees = Capture(FakeSource.Build()).Lines.Where(l => l.StartsWith("TREE ", StringComparison.Ordinal)).ToList();
        Assert.Equal(new[] { "TREE 0x2B0", "TREE 0x2A0" }, trees);
    }

    [Fact]
    public void AWindowOwnedByAnOwnerOfAPioneerWindowIsStillWalked()
    {
        var src = FakeSource.Build();
        // chain: popup (other process) -> Save As (other process) -> Pioneer main
        src.AddTop(new FakeWindow { Hwnd = 0x2D0, Pid = FakeSource.OtherPid, Owner = 0x2B0, Class = "#32770", Title = Fakes.FakeName, Uia = new FakeNode { ControlType = "Window" } });

        var text = string.Join("\n", Capture(src).Lines);
        Assert.Contains("TREE 0x2D0", text);
    }

    [Fact]
    public void ChildWindowsAreWalkedWithDepthAndDisabledFlag()
    {
        var lines = Capture(FakeSource.Build()).Lines;

        Assert.Contains(lines, l => l.StartsWith("1 WindowsForms10.EDIT.app.0.141b42a_r6_ad1 0x2A8 title=<hidden, 14 chars> b=30,40,200x24 kids=1", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("2 ScrollBar 0x2A9 title=<hidden, 31 chars>", StringComparison.Ordinal) && l.Contains(" dis "));
    }

    [Fact]
    public void UiaNodesCarryTypeClassBoundsFlagsChildCountAndPatterns()
    {
        var lines = Capture(FakeSource.Build()).Lines;

        var save = Assert.Single(lines, l => l.Contains("id=btnSave"));
        Assert.StartsWith("1 Button ", save);
        Assert.Contains("class=WindowsForms10.STATIC.app.0.141b42a_r6_ad1", save);
        Assert.Contains("b=5,6,70x22", save);
        Assert.Contains(" dis", save);
        Assert.Contains("kids=0", save);
        Assert.Contains("pat=Invoke", save);

        var grid = Assert.Single(lines, l => l.Contains("id=gridResults"));
        Assert.Contains("kids=4", grid);
        Assert.Contains("pat=Grid,Table,Selection", grid);

        Assert.Contains(lines, l => l.Contains(" off ") || l.Contains(" off name="));
    }

    [Fact]
    public void DepthIsCappedAtTwelveLevels()
    {
        var src = new FakeSource();
        src.Processes[FakeSource.PioneerPid] = "PioneerRx";
        var w = src.AddTop(new FakeWindow { Hwnd = 0x300, Pid = FakeSource.PioneerPid });
        var root = new FakeNode { ControlType = "Window" };
        w.Uia = root;
        var cur = root;
        for (var i = 1; i <= 20; i++) cur = cur.Add(new FakeNode { ControlType = "Pane" });

        var lines = Capture(src).Lines;
        var uia = lines.SkipWhile(l => !l.StartsWith("UIA", StringComparison.Ordinal)).Skip(1).ToList();

        Assert.Equal(DiagnoseCapture.MaxDepth + 1, uia.Count(l => l.Length > 0 && char.IsDigit(l[0]))); // depths 0..12
        Assert.Contains(uia, l => l.StartsWith("12 Pane", StringComparison.Ordinal) && l.Contains("(depth cap)"));
        Assert.DoesNotContain(uia, l => l.StartsWith("13 ", StringComparison.Ordinal));
    }

    [Fact]
    public void NodesAreCappedAtThreeThousandPerTree()
    {
        var src = new FakeSource();
        src.Processes[FakeSource.PioneerPid] = "PioneerRx";
        var w = src.AddTop(new FakeWindow { Hwnd = 0x300, Pid = FakeSource.PioneerPid });
        var root = new FakeNode { ControlType = "Window" };
        w.Uia = root;
        for (var i = 0; i < 3500; i++) root.Add(new FakeNode { ControlType = "ListItem", Name = Fakes.FakeName });

        var result = Capture(src);
        var nodeLines = result.Lines.Count(l => l.Contains("ListItem") || l.StartsWith("0 Window", StringComparison.Ordinal));

        Assert.Equal(DiagnoseCapture.MaxNodes, nodeLines);
        Assert.Contains(result.Lines, l => l.StartsWith("(node cap 3000 reached", StringComparison.Ordinal));
        Assert.Equal(1, result.Lines.Count(l => l.StartsWith("(node cap", StringComparison.Ordinal))); // noted once
    }

    [Fact]
    public void Win32ChildNodesAreCappedToo()
    {
        var src = new FakeSource();
        src.Processes[FakeSource.PioneerPid] = "PioneerRx";
        var w = src.AddTop(new FakeWindow { Hwnd = 0x300, Pid = FakeSource.PioneerPid });
        for (var i = 0; i < 3200; i++) src.AddChild(w, new FakeWindow { Hwnd = 0x1000 + i, Pid = FakeSource.PioneerPid, Class = "Edit" });

        var result = Capture(src);

        Assert.Equal(DiagnoseCapture.MaxNodes, result.Lines.Count(l => l.StartsWith("1 Edit ", StringComparison.Ordinal)));
        Assert.Contains(result.Lines, l => l.StartsWith("(node cap 3000 reached", StringComparison.Ordinal));
    }

    [Fact]
    public void ProcessNameMatchingIsCaseInsensitive()
    {
        var src = FakeSource.Build();
        src.Processes[FakeSource.PioneerPid] = "pioneerpharmacy";
        Assert.Equal(2, Capture(src).WalkedWindowCount);
    }

    [Fact]
    public void ACancelledCaptureStopsAndSaysSo()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = Capture(FakeSource.Build(), cts.Token);

        Assert.True(result.Stopped);
        Assert.Contains(result.Lines, l => l.StartsWith("(capture stopped early", StringComparison.Ordinal));
        Assert.Equal(3, result.Lines.Count(l => l.StartsWith("W 0x", StringComparison.Ordinal))); // the window list is still complete
    }

    [Fact]
    public void AFailingPropertyReadDoesNotAbortTheCapture()
    {
        var src = FakeSource.Build();
        src.Windows[0x2A0].Uia = new ThrowingNode();

        var result = Capture(src);

        Assert.Contains(result.Lines, l => l.StartsWith("TREE 0x2B0", StringComparison.Ordinal));
        Assert.Contains(result.Lines, l => l.StartsWith("0 ? ", StringComparison.Ordinal)); // unreadable type prints as ?
    }

    [Fact]
    public void ADesktopWithNoPioneerWalksNothingButStillListsWindows()
    {
        var src = FakeSource.Build();
        src.Processes[FakeSource.PioneerPid] = "notepad";

        var result = Capture(src);

        Assert.Equal(0, result.WalkedWindowCount);
        Assert.Equal(3, result.Lines.Count(l => l.StartsWith("W 0x", StringComparison.Ordinal)));
        Assert.DoesNotContain(result.Lines, l => l.StartsWith("TREE", StringComparison.Ordinal));
    }

    private static FakeNode DateControlRoot(FakeSource src, params string[] ids)
    {
        var root = new FakeNode { ControlType = "Window", AutomationId = "MainForm" };
        src.Windows[0x2A0].Uia = root;
        foreach (var id in ids)
            root.Add(new FakeNode { ControlType = "Edit", AutomationId = id, Name = Fakes.FakeDob, Value = Fakes.FakeDob });
        return root;
    }

    [Fact]
    public void DateControlSummaryReportsWhichExpectedIdsWereFound()
    {
        var src = FakeSource.Build();
        DateControlRoot(src, "uxWrittenDate", "uxExpirationDate");

        var result = Capture(src);

        Assert.Contains(result.Lines, l =>
            l.StartsWith("DATE CONTROLS", StringComparison.Ordinal) &&
            l.Contains("uxWrittenDate=found") &&
            l.Contains("uxExpirationDate=found") &&
            l.Contains("uxAvailableDate=NOT FOUND"));
    }

    [Fact]
    public void DateControlSummaryMarksAllThreeFoundWhenPresent()
    {
        var src = FakeSource.Build();
        DateControlRoot(src, "uxWrittenDate", "uxExpirationDate", "uxAvailableDate");

        var summary = Capture(src).Lines.Single(l => l.StartsWith("DATE CONTROLS", StringComparison.Ordinal));

        Assert.Contains("uxAvailableDate=found", summary);
        Assert.DoesNotContain("NOT FOUND", summary);
    }

    [Fact]
    public void DateLikeIdsListsTheRealIdWhenTheGuessIsWrong()
    {
        var src = FakeSource.Build();
        DateControlRoot(src, "uxExpirationDate", "uxFillAvailableDate", "txtOther");

        var result = Capture(src);
        var ids = result.Lines.Single(l => l.StartsWith("DATE-LIKE IDS:", StringComparison.Ordinal));

        Assert.Contains("uxFillAvailableDate", ids);
        Assert.Contains("uxExpirationDate", ids);
        Assert.DoesNotContain("txtOther", ids);
        Assert.Contains(result.Lines, l => l.StartsWith("DATE CONTROLS", StringComparison.Ordinal) && l.Contains("uxAvailableDate=NOT FOUND"));
    }

    [Fact]
    public void DateControlSummaryCarriesIdsOnlyAndSitsAheadOfTheTrees()
    {
        var src = FakeSource.Build();
        // Hostile ids are hidden by the sanitizer, so they can never reach the date-like list.
        DateControlRoot(src, "uxWrittenDate", Fakes.FakeDob + " date", "date " + Fakes.FakeName);

        var result = Capture(src);
        var summary = result.Lines.Where(l => l.StartsWith("DATE", StringComparison.Ordinal)).ToList();

        Assert.Equal(2, summary.Count);
        Fakes.AssertNoLeak(string.Join("\n", summary), "date control summary");
        Assert.DoesNotContain("<hidden", summary[1]);
        var lines = result.Lines.ToList();
        Assert.True(lines.IndexOf(summary[0]) < lines.FindIndex(l => l.StartsWith("TREE", StringComparison.Ordinal)));
    }

    [Fact]
    public void DateControlSummaryIsStillPresentWhenNothingIsWalked()
    {
        var src = FakeSource.Build();
        src.Processes[FakeSource.PioneerPid] = "notepad";

        var result = Capture(src);

        Assert.Contains(result.Lines, l => l.StartsWith("DATE CONTROLS", StringComparison.Ordinal) && l.Contains("uxExpirationDate=NOT FOUND"));
        Assert.Contains("DATE-LIKE IDS: (none)", result.Lines);
        Assert.Contains("NDC CONTROLS (AutomationIds only): none found", result.Lines);
    }

    [Fact]
    public void NdcControlLineSaysNoneFoundWhenThePanelHasNoNdcLikeId()
    {
        var src = FakeSource.Build();
        DateControlRoot(src, "uxWrittenDate", "txtOther");

        Assert.Contains("NDC CONTROLS (AutomationIds only): none found", Capture(src).Lines);
    }

    [Fact]
    public void NdcControlLineListsNdcLikeIdsAndNothingElse()
    {
        var src = FakeSource.Build();
        DateControlRoot(src, "uxWrittenDate", "uxNdc", "uxDispensedNdcUpc", "txtOther", Fakes.FakeDob + " ndc");

        var result = Capture(src);
        var line = result.Lines.Single(l => l.StartsWith("NDC CONTROLS", StringComparison.Ordinal));

        Assert.Equal("NDC CONTROLS (AutomationIds only): found uxDispensedNdcUpc uxNdc", line);
        Fakes.AssertNoLeak(line, "ndc control line");
        var lines = result.Lines.ToList();
        Assert.True(lines.IndexOf(line) < lines.FindIndex(l => l.StartsWith("TREE", StringComparison.Ordinal)));
    }

    private sealed class ThrowingNode : IDiagnoseUiaNode
    {
        public string? ControlType => throw new InvalidOperationException("boom");
        public string? ClassName => throw new InvalidOperationException("boom");
        public string? AutomationId => throw new InvalidOperationException("boom");
        public string? Name => throw new InvalidOperationException("boom");
        public string? Value => throw new InvalidOperationException("boom");
        public string? HelpText => throw new InvalidOperationException("boom");
        public string? ItemStatus => throw new InvalidOperationException("boom");
        public bool Enabled => throw new InvalidOperationException("boom");
        public bool Offscreen => throw new InvalidOperationException("boom");
        public DiagRect Bounds => throw new InvalidOperationException("boom");
        public IReadOnlyList<string> Patterns => throw new InvalidOperationException("boom");
        public IReadOnlyList<IDiagnoseUiaNode> Children() => throw new InvalidOperationException("boom");
    }
}
