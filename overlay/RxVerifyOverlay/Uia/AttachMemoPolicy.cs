namespace RxVerifyOverlay.Uia;

/// <summary>
/// Decides whether a PioneerRxWindow.TryAttach result can be reused instead
/// of attaching again (Will, MSG#1850: be efficient). One auto-watch tick
/// used to attach TWICE back to back — once for the change check
/// (OverlayViewModel.WatchAsync) and once for the integrated overlay tick
/// (IntegratedOverlayCoordinator.TickCore); when PioneerRx is not the
/// foreground app each is a full top-level window enumeration. The second
/// caller now reuses the first caller's result if it is only a few
/// milliseconds old. The tiny age limit keeps this strictly "within the
/// same tick": a refresh that awaited OCR in between, or the next tick,
/// always attaches fresh. Pure: takes millisecond timestamps.
/// </summary>
public static class AttachMemoPolicy
{
    /// <summary>Back-to-back calls in one tick are ~1-5ms apart; anything older is not "the same tick".</summary>
    public const long MaxReuseAgeMs = 40;

    public static bool CanReuse(bool hasMemo, long memoTimestampMs, long nowMs, long maxAgeMs)
    {
        if (!hasMemo || maxAgeMs <= 0) return false;
        var age = nowMs - memoTimestampMs;
        return age >= 0 && age <= maxAgeMs;
    }
}
