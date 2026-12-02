using System;
using System.Collections.Generic;
using System.Linq;
using RxVerifyOverlay.Diagnose;

namespace RxVerifyOverlay.Tests.Diagnose;

/// <summary>
/// A fake desktop for the Diagnose tests. Every text it holds (window titles, UIA names,
/// values, ids...) is a SYNTHETIC patient-like string from <see cref="Hostile"/>: none of
/// it may ever appear in a capture, a preview or a payload.
/// </summary>
internal static class Fakes
{
    public const string FakeName = "DOE, JANE";
    public const string FakeRx = "Rx 1234567";
    public const string FakeDob = "DOB 01/02/1960";
    public const string FakePath = @"C:\Users\X\Downloads\report.pdf";

    public static readonly string[] Hostile = { FakeName, FakeRx, FakeDob, FakePath };

    /// <summary>Fails the test if any 3+ character substring (ordinal, case-sensitive) of any hostile string occurs in <paramref name="text"/>.</summary>
    public static void AssertNoLeak(string text, string where)
    {
        foreach (var fake in Hostile)
        {
            for (var len = 3; len <= fake.Length; len++)
            {
                for (var start = 0; start + len <= fake.Length; start++)
                {
                    var piece = fake.Substring(start, len);
                    if (text.Contains(piece, StringComparison.Ordinal))
                        throw new Xunit.Sdk.XunitException($"Leak in {where}: found the {len}-char piece '{piece}' of a fake patient string.");
                }
            }
        }
    }
}

internal sealed class FakeWindow
{
    public long Hwnd;
    public string? Class = "WindowsForms10.Window.8.app.0.141b42a_r6_ad1";
    public string Title = "";
    public int Pid;
    public long Owner;
    public DiagRect Bounds = new(10, 20, 800, 600);
    public bool Enabled = true;
    public bool Visible = true;
    public bool Foreground;
    public List<long> Children = new();
    public IDiagnoseUiaNode? Uia;
}

internal sealed class FakeNode : IDiagnoseUiaNode
{
    public string? ControlType { get; set; } = "Pane";
    public string? ClassName { get; set; } = "WindowsForms10.STATIC.app.0.141b42a_r6_ad1";
    public string? AutomationId { get; set; }
    public string? Name { get; set; }
    public string? Value { get; set; }
    public string? HelpText { get; set; }
    public string? ItemStatus { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Offscreen { get; set; }
    public DiagRect Bounds { get; set; } = new(5, 6, 70, 22);
    public IReadOnlyList<string> Patterns { get; set; } = Array.Empty<string>();
    public List<FakeNode> Kids { get; } = new();
    public Func<string?>? NameThrows { get; set; }

    public IReadOnlyList<IDiagnoseUiaNode> Children() => Kids;

    public FakeNode Add(FakeNode kid) { Kids.Add(kid); return kid; }
}

internal sealed class FakeSource : IDiagnoseSource
{
    public readonly Dictionary<long, FakeWindow> Windows = new();
    public readonly Dictionary<int, string> Processes = new();
    public readonly List<long> TopLevel = new();

    public FakeWindow AddTop(FakeWindow w)
    {
        Windows[w.Hwnd] = w;
        TopLevel.Add(w.Hwnd);
        return w;
    }

    public FakeWindow AddChild(FakeWindow parent, FakeWindow child)
    {
        Windows[child.Hwnd] = child;
        parent.Children.Add(child.Hwnd);
        return child;
    }

    public IReadOnlyList<long> VisibleTopLevelWindows() => TopLevel.Where(h => Windows[h].Visible).ToList();
    public string? WindowClass(long hwnd) => Windows[hwnd].Class;
    public int WindowTitleLength(long hwnd) => Windows[hwnd].Title.Length;
    public int WindowPid(long hwnd) => Windows.TryGetValue(hwnd, out var w) ? w.Pid : 0;
    public long WindowOwner(long hwnd) => Windows.TryGetValue(hwnd, out var w) ? w.Owner : 0;
    public DiagRect WindowBounds(long hwnd) => Windows[hwnd].Bounds;
    public bool WindowEnabled(long hwnd) => Windows[hwnd].Enabled;
    public bool WindowVisible(long hwnd) => Windows[hwnd].Visible;
    public bool IsForeground(long hwnd) => Windows[hwnd].Foreground;
    public string? ProcessName(int pid) => Processes.TryGetValue(pid, out var n) ? n : null;
    public IReadOnlyList<long> ChildWindows(long hwnd) => Windows[hwnd].Children;
    public IDiagnoseUiaNode? UiaRoot(long hwnd) => Windows[hwnd].Uia;

