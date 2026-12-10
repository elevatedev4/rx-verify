using System;
using System.Collections.Generic;

namespace RxVerifyOverlay.Integrated;

/// <summary>
/// Pure decision logic behind IntegratedBoxesWindow.SetBoxes: given every
/// field's fully-adjusted rect (BoxLayoutAdjuster pipeline) and whether it
/// is a green box (BoxColorMapper.IsGreenBox), decides which rects become
/// left-edge bars (today's look) and which become red rectangle OUTLINES
/// (OverlaySettings.RedBoxOutline, owner request 2026-12-10: "anything that
/// is red (not correct), the field showing what was entered is circled by a
/// red box instead of just a red line on the side. Leave green the same
/// way.").
///
/// OPTION OFF (the default) reproduces the pre-option rendering exactly:
/// green and red rects are each run through
/// VerdictBarGeometry.DeriveMergedBarRects independently, and every field's
/// hotspot is VerdictBarGeometry.DeriveBarRect of its own rect.
///
/// OPTION ON: green is untouched (same bars, same merge). Every non-green
/// rect (red AND yellow — BoxColorMapper collapses yellow to red) gets its
/// OWN outline (never merged with a neighbour, so stacked red fields each
/// keep a complete box) AND KEEPS the same red left-edge bar it has with
/// the option off (same merge, position, width), so the box's left side
/// looks heavier (owner follow-up 2026-12-10: "maintain the red sidebar
/// where it is so it looks heavier").
///
/// HOTSPOTS WITH THE OPTION ON: the hover/right-click hotspot for an
/// outlined field is the existing bar-sized strip OUTSIDE the left edge
/// (exactly where it is today) widened rightward to also cover the
/// outline's own visible left stroke (<see cref="OutlineThicknessDip"/>).
/// It deliberately does NOT cover the whole box: a hotspot makes the boxes
/// window hit-testable (see IntegratedBoxesWindow.PollCursorForHover), so a
/// full-box hotspot would swallow clicks meant for the PioneerRx field
/// underneath. Keeping the narrow left strip preserves click-through over
/// the field exactly as today.
/// </summary>
public sealed record VerdictRenderPlan(
    IReadOnlyList<DipRect> GreenBars,
    IReadOnlyList<DipRect> RedBars,
    IReadOnlyList<DipRect> RedOutlines,
    IReadOnlyList<DipRect> Hotspots)
{
    /// <summary>Stroke thickness of a red outline, DIP — same as the pre-a133eda full-border (BoxStrokeThickness) the owner remembers.</summary>
    public const double OutlineThicknessDip = 3;

    /// <param name="adjusted">One fully-adjusted rect per field (BoxLayoutAdjuster pad -> flush -> left-align).</param>
    /// <param name="isGreen">Same length/order as <paramref name="adjusted"/>.</param>
    /// <param name="redBoxOutline">OverlaySettings.RedBoxOutline.</param>
    /// <returns>Hotspots has one entry per input rect, same order.</returns>
    public static VerdictRenderPlan Build(IReadOnlyList<DipRect> adjusted, IReadOnlyList<bool> isGreen, bool redBoxOutline)
    {
        if (adjusted.Count != isGreen.Count)
        {
            throw new ArgumentException("adjusted and isGreen must be the same length.", nameof(isGreen));
        }

        var greenRects = new List<DipRect>();
        var redRects = new List<DipRect>();
        var hotspots = new List<DipRect>(adjusted.Count);

        for (var i = 0; i < adjusted.Count; i++)
        {
            (isGreen[i] ? greenRects : redRects).Add(adjusted[i]);

            hotspots.Add(redBoxOutline && !isGreen[i]
                ? DeriveOutlineHotspot(adjusted[i])
                : VerdictBarGeometry.DeriveBarRect(adjusted[i]));
        }

        var greenBars = VerdictBarGeometry.DeriveMergedBarRects(greenRects);
        var redBars = VerdictBarGeometry.DeriveMergedBarRects(redRects);

        if (!redBoxOutline)
        {
            return new VerdictRenderPlan(greenBars, redBars, Array.Empty<DipRect>(), hotspots);
        }

        var outlines = new List<DipRect>(redRects.Count);
        foreach (var rect in redRects)
        {
            outlines.Add(ClampOutlineRect(rect));
        }

        return new VerdictRenderPlan(greenBars, redBars, outlines, hotspots);
    }

    /// <summary>
    /// Clamps an outline rect so it never starts at a negative X/Y (a field
    /// near PioneerRx's own window edge can compute negative window-relative
    /// DIPs after padding, which a Canvas silently clips — same hazard
    /// VerdictBarGeometry.DeriveBarRect clamps for). The far (right/bottom)
    /// edges stay where they were: the width/height shrink by the overflow
    /// instead of the box sliding, so all four strokes remain visible.
    /// </summary>
    public static DipRect ClampOutlineRect(DipRect rect)
    {
        var x = Math.Max(0, rect.X);
        var y = Math.Max(0, rect.Y);
        var width = Math.Max(0, rect.Width - (x - rect.X));
        var height = Math.Max(0, rect.Height - (y - rect.Y));
        return new DipRect(x, y, width, height);
    }

    /// <summary>Today's bar-sized strip outside the left edge, widened rightward to cover the outline's left stroke. See the class doc for why not the whole box.</summary>
    public static DipRect DeriveOutlineHotspot(DipRect rect)
    {
        var bar = VerdictBarGeometry.DeriveBarRect(rect);
        var outline = ClampOutlineRect(rect);
        var right = Math.Max(bar.X + bar.Width, outline.X + OutlineThicknessDip);
        return new DipRect(bar.X, bar.Y, right - bar.X, bar.Height);
    }
}
