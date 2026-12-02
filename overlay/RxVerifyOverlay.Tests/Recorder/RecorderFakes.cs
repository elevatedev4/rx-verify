using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using RxVerifyOverlay.Recorder;

namespace RxVerifyOverlay.Tests.Recorder;

/// <summary>
/// Fake desktop and hooks for the Record steps tests. Every text it holds (names, ids, classes,
/// typed text...) is a SYNTHETIC patient-like string: none of it may ever appear in a recording.
/// </summary>
internal static class RecFakes
{
    public const string FakeName = "DOE, JANE";
    public const string FakeRx = "Rx 1234567";
    public const string FakeDob = "DOB 01/02/1960";
    public const string FakePath = @"C:\Users\X\Downloads\report.pdf";
    public const string FakeTyped = "jane doe 1234";

    public static readonly string[] Hostile = { FakeName, FakeRx, FakeDob, FakePath, FakeTyped };

    public const int SelfPid = 50;
    public const int PioneerPid = 100;
    public const int OtherPid = 200;

    public static readonly string[] PioneerNames = { "Pioneer" };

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

    public static RecTarget Target(string controlType, string? id = null, string? name = null, int pid = PioneerPid,
        string topClass = "WindowsForms10.Window.8.app.0.141b42a_r6_ad1", string? cls = "WindowsForms10.BUTTON.app.0.141b42a_r6_ad1",
        IReadOnlyList<RecAncestor>? ancestors = null, IReadOnlyList<int>? ownerPids = null, long topHwnd = 0x100) =>
        new()
        {
            Pid = pid,
            TopHwnd = topHwnd,
            TopClass = topClass,
            OwnerPids = ownerPids ?? Array.Empty<int>(),
            ControlType = controlType,
            ClassName = cls,
            AutomationId = id,
            Name = name,
            Ancestors = ancestors ?? Array.Empty<RecAncestor>()
        };

    public static RecAncestor Anc(string controlType, string? id = null, string? cls = null) => new(controlType, cls, id);
}

internal sealed class FakeRecorderSource : IRecorderSource
{
    public int SelfPid => RecFakes.SelfPid;

    public Dictionary<(int X, int Y), RecTarget?> Targets { get; } = new();
    public RecTarget? Focused { get; set; }
    public Dictionary<long, RecWindowInfo> Windows { get; } = new();
    public Dictionary<int, string?> Processes { get; } = new()
    {
        [RecFakes.SelfPid] = "RxVerifyOverlay",
        [RecFakes.PioneerPid] = "Pioneer",
        [RecFakes.OtherPid] = "chrome"
    };

    public bool Throw { get; set; }
    public HashSet<long> GoneWindows { get; } = new();
    public Action? OnTargetAt { get; set; }
    public int Calls;
    private readonly List<int> _threadIds = new();
    public IReadOnlyList<int> ThreadIds { get { lock (_threadIds) return _threadIds.ToList(); } }

    private void Note()
    {
        Interlocked.Increment(ref Calls);
        lock (_threadIds) _threadIds.Add(Environment.CurrentManagedThreadId);
        if (Throw) throw new InvalidOperationException("source failure");
    }

    public bool WindowExists(long hwnd) => !GoneWindows.Contains(hwnd);

    public Dictionary<(int X, int Y), ClickWindow> Hits { get; } = new();
    public Action? OnWindowAt { get; set; }
    public int WindowAtCalls;
    private readonly List<int> _windowAtThreads = new();
    public IReadOnlyList<int> WindowAtThreadIds { get { lock (_windowAtThreads) return _windowAtThreads.ToList(); } }

    public ClickWindow? WindowAt(int x, int y)
    {
        lock (_windowAtThreads) _windowAtThreads.Add(Environment.CurrentManagedThreadId);
        Interlocked.Increment(ref WindowAtCalls);
        OnWindowAt?.Invoke();
        return Hits.TryGetValue((x, y), out var w) ? w : null;
    }

    public RecTarget? TargetAt(int x, int y)
    {
        OnTargetAt?.Invoke();
        Note();
        return Targets.TryGetValue((x, y), out var t) ? t : null;
    }

    public RecTarget? FocusedTarget()
    {
        Note();
        return Focused;
    }

    public RecWindowInfo? Window(long hwnd)
    {
        Note();
        return Windows.TryGetValue(hwnd, out var w) ? w : null;
    }

    public string? ProcessName(int pid) => Processes.TryGetValue(pid, out var n) ? n : null;
}

internal sealed class FakeHooks : IRecorderHooks
{
    public int InstallCalls;
    public int UninstallCalls;
    public bool Installed { get; private set; }
    public bool ThrowOnInstall { get; set; }
    public IRecorderEventSink? Sink { get; private set; }

    public void Install(IRecorderEventSink sink)
    {
        InstallCalls++;
        Installed = true; // something was installed before the failure
        Sink = sink;
        if (ThrowOnInstall) throw new InvalidOperationException("install failed");
    }

    public void Uninstall()
    {
        UninstallCalls++;
        Installed = false;
    }
}
