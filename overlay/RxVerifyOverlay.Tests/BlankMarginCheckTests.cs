using RxVerifyOverlay.Ocr;
using Xunit;

namespace RxVerifyOverlay.Tests;

/// <summary>
/// Tests for BlankMarginCheck (Ocr/BlankMarginCheck.cs) — the pixel-level
/// proof that a trimmed margin holds no text, which is what makes the
/// small-area first pass safe even when the NEXT Rx has fields (DAW /
/// Substitutions, phone, address, "Available") the previous one lacked.
/// Synthetic pixel buffers only.
/// </summary>
public class BlankMarginCheckTests
{
    private const int W = 1000;
    private const int H = 800;
    private const int Stride = W * 4;

    private static byte[] Blank(byte shade = 255)
    {
        var bytes = new byte[Stride * H];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = shade;
        return bytes;
    }

    private static void Ink(byte[] bytes, int x0, int y0, int w, int h, byte shade = 20)
    {
        for (var y = y0; y < y0 + h; y++)
        {
            for (var x = x0; x < x0 + w; x++)
            {
                var o = y * Stride + x * 4;
                bytes[o] = shade;
                bytes[o + 1] = shade;
                bytes[o + 2] = shade;
            }
        }
    }

    // Candidate learned from a previous Rx whose text ended around x=340,y=212.
    private static readonly CropGeometry Candidate = new(W, H, 400, 272);

    [Fact]
    public void BlankMargins_AreTrimmedOnBothSides()
    {
        var pixels = Blank();
        Ink(pixels, 20, 20, 300, 12); // text inside the crop only

        var refined = BlankMarginCheck.Refine(pixels, Stride, W, H, Candidate);

        Assert.NotNull(refined);
        Assert.Equal(400, refined!.Value.CropWidth);
        Assert.Equal(272, refined.Value.CropHeight);
    }

    [Fact]
    public void TextBelowTheCrop_AfterABlankGap_IsNeverTrimmedAway()
    {
        // THE REVIEWER'S CASE: the previous Rx had no Substitutions line, this one does,
        // far below the learned area with a big gap. The bottom must NOT be trimmed.
        var pixels = Blank();
        Ink(pixels, 20, 20, 300, 12);
        Ink(pixels, 20, 600, 150, 12); // Substitutions row well beyond the crop

        var refined = BlankMarginCheck.Refine(pixels, Stride, W, H, Candidate);

        // Bottom not provably blank -> bottom untrimmed (full height); right margin is still blank -> width trimmed.
        Assert.NotNull(refined);
        Assert.Equal(400, refined!.Value.CropWidth);
        Assert.Equal(H, refined.Value.CropHeight);
        Assert.False(refined.Value.TrimmedBottom);
    }

    [Fact]
    public void TextRightOfTheCrop_IsNeverTrimmedAway()
    {
        var pixels = Blank();
        Ink(pixels, 20, 20, 300, 12);
        Ink(pixels, 700, 30, 120, 12); // e.g. a phone/address column to the right

        var refined = BlankMarginCheck.Refine(pixels, Stride, W, H, Candidate);

        Assert.NotNull(refined);
        Assert.Equal(W, refined!.Value.CropWidth);
        Assert.Equal(272, refined.Value.CropHeight);
        Assert.False(refined.Value.TrimmedRight);
    }

    [Fact]
    public void TextInTheBottomRightCorner_BlocksTheBottomTrim()
    {
        var pixels = Blank();
        Ink(pixels, 900, 700, 60, 12); // below AND right of the crop

        var refined = BlankMarginCheck.Refine(pixels, Stride, W, H, Candidate);

        // The bottom band (full width) sees the corner text so the height stays full, and then the
        // right band over the full height sees it too: nothing can be trimmed.
        Assert.Null(refined);
    }

    [Fact]
    public void WhenOnlyTheBottomHasTextInsideTheKeptColumns_EveryUnreadPixelWasStillChecked()
    {
        // Text below the crop at x < crop width forces full height. The columns to the right of
        // the crop are then checked over ALL rows — so ink hiding there, below the old crop
        // height, must be caught (regression guard for the check order).
        var pixels = Blank();
        Ink(pixels, 20, 600, 150, 12);   // forces the bottom untrimmed
        Ink(pixels, 800, 600, 60, 12);   // right of the crop AND below the old crop height

        Assert.Null(BlankMarginCheck.Refine(pixels, Stride, W, H, Candidate));
    }

