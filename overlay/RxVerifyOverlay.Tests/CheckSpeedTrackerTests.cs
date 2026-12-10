using RxVerifyOverlay.Diagnostics;
using RxVerifyOverlay.Ocr;
using Xunit;

namespace RxVerifyOverlay.Tests;

/// <summary>
/// Unit tests for CheckSpeedTracker (Diagnostics/CheckSpeedTracker.cs) — the
/// timing bookkeeping and "Timing: ..." log-line formats (Will, MSG#1850).
/// The lines must be numbers and fixed keywords only (no PHI).
/// </summary>
public class CheckSpeedTrackerTests
{
    [Fact]
    public void BoxesDrawn_ReportsElapsedFromDetectionAndSource()
    {
        var tracker = new CheckSpeedTracker();
        tracker.MarkDetected(DetectionSource.Hook, "1001", 1000);

        Assert.True(tracker.TryCompleteBoxesDrawn("1001", 1450, out var source, out var elapsed));
        Assert.Equal(DetectionSource.Hook, source);
        Assert.Equal(450, elapsed);
    }

    [Fact]
    public void BoxesDrawn_IsOneShot()
    {
        var tracker = new CheckSpeedTracker();
        tracker.MarkDetected(DetectionSource.Poll, "1001", 1000);

        Assert.True(tracker.TryCompleteBoxesDrawn("1001", 1200, out _, out _));
        Assert.False(tracker.TryCompleteBoxesDrawn("1001", 1300, out _, out _));
    }

    [Fact]
    public void BoxesDrawn_IgnoresADifferentRx()
    {
        var tracker = new CheckSpeedTracker();
        tracker.MarkDetected(DetectionSource.Poll, "1001", 1000);

        Assert.False(tracker.TryCompleteBoxesDrawn("2002", 1200, out _, out _));
        Assert.True(tracker.TryCompleteBoxesDrawn("1001", 1300, out _, out var elapsed));
        Assert.Equal(300, elapsed);
    }

    [Fact]
    public void BoxesDrawn_NoDetection_ReturnsFalse()
    {
        Assert.False(new CheckSpeedTracker().TryCompleteBoxesDrawn("1001", 1200, out _, out _));
    }

    [Fact]
    public void RepeatDetectionOfTheSameRx_KeepsTheEarlierStartAndSource()
    {
        var tracker = new CheckSpeedTracker();
        tracker.MarkDetected(DetectionSource.Hook, "1001", 1000);
        tracker.MarkDetected(DetectionSource.Poll, "1001", 1100);

        Assert.True(tracker.TryCompleteBoxesDrawn("1001", 1500, out var source, out var elapsed));
        Assert.Equal(DetectionSource.Hook, source);
        Assert.Equal(500, elapsed);
    }

    [Fact]
    public void NewRxDetection_ReplacesThePending()
    {
        var tracker = new CheckSpeedTracker();
        tracker.MarkDetected(DetectionSource.Hook, "1001", 1000);
        tracker.MarkDetected(DetectionSource.Poll, "2002", 1100);

        Assert.False(tracker.TryCompleteBoxesDrawn("1001", 1200, out _, out _));
        Assert.True(tracker.TryCompleteBoxesDrawn("2002", 1400, out var source, out var elapsed));
        Assert.Equal(DetectionSource.Poll, source);
        Assert.Equal(300, elapsed);
    }

    [Fact]
    public void AStalePendingDetection_IsReplacedByARepeatOfTheSameRx()
    {
        var tracker = new CheckSpeedTracker();
        tracker.MarkDetected(DetectionSource.Hook, "1001", 1000);
        var later = 1000 + CheckSpeedTracker.StaleAfterMs + 5;
        tracker.MarkDetected(DetectionSource.Poll, "1001", later);

        Assert.True(tracker.TryCompleteBoxesDrawn("1001", later + 200, out var source, out var elapsed));
        Assert.Equal(DetectionSource.Poll, source);
        Assert.Equal(200, elapsed);
    }

