using System;

namespace RxVerifyOverlay.Ocr;

/// <summary>
/// The PROOF behind the small-area first pass (reviewer round on MSG#1850).
///
/// Reading only a top-left part of the Escript pane is safe exactly when
/// the part that is NOT read holds no text at all: then a full read would
/// have recognized the same words, so every field any comparator reads
/// (DAW/Substitutions, phone, addresses, an "Available" date, notes, ...)
/// comes out the same. "Where text was last time" cannot prove that — the
/// next Rx may carry text the previous one did not have. So instead of
/// trusting the remembered extent, the already-captured pixels of the
/// trimmed margin are checked directly: a margin made of one flat colour
/// cannot contain a glyph, so OCR of it could only return nothing.
///
/// Anything that is not flat (text, a scrollbar, a border, an image) makes
/// that margin "not blank"; <see cref="Refine"/> then simply stops trimming
/// that side, and if nothing is left to trim the caller reads the full
/// bitmap it already has — never less than today's read.
///
/// Pure (byte[] in, geometry out), so it is unit-tested without GDI.
/// </summary>
public static class BlankMarginCheck
{
    /// <summary>
    /// Max per-channel difference from the band's reference colour that is
    /// still "flat". Small on purpose: GDI screen captures are lossless, so
    /// a genuinely empty background is exactly uniform; only text, lines or
    /// widgets exceed this. A bigger value would let faint text through.
    /// </summary>
    public const int Tolerance = 10;

    /// <summary>
    /// Narrows <paramref name="candidate"/> to the sides whose margin is
    /// provably blank in the captured 32bpp image (BGRA bytes, row stride
    /// <paramref name="stride"/>). Returns null when no side can be trimmed
    /// (or the saving is under <see cref="OcrExtentMemory.MinSavingFraction"/>
    /// or the inputs do not describe the image) — the caller then reads the
    /// full image.
    /// </summary>
    public static CropGeometry? Refine(byte[] bgra, int stride, int width, int height, CropGeometry candidate, int tolerance = Tolerance)
    {
        if (bgra is null || width <= 0 || height <= 0) return null;
        if (candidate.RegionWidth != width || candidate.RegionHeight != height) return null;
        if (candidate.CropWidth <= 0 || candidate.CropHeight <= 0) return null;
        if (candidate.CropWidth > width || candidate.CropHeight > height) return null;
        if (stride < width * 4 || (long)bgra.Length < (long)stride * height) return null;

        var cropWidth = candidate.CropWidth;
        var cropHeight = candidate.CropHeight;

        // ORDER MATTERS for the proof: everything outside the final crop
        // must have been checked. Bottom band first (full width, so it also
        // covers the bottom-right corner); if it is not flat the crop keeps
        // the full height. Then the right band over the FINAL height — when
        // the height stayed full this includes the rows the bottom check
        // failed on, so no unread pixel is ever left unchecked.
        if (cropHeight < height && !IsFlat(bgra, stride, 0, cropHeight, width, height, tolerance))
        {
            cropHeight = height;
        }

        if (cropWidth < width && !IsFlat(bgra, stride, cropWidth, 0, width, cropHeight, tolerance))
        {
            cropWidth = width;
        }

        var refined = new CropGeometry(width, height, cropWidth, cropHeight);
        if (!refined.IsTrimmed) return null;

        var saved = 1.0 - ((double)cropWidth * cropHeight) / ((double)width * height);
        return saved < OcrExtentMemory.MinSavingFraction ? null : refined;
    }

    /// <summary>True when every pixel of [x0,x1) x [y0,y1) is within <paramref name="tolerance"/> per channel of the band's first pixel (alpha ignored). An empty band is flat.</summary>
    public static bool IsFlat(byte[] bgra, int stride, int x0, int y0, int x1, int y1, int tolerance)
    {
        if (x1 <= x0 || y1 <= y0) return true;

        var refOffset = y0 * stride + x0 * 4;
        int refB = bgra[refOffset], refG = bgra[refOffset + 1], refR = bgra[refOffset + 2];

        for (var y = y0; y < y1; y++)
        {
            var offset = y * stride + x0 * 4;
            for (var x = x0; x < x1; x++, offset += 4)
            {
                if (Math.Abs(bgra[offset] - refB) > tolerance
                    || Math.Abs(bgra[offset + 1] - refG) > tolerance
                    || Math.Abs(bgra[offset + 2] - refR) > tolerance)
                {
                    return false;
                }
            }
        }

        return true;
    }
}