    [Fact]
    public void NothingTrimmable_ReturnsNull_SoTheFullBitmapIsRead()
    {
        var pixels = Blank();
        Ink(pixels, 700, 30, 120, 12);   // right margin has text
        Ink(pixels, 20, 600, 150, 12);   // bottom margin has text

        Assert.Null(BlankMarginCheck.Refine(pixels, Stride, W, H, Candidate));
    }

    [Fact]
    public void ASingleFaintPixelPastTolerance_CountsAsNotBlank()
    {
        var pixels = Blank();
        Ink(pixels, 500, 400, 1, 1, shade: 200); // 55 below white: well past tolerance
        // It sits below the crop (bottom band) and right of it (right band over full height): nothing is trimmable.
        Assert.Null(BlankMarginCheck.Refine(pixels, Stride, W, H, Candidate));
    }

    [Fact]
    public void SmallNoiseWithinTolerance_StillCountsAsBlank()
    {
        var pixels = Blank();
        Ink(pixels, 500, 400, 5, 5, shade: (byte)(255 - BlankMarginCheck.Tolerance));

        var refined = BlankMarginCheck.Refine(pixels, Stride, W, H, Candidate);

        Assert.NotNull(refined);
        Assert.Equal(272, refined!.Value.CropHeight);
    }

    [Fact]
    public void ADarkBackground_IsJudgedAgainstItsOwnColour()
    {
        var pixels = Blank(shade: 30); // flat dark theme
        Ink(pixels, 20, 20, 300, 12, shade: 230); // light text inside the crop

        var refined = BlankMarginCheck.Refine(pixels, Stride, W, H, Candidate);

        Assert.NotNull(refined);
        Assert.Equal(400, refined!.Value.CropWidth);
        Assert.Equal(272, refined.Value.CropHeight);
    }

    [Fact]
    public void TooSmallASaving_ReturnsNull()
    {
        var pixels = Blank();
        var nearlyFull = new CropGeometry(W, H, 980, 780); // saves < 15%

        Assert.Null(BlankMarginCheck.Refine(pixels, Stride, W, H, nearlyFull));
    }

    [Fact]
    public void MismatchedOrMalformedInput_ReturnsNull()
    {
        var pixels = Blank();

        Assert.Null(BlankMarginCheck.Refine(pixels, Stride, W + 1, H, Candidate));          // image size differs from the candidate's region
        Assert.Null(BlankMarginCheck.Refine(pixels, Stride - 4, W, H, Candidate));          // stride too small for the width
        Assert.Null(BlankMarginCheck.Refine(new byte[100], Stride, W, H, Candidate));        // buffer too short
        Assert.Null(BlankMarginCheck.Refine(pixels, Stride, W, H, new CropGeometry(W, H, 0, 272)));
        Assert.Null(BlankMarginCheck.Refine(pixels, Stride, W, H, new CropGeometry(W, H, W + 5, 272)));
    }

    [Fact]
    public void IsFlat_EmptyBandIsFlat()
    {
        var pixels = Blank();
        Assert.True(BlankMarginCheck.IsFlat(pixels, Stride, 10, 10, 10, 50, BlankMarginCheck.Tolerance));
        Assert.True(BlankMarginCheck.IsFlat(pixels, Stride, 10, 50, 40, 50, BlankMarginCheck.Tolerance));
    }

    [Fact]
    public void IsFlat_DetectsInkAtTheVeryLastPixelOfTheBand()
    {
        var pixels = Blank();
        Ink(pixels, 99, 99, 1, 1);

        Assert.False(BlankMarginCheck.IsFlat(pixels, Stride, 0, 0, 100, 100, BlankMarginCheck.Tolerance));
        Assert.True(BlankMarginCheck.IsFlat(pixels, Stride, 0, 0, 99, 99, BlankMarginCheck.Tolerance));
    }
}
