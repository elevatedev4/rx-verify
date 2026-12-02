using System;
using System.Collections.Generic;

namespace RxVerifyOverlay.Recorder;

/// <summary>
/// What the recorder may look at in detail: Pioneer's process, windows a Pioneer window owns (Save As...),
/// common dialogs (class #32770) and Rx Verify itself. Everything else is "activity in another app". One
/// rule, used both by <see cref="StepRecorder"/> and by the Windows source (which must not even ask other
/// apps' windows for their title length). Pure (unit tested).
/// </summary>
public static class RecorderScope
{
    public const string FileDialogClass = "#32770";

    public static bool InScope(int pid, IReadOnlyList<int> ownerPids, string? topClass, int selfPid, Func<int, bool> isPioneerPid)
    {
        if (pid != 0 && pid == selfPid) return true;
        if (pid != 0 && isPioneerPid(pid)) return true;
        foreach (var ownerPid in ownerPids)
        {
            if (ownerPid != 0 && isPioneerPid(ownerPid)) return true;
        }
        return string.Equals(topClass, FileDialogClass, StringComparison.Ordinal);
    }
}
