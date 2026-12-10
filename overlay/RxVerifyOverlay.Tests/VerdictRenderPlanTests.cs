using System.Collections.Generic;
using System.Linq;
using RxVerifyOverlay.Integrated;
using Xunit;

namespace RxVerifyOverlay.Tests;

/// <summary>
/// Unit tests for VerdictRenderPlan (Integrated/VerdictRenderPlan.cs): the
/// pure decision of which rects become left-edge bars vs. red outlines for
/// the "Red box on wrong fields" option. Synthetic rects only.
/// </summary>
public class VerdictRenderPlanTests
{
    // Two stacked green fields, two stacked red fields (flush), one
    // separate yellow-as-red field. Rects are post-adjuster DIP rects.
    private static readonly DipRect G1 = new(100, 100, 200, 20);
    private static readonly DipRect G2 = new(100, 120, 200, 20);
    private static readonly DipRect R1 = new(100, 200, 200, 20);
    private static readonly DipRect R2 = new(100, 220, 200, 20);
    private static readonly DipRect Y1 = new(100, 400, 200, 20);

    private static readonly List<DipRect> Rects = new() { G1, G2, R1, R2, Y1 };
    private static readonly List<bool> IsGreen = new() { true, true, false, false, false };

    [Fact]
    public void OptionOffMatchesTodaysBarRenderingExactly()
    {
        var plan = VerdictRenderPlan.Build(Rects, IsGreen, redBoxOutline: false);

        var expectedGreen = VerdictBarGeometry.DeriveMergedBarRects(new[] { G1, G2 });
        var expectedRed = VerdictBarGeometry.DeriveMergedBarRects(new[] { R1, R2, Y1 });

        Assert.Equal(expectedGreen, plan.GreenBars);
        Assert.Equal(expectedRed, plan.RedBars);
        Assert.Empty(plan.RedOutlines);
        Assert.Equal(Rects.Select(r => VerdictBarGeometry.DeriveBarRect(r)).ToList(), plan.Hotspots);
    }

    [Fact]
    public void OptionOnGivesRedAndYellowBothAnOutlineAndTheirUnchangedBar()
    {
        var off = VerdictRenderPlan.Build(Rects, IsGreen, redBoxOutline: false);
        var on = VerdictRenderPlan.Build(Rects, IsGreen, redBoxOutline: true);

        Assert.Equal(new[] { R1, R2, Y1 }, on.RedOutlines);
        Assert.NotEmpty(on.RedBars);
        // same bars (position, width, merge) as with the option off
        Assert.Equal(off.RedBars, on.RedBars);
        Assert.Equal(VerdictBarGeometry.DeriveMergedBarRects(new[] { R1, R2, Y1 }), on.RedBars);
    }

    [Fact]
    public void OptionOnGreenGetsBarOnlyAndNoOutline()
    {
        var plan = VerdictRenderPlan.Build(new[] { G1 }, new[] { true }, redBoxOutline: true);

        Assert.Single(plan.GreenBars);
        Assert.Empty(plan.RedBars);
        Assert.Empty(plan.RedOutlines);
    }

    [Fact]
    public void OptionOnLeavesGreenBarsAndMergeUnchanged()
    {
        var off = VerdictRenderPlan.Build(Rects, IsGreen, redBoxOutline: false);
        var on = VerdictRenderPlan.Build(Rects, IsGreen, redBoxOutline: true);

        Assert.Equal(off.GreenBars, on.GreenBars);
        Assert.Single(on.GreenBars); // the two stacked greens still merge
    }

    [Fact]
    public void OptionOnDoesNotMergeStackedRedOutlines()
    {
        var plan = VerdictRenderPlan.Build(Rects, IsGreen, redBoxOutline: true);

        Assert.Equal(3, plan.RedOutlines.Count);
        Assert.Contains(R1, plan.RedOutlines);
        Assert.Contains(R2, plan.RedOutlines);
        // ...while the bars keep today's merge (stacked R1/R2 are one bar)
        Assert.Equal(VerdictBarGeometry.DeriveMergedBarRects(new[] { R1, R2, Y1 }).Count, plan.RedBars.Count);
        Assert.True(plan.RedBars.Count < plan.RedOutlines.Count);
    }

