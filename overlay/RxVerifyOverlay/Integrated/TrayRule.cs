namespace RxVerifyOverlay.Integrated;

/// <summary>
/// What the tray logic currently believes about PioneerRx. Unknown only
/// exists before the first probe at startup.
/// </summary>
public enum PioneerPhase
{
    Unknown,
    Present,
    Absent,
}

/// <summary>
/// The tray rule's whole memory: the phase, plus how many consecutive
/// probes in a row said "PioneerRx is gone" while the phase was still
/// Present (the debounce counter, see TrayRule.GoneDebounceProbes).
/// </summary>
public readonly record struct TrayState(PioneerPhase Phase, int AbsentProbes)
{
    public static TrayState Initial => new(PioneerPhase.Unknown, 0);

    /// <summary>True while Rx Verify is parked in the system tray (PioneerRx closed).</summary>
    public bool InTray => Phase == PioneerPhase.Absent;
}

/// <summary>
/// The new state, plus whether the controller should move to the tray or
/// back out of it. At most one of the two is ever true, and each is true
/// on exactly ONE probe per transition (never every tick).
/// </summary>
public readonly record struct TrayDecision(TrayState NewState, bool EnterTray, bool ExitTray);

/// <summary>
/// Pure decision behind "when PioneerRx is not open, Rx Verify lives in
/// the system tray as an icon" (Will, HQ MSG#1839). TrayController owns the
/// NotifyIcon and the window Show/Hide side effects; this class only
/// turns a stream of "does PioneerRx exist anywhere" booleans (the same
/// signal PioneerPresence.Exists produces) into EDGES, so it is covered
/// by fast xUnit tests, same pattern as FallbackSeparateWindowRule.
///
/// WHY EDGES ONLY: a window the pharmacist opened from the tray icon
/// while PioneerRx is still closed must NOT be re-hidden by the next tick,
/// so the controller only acts on the Present-to-Absent (and startup)
/// edge, never on "still absent". Same posture as the fallback rule this
/// replaces (see FallbackSeparateWindowRule's doc).
///
/// STARTUP: the very first probe goes straight to Absent with no
/// debounce, so launching Rx Verify while PioneerRx is closed never flashes
/// a window up.
///
/// SHORT GAP (PioneerRx restart, or a process-name lookup hiccup): after
/// PioneerRx has been seen, "gone" must be reported for
/// <see cref="GoneDebounceProbes"/> consecutive probes before the tray is
/// entered, so a restart gap of a second or so never bounces windows to
/// the tray and back. Coming back is immediate. (The fallback window this
/// replaces had no debounce at all, so this can only bounce less.)
/// </summary>
public static class TrayRule
{
    /// <summary>Consecutive "gone" probes needed after PioneerRx was seen. TrayController probes every 500 ms, so 4 is about 2 seconds.</summary>
    public const int GoneDebounceProbes = 4;

    public static TrayDecision Decide(TrayState state, bool pioneerExists)
    {
        if (pioneerExists)
        {
            // Back (or still here). ExitTray only on the Absent -> Present
            // edge; from Unknown/Present it is a quiet no-op.
            var exit = state.Phase == PioneerPhase.Absent;
            return new TrayDecision(new TrayState(PioneerPhase.Present, 0), EnterTray: false, ExitTray: exit);
        }

        switch (state.Phase)
        {
            case PioneerPhase.Unknown:
                // Startup with PioneerRx closed: tray immediately.
                return new TrayDecision(new TrayState(PioneerPhase.Absent, 0), EnterTray: true, ExitTray: false);

            case PioneerPhase.Absent:
                // Already in the tray. Do nothing, so a window the
                // pharmacist opened from the icon is left alone.
                return new TrayDecision(state, EnterTray: false, ExitTray: false);

            default:
                var gone = state.AbsentProbes + 1;
                if (gone >= GoneDebounceProbes)
                {
                    return new TrayDecision(new TrayState(PioneerPhase.Absent, 0), EnterTray: true, ExitTray: false);
                }
                return new TrayDecision(new TrayState(PioneerPhase.Present, gone), EnterTray: false, ExitTray: false);
        }
    }
}
