using System;

namespace RxVerifyOverlay.Uia;

/// <summary>Why a first OCR read of a new Rx came back unusable — see <see cref="ThinReadRetryPolicy"/>.</summary>
public enum ThinReadKind
{
    /// <summary>The read produced something usable (or a legitimate non-e-script verdict) — never retried.</summary>
    None,

    /// <summary>Too few OCR words (window mid-load, pane not painted yet).</summary>
    TooSparse,

    /// <summary>The capture/OCR step itself failed or the capture region was empty.</summary>
    ReadError
}

/// <summary>
/// Automatic retry of a thin first read (Will, MSG#1850: speed up the check
/// for pharmacists). Before this, a sparse/errored first read of a new Rx
/// sat there until the Rx number changed or the pharmacist pressed Refresh
/// — typically the window was simply still painting. Now the refresh
/// schedules up to <see cref="MaxRetries"/> more attempts, each after
/// <see cref="DelayMs"/> ms, and stops the moment the Rx or screen changes
/// or a newer refresh starts. Bounded by construction: the attempt counter
/// only ever increases along one retry chain.
/// </summary>
public static class ThinReadRetryPolicy
{
    public const int MaxRetries = 3;
    public const int DelayMs = 150;

    /// <param name="kind">How the read that just finished was thin.</param>
    /// <param name="retriesSoFar">How many automatic retries this chain already used (0 for a fresh refresh).</param>
    public static bool ShouldRetry(ThinReadKind kind, int retriesSoFar) =>
        kind != ThinReadKind.None && retriesSoFar >= 0 && retriesSoFar < MaxRetries;

    /// <summary>
    /// True when the screen the retry would read is still the screen the
    /// thin read was taken on (same Rx number AND same screen name, both
    /// present) — otherwise the retry must not run (the Rx changed, or
    /// PioneerRx went away) because a newer refresh owns that situation.
    /// </summary>
    public static bool IsSameScreen(string? rxAtRead, string? screenAtRead, bool presentNow, string? rxNow, string? screenNow) =>
        presentNow
        && rxAtRead is not null
        && string.Equals(rxAtRead, rxNow, StringComparison.Ordinal)
        && ScreenIdentity.SameScreen(screenAtRead, screenNow);
}