    [Fact]
    public void Hidden_ReportsElapsedFromTheScreenChange()
    {
        var tracker = new CheckSpeedTracker();
        tracker.MarkScreenChange(DetectionSource.Hook, 2000);

        Assert.True(tracker.TryCompleteHidden(2012, out var source, out var elapsed));
        Assert.Equal(DetectionSource.Hook, source);
        Assert.Equal(12, elapsed);
    }

    [Fact]
    public void Hidden_KeepsTheEarliestMark_AndIsOneShot()
    {
        var tracker = new CheckSpeedTracker();
        tracker.MarkScreenChange(DetectionSource.Hook, 2000);
        tracker.MarkScreenChange(DetectionSource.Poll, 2100);

        Assert.True(tracker.TryCompleteHidden(2150, out var source, out var elapsed));
        Assert.Equal(DetectionSource.Hook, source);
        Assert.Equal(150, elapsed);
        Assert.False(tracker.TryCompleteHidden(2200, out _, out _));
    }

    [Fact]
    public void Hidden_WithoutAMark_ReturnsFalse()
    {
        Assert.False(new CheckSpeedTracker().TryCompleteHidden(100, out _, out _));
    }

    [Fact]
    public void CancelScreenChange_DropsTheMark()
    {
        var tracker = new CheckSpeedTracker();
        tracker.MarkScreenChange(DetectionSource.Poll, 2000);
        tracker.CancelScreenChange();

        Assert.False(tracker.TryCompleteHidden(9000, out _, out _));
    }

    [Fact]
    public void ElapsedNeverGoesNegative()
    {
        var tracker = new CheckSpeedTracker();
        tracker.MarkScreenChange(DetectionSource.Hook, 2000);

        Assert.True(tracker.TryCompleteHidden(1990, out _, out var elapsed));
        Assert.Equal(0, elapsed);
    }

    [Fact]
    public void LogLines_AreNumbersAndFixedKeywordsOnly()
    {
        Assert.Equal("Timing: boxes-drawn source=hook detect->boxes 321ms", CheckSpeedTracker.FormatBoxesDrawn(DetectionSource.Hook, 321));
        Assert.Equal("Timing: boxes-drawn source=poll detect->boxes 5ms", CheckSpeedTracker.FormatBoxesDrawn(DetectionSource.Poll, 5));
        Assert.Equal("Timing: boxes-hidden source=hook change->hidden 14ms", CheckSpeedTracker.FormatBoxesHidden(DetectionSource.Hook, 14));
        Assert.Equal("Timing: boxes-hidden source=poll change->hidden 180ms", CheckSpeedTracker.FormatBoxesHidden(DetectionSource.Poll, 180));

        var crop = new CropGeometry(1000, 800, 600, 500);
        Assert.Equal("Timing: fast-pass used area 600x500 of 1000x800 ocr 90ms", CheckSpeedTracker.FormatFastPassUsed(crop, 90));
        Assert.Equal(
            "Timing: fast-pass fallback reason=FallbackKeyFieldMissing area 600x500 of 1000x800 wasted ocr 90ms",
            CheckSpeedTracker.FormatFastPassFallback(FastPassOutcome.FallbackKeyFieldMissing, crop, 90));
    }

    [Fact]
    public void LogLines_AllStartWithTheAllowListedTimingPrefix()
    {
        var crop = new CropGeometry(10, 10, 5, 5);
        Assert.StartsWith("Timing: ", CheckSpeedTracker.FormatBoxesDrawn(DetectionSource.Hook, 1));
        Assert.StartsWith("Timing: ", CheckSpeedTracker.FormatBoxesHidden(DetectionSource.Hook, 1));
        Assert.StartsWith("Timing: ", CheckSpeedTracker.FormatFastPassUsed(crop, 1));
        Assert.StartsWith("Timing: ", CheckSpeedTracker.FormatFastPassFallback(FastPassOutcome.FallbackSparse, crop, 1));
    }

    [Fact]
    public void NowMs_IsMonotonic()
    {
        var a = CheckSpeedTracker.NowMs();
        var b = CheckSpeedTracker.NowMs();
        Assert.True(b >= a);
    }
}
