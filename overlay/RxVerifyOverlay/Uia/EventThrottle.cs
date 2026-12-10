using System;

namespace RxVerifyOverlay.Uia;

/// <summary>
/// Leading-edge throttle for the immediate-hide path of
/// TitleChangeWatcher: the FIRST relevant event of a burst runs at once,
/// further events inside <see cref="MinGapMs"/> do not (the debounced
/// trailing check still runs for them). Keeps a burst of window events —
/// one real screen change commonly raises several — from running the
/// (UIA-reading) hide check once per event. Pure: takes timestamps in
/// milliseconds so it is unit-testable without a clock.
/// </summary>
public static class EventThrottle
{
    public const long MinGapMs = 30;

    /// <param name="lastRunMs">Timestamp of the last run, or null if it never ran.</param>
    public static bool ShouldRunNow(long? lastRunMs, long nowMs) =>
        lastRunMs is null || nowMs - lastRunMs.Value >= MinGapMs || nowMs < lastRunMs.Value;

    /// <summary>
    /// For an event the throttle swallowed: how long until the trailing
    /// re-check should run so that it lands as soon as the gap has passed
    /// (never less than 1ms, never more than <see cref="MinGapMs"/>).
    /// </summary>
    public static long TrailingDelayMs(long? lastRunMs, long nowMs)
    {
        if (lastRunMs is null || nowMs < lastRunMs.Value) return 1;
        var remaining = MinGapMs - (nowMs - lastRunMs.Value);
        return Math.Clamp(remaining, 1, MinGapMs);
    }
}