    [Fact]
    public void OptionOnKeepsOneHotspotPerFieldInInputOrder()
    {
        var plan = VerdictRenderPlan.Build(Rects, IsGreen, redBoxOutline: true);

        Assert.Equal(Rects.Count, plan.Hotspots.Count);
        // green hotspots unchanged
        Assert.Equal(VerdictBarGeometry.DeriveBarRect(G1), plan.Hotspots[0]);
        Assert.Equal(VerdictBarGeometry.DeriveBarRect(G2), plan.Hotspots[1]);
    }

    [Fact]
    public void RedHotspotWithOptionOnCoversTodaysBarStripAndTheLeftStrokeButNotTheWholeBox()
    {
        var plan = VerdictRenderPlan.Build(Rects, IsGreen, redBoxOutline: true);
        var hotspot = plan.Hotspots[2];
        var oldBar = VerdictBarGeometry.DeriveBarRect(R1);

        // starts exactly where today's hotspot starts, same vertical extent
        Assert.Equal(oldBar.X, hotspot.X);
        Assert.Equal(oldBar.Y, hotspot.Y);
        Assert.Equal(oldBar.Height, hotspot.Height);
        // reaches the end of the left stroke, not the rest of the field
        Assert.Equal(R1.X + VerdictRenderPlan.OutlineThicknessDip, hotspot.X + hotspot.Width);
        Assert.True(hotspot.X + hotspot.Width < R1.X + R1.Width);
    }

    [Fact]
    public void OutlineThicknessIsThreeDip()
    {
        Assert.Equal(3, VerdictRenderPlan.OutlineThicknessDip);
    }

    [Fact]
    public void OutlineNearLeftWindowEdgeIsClampedToNonNegativeXKeepingRightEdge()
    {
        var rect = new DipRect(-2, 50, 100, 20);

        var outline = VerdictRenderPlan.ClampOutlineRect(rect);

        Assert.Equal(0, outline.X);
        Assert.Equal(98, outline.Width); // right edge stays at x = 98
        Assert.Equal(50, outline.Y);
        Assert.Equal(20, outline.Height);
    }

    [Fact]
    public void OutlineNearTopWindowEdgeIsClampedToNonNegativeY()
    {
        var outline = VerdictRenderPlan.ClampOutlineRect(new DipRect(10, -2, 100, 20));

        Assert.Equal(0, outline.Y);
        Assert.Equal(18, outline.Height);
        Assert.Equal(10, outline.X);
        Assert.Equal(100, outline.Width);
    }

    [Fact]
    public void OnScreenOutlineIsNotChanged()
    {
        Assert.Equal(R1, VerdictRenderPlan.ClampOutlineRect(R1));
    }

    [Fact]
    public void OutlineHotspotNearLeftEdgeNeverStartsNegative()
    {
        var hotspot = VerdictRenderPlan.DeriveOutlineHotspot(new DipRect(1, 50, 100, 20));

        Assert.True(hotspot.X >= 0);
        Assert.True(hotspot.Width > 0);
    }

    [Fact]
    public void AllGreenOrEmptyInputsProduceNoOutlines()
    {
        var allGreen = VerdictRenderPlan.Build(new[] { G1 }, new[] { true }, redBoxOutline: true);
        Assert.Empty(allGreen.RedOutlines);
        Assert.Empty(allGreen.RedBars);
        Assert.Single(allGreen.GreenBars);

        var empty = VerdictRenderPlan.Build(new List<DipRect>(), new List<bool>(), redBoxOutline: true);
        Assert.Empty(empty.GreenBars);
        Assert.Empty(empty.RedBars);
        Assert.Empty(empty.RedOutlines);
        Assert.Empty(empty.Hotspots);
    }

    [Fact]
    public void MismatchedInputLengthsThrow()
    {
        Assert.Throws<System.ArgumentException>(() =>
            VerdictRenderPlan.Build(new[] { G1, G2 }, new[] { true }, redBoxOutline: false));
    }
}