    public const int PioneerPid = 4100;
    public const int OtherPid = 7200;
    public static readonly string[] PioneerNames = { "PioneerPharmacy", "PioneerRx" };

    /// <summary>
    /// A realistic problem screen: Pioneer's main window (with child controls and a UIA tree)
    /// and a Save As dialog OWNED by it (in a non-Pioneer process, like a shell common dialog),
    /// plus an unrelated browser window. Every text anywhere is a hostile fake.
    /// </summary>
    public static FakeSource Build()
    {
        var src = new FakeSource();
        src.Processes[PioneerPid] = "PioneerPharmacy";
        src.Processes[OtherPid] = "chrome";

        var main = src.AddTop(new FakeWindow { Hwnd = 0x2A0, Pid = PioneerPid, Title = Fakes.FakeName + " - " + Fakes.FakeRx, Class = "WindowsForms10.Window.8.app.0.141b42a_r6_ad1" });
        var edit = src.AddChild(main, new FakeWindow { Hwnd = 0x2A8, Pid = PioneerPid, Title = Fakes.FakeDob, Class = "WindowsForms10.EDIT.app.0.141b42a_r6_ad1", Bounds = new DiagRect(30, 40, 200, 24) });
        src.AddChild(edit, new FakeWindow { Hwnd = 0x2A9, Pid = PioneerPid, Title = Fakes.FakePath, Class = "ScrollBar", Enabled = false });

        var mainRoot = new FakeNode
        {
            ControlType = "Window",
            ClassName = "WindowsForms10.Window.8.app.0.141b42a_r6_ad1",
            AutomationId = "MainForm",
            Name = Fakes.FakeName + " - " + Fakes.FakeRx,
            Patterns = new[] { "Window" }
        };
        main.Uia = mainRoot;
        var grid = mainRoot.Add(new FakeNode { ControlType = "DataGrid", AutomationId = "gridResults", Name = Fakes.FakeRx, Patterns = new[] { "Grid", "Table", "Selection" } });
        grid.Add(new FakeNode { ControlType = "DataItem", AutomationId = Fakes.FakeRx, Name = Fakes.FakeName, Value = Fakes.FakeDob, HelpText = Fakes.FakeRx, ItemStatus = Fakes.FakePath, Patterns = new[] { "SelectionItem", "Value" } });
        grid.Add(new FakeNode { ControlType = "DataItem", AutomationId = Fakes.FakeDob, Name = Fakes.FakePath, Offscreen = true });
        grid.Add(new FakeNode { ControlType = "DataItem", AutomationId = Fakes.FakePath, Name = Fakes.FakeDob });
        grid.Add(new FakeNode { ControlType = "DataItem", AutomationId = "row_" + Fakes.FakeName, Name = Fakes.FakeName });
        mainRoot.Add(new FakeNode { ControlType = "Edit", AutomationId = "txtPatient", Name = Fakes.FakeName, Value = Fakes.FakeName, Patterns = new[] { "Value" } });
        mainRoot.Add(new FakeNode { ControlType = "Button", AutomationId = "btnSave", Name = "Save " + Fakes.FakeRx, Enabled = false, Patterns = new[] { "Invoke" } });

        var saveAs = src.AddTop(new FakeWindow { Hwnd = 0x2B0, Pid = OtherPid, Owner = 0x2A0, Title = "Save As - " + Fakes.FakePath, Class = "#32770", Foreground = true, Bounds = new DiagRect(100, 120, 640, 420) });
        saveAs.Uia = new FakeNode { ControlType = "Window", ClassName = "#32770", AutomationId = "", Name = "Save As - " + Fakes.FakePath };
        ((FakeNode)saveAs.Uia).Add(new FakeNode { ControlType = "Edit", ClassName = "Edit", AutomationId = "1001", Name = "File name:", Value = Fakes.FakePath, Patterns = new[] { "Value" } });
        ((FakeNode)saveAs.Uia).Add(new FakeNode { ControlType = "Button", ClassName = "Button", AutomationId = "1", Name = "Save", Patterns = new[] { "Invoke" } });
        src.AddChild(saveAs, new FakeWindow { Hwnd = 0x2B8, Pid = OtherPid, Title = Fakes.FakePath, Class = "DUIViewWndClassName" });

        src.AddTop(new FakeWindow { Hwnd = 0x2C0, Pid = OtherPid, Title = Fakes.FakeName + " - Inbox", Class = "Chrome_WidgetWin_1", Uia = new FakeNode { Name = Fakes.FakeName, ControlType = "Window" } });
        return src;
    }
}
