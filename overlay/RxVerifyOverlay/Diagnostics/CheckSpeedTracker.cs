using System;
using System.Diagnostics;
using RxVerifyOverlay.Ocr;

namespace RxVerifyOverlay.Diagnostics;

/// <summary>What first noticed a screen change — the WinEvent hook or the 250ms poll.</summary>
public enum DetectionSource
{
    Poll,
    Hook
}

/// <summary>
/// Measures the two things Will wants to compare before/after on his PC
/// (MSG#1850): how long from "PioneerRx changed Rx" to "boxes on screen",
/// and how long from "screen changed" to "boxes hidden". Also formats the
/// fast-pass log lines. Every line it produces is NUMBERS plus fixed
/// keywords only (source=hook|poll, used|fallback, an outcome enum name) —
/// never screen text, field values, or any patient data — so they are
/// safe in the same "Timing: " log lines RxLogFormatter already writes
/// (and LogTailBuilder already allows into reports).
///
/// Single-threaded (UI thread), no locking. Timestamps are plain
/// millisecond values so the logic is unit-testable without a clock; use
/// <see cref="NowMs"/> for real ones.
/// </summary>
public sealed class CheckSpeedTracker
{
    private bool _hasDetection;
    private DetectionSource _detectionSource;
    private string? _detectionRx;
    private long _detectionMs;

    private bool _hasScreenChange;
    private DetectionSource _screenChangeSource;
    private long _screenChangeMs;

    /// <summary>Real monotonic clock in milliseconds (Stopwatch based, not wall-clock).</summary>
    public static long NowMs() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

    // ---- detection -> first boxes drawn ---------------------------------

    /// <summary>A pending detection older than this is abandoned (boxes never came, e.g. a non-e-script) so it cannot yield a bogus huge latency for a later change of the same Rx.</summary>
    public const long StaleAfterMs = 30_000;

    /// <summary>A new Rx/screen was detected needing a fresh check. A repeat mark for the SAME Rx keeps the earlier (true) start — unless that one is stale.</summary>
    public void MarkDetected(DetectionSource source, string? rxIdentity, long timestampMs)
    {
        if (_hasDetection && _detectionRx == rxIdentity && timestampMs - _detectionMs < StaleAfterMs) return;

        _hasDetection = true;
        _detectionSource = source;
        _detectionRx = rxIdentity;
        _detectionMs = timestampMs;
    }

    /// <summary>
    /// Boxes for <paramref name="rxIdentity"/> were just drawn. One-shot:
    /// returns true once per detection (and clears it); false when there is
    /// no pending detection or it belongs to a different Rx.
    /// </summary>
    public bool TryCompleteBoxesDrawn(string? rxIdentity, long nowMs, out DetectionSource source, out long elapsedMs)
    {
        source = default;
        elapsedMs = 0;
        if (!_hasDetection || _detectionRx != rxIdentity) return false;

        source = _detectionSource;
        elapsedMs = Math.Max(0, nowMs - _detectionMs);
        _hasDetection = false;
        return true;
    }

    // ---- screen change -> boxes hidden ----------------------------------

    /// <summary>A screen change was noticed while boxes are showing. Keeps the earliest mark until it completes or is cancelled.</summary>
    public void MarkScreenChange(DetectionSource source, long timestampMs)
    {
        if (_hasScreenChange) return;

        _hasScreenChange = true;
        _screenChangeSource = source;
        _screenChangeMs = timestampMs;
    }

    /// <summary>The boxes were just hidden. One-shot, like <see cref="TryCompleteBoxesDrawn"/>.</summary>
    public bool TryCompleteHidden(long nowMs, out DetectionSource source, out long elapsedMs)
    {
        source = default;
        elapsedMs = 0;
        if (!_hasScreenChange) return false;

        source = _screenChangeSource;
        elapsedMs = Math.Max(0, nowMs - _screenChangeMs);
        _hasScreenChange = false;
        return true;
    }

    /// <summary>Drop a pending screen-change mark (boxes were not showing, or came back) so a stale mark never produces a bogus long latency later.</summary>
    public void CancelScreenChange() => _hasScreenChange = false;

    // ---- log lines (numbers + fixed keywords only) -------------------------

    private static string SourceText(DetectionSource source) => source == DetectionSource.Hook ? "hook" : "poll";

    public static string FormatBoxesDrawn(DetectionSource source, long elapsedMs) =>
        $"Timing: boxes-drawn source={SourceText(source)} detect->boxes {elapsedMs}ms";

    public static string FormatBoxesHidden(DetectionSource source, long elapsedMs) =>
        $"Timing: boxes-hidden source={SourceText(source)} change->hidden {elapsedMs}ms";

    public static string FormatFastPassUsed(CropGeometry crop, long fastOcrMs) =>
        $"Timing: fast-pass used area {crop.CropWidth}x{crop.CropHeight} of {crop.RegionWidth}x{crop.RegionHeight} ocr {fastOcrMs}ms";

    public static string FormatFastPassFallback(FastPassOutcome outcome, CropGeometry crop, long fastOcrMs) =>
        $"Timing: fast-pass fallback reason={outcome} area {crop.CropWidth}x{crop.CropHeight} of {crop.RegionWidth}x{crop.RegionHeight} wasted ocr {fastOcrMs}ms";
}
