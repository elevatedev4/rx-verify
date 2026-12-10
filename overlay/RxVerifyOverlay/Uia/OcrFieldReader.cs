using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Linq;
using System.Threading.Tasks;
using RxVerifyOverlay.Models;
using RxVerifyOverlay.Ocr;

namespace RxVerifyOverlay.Uia;

/// <summary>
/// VerifyOCR's replacement for FieldReader.ReadSource(): produces the
/// SOURCE side of the comparison by capturing a screen region (no tab
/// switch — see Ocr/EscriptImageCapture.cs) and running local OCR over
/// it (Ocr/IOcrEngine — WindowsMediaOcrEngine by default), instead of
/// walking PioneerRx's Escript UIA tree.
///
/// v1: this class no longer parses OCR output into a PrescriptionRecord
/// itself (the C# OcrEscriptParser it used to call is retired — see
/// branch report). It hands back the structured OCR Words instead;
/// EngineClient.VerifyAsync(IReadOnlyList&lt;OcrWord&gt;, ...) sends those
/// words straight to the TS engine (src/cli.ts), which derives the
/// source PrescriptionRecord itself via src/ocr/parseEscriptOcr.ts — the
/// label/value association logic is safety-critical enough to live in
/// the one place it can actually be unit-tested (vitest), not here.
///
/// FieldReader.ReadEntered() (the technician-entered/UIA side) is
/// UNTOUCHED and still used directly by OverlayViewModel — only the
/// source-producing call is swapped for this class.
/// </summary>
public sealed class OcrFieldReader
{
    private readonly IOcrEngine _ocrEngine;

    /// <summary>Where text lived in the last complete full read — drives the small-area first pass. See Ocr/FastPassPolicy.cs OcrExtentMemory.</summary>
    public OcrExtentMemory ExtentMemory { get; } = new();

    public OcrFieldReader(IOcrEngine? ocrEngine = null)
    {
        _ocrEngine = ocrEngine ?? new WindowsMediaOcrEngine();
    }

    /// <summary>
    /// Capture -&gt; OCR -&gt; structured Words (v1: no parsing happens here
    /// any more — see class doc), with full Stopwatch timing and both a
    /// raw-text AND structured-word log line on every call (see
    /// Ocr/OcrLogger.cs — the headline v0 deliverable: proving speed and
    /// text quality). Never throws — any capture/OCR failure becomes
    /// OcrCaptureResult.Error (with empty Words) so a bad read shows a
    /// status message instead of crashing the overlay (see
    /// ViewModels/OverlayViewModel.cs RefreshAsync, mirroring how
    /// FieldReader.ReadSource's UIA failures were always handled).
    ///
    /// SELF-OCCLUSION GUARD: when <paramref name="overlayVisibilityController"/>
    /// is provided (MainWindow implements it — see
    /// Ocr/IOverlayVisibilityController.cs), the overlay window is
    /// briefly hidden immediately before the screen-region capture and
    /// ALWAYS restored immediately after (even on exception — see
    /// CaptureRegionGuardedAsync's finally). The overlay is Topmost and
    /// freely movable/resizable, so an un-guarded capture could OCR the
    /// overlay's OWN UI if it happened to overlap the capture region.
    /// Only the capture instant is guarded — OCR recognition runs against
    /// the already-captured bitmap, not the live screen, so there's no
    /// reason to keep the overlay hidden any longer than that one GDI
    /// call. Null is accepted (no-op, capture proceeds unguarded) so this
    /// class stays usable/testable without a live WPF window.
    /// </summary>
    public async Task<OcrCaptureResult> ReadSourceFromOcrAsync(PioneerRxWindow window, OverlaySettings settings, IOverlayVisibilityController? overlayVisibilityController = null, bool allowFastCrop = false)
    {
        var totalStopwatch = Stopwatch.StartNew();
        try
        {
            var regionResolveStopwatch = Stopwatch.StartNew();
            var region = EscriptImageCapture.ResolveCaptureRegion(window, settings);
            var regionResolveMs = regionResolveStopwatch.ElapsedMilliseconds;
            if (region.Width <= 0 || region.Height <= 0)
            {
                return new OcrCaptureResult
                {
                    Error = "Capture region is empty — set an explicit capture region in Engine settings, " +
                            "or confirm the PioneerRx window/Escript pane is on screen."
                };
            }

            // The FULL region is always captured (one cheap GDI blit); the
            // fast pass only decides how much of that bitmap goes to the
            // (expensive) OCR.
            var (bitmapResult, hideWaitMs, blitMs) = await CaptureRegionGuardedAsync(region, overlayVisibilityController);
            using var bitmap = bitmapResult;
            var captureMs = regionResolveMs + hideWaitMs + blitMs;

            // FAST FIRST PASS (Will, MSG#1850 — "read a small area"), made
            // provable after review: a remembered text extent (see
            // OcrExtentMemory) only proposes a smaller top-left area. It is
            // used ONLY for the side(s) whose trimmed margin is verified
            // flat-coloured in the pixels just captured (BlankMarginCheck) —
            // a margin with no glyphs cannot hold text the full read would
            // have seen, even text the previous Rx did not have (DAW /
            // Substitutions, phone, address, "Available" date...). Any side
            // that is not provably blank is simply not trimmed; if nothing
            // can be trimmed the full bitmap is read, exactly as today.
            // Same origin and same 2x upscale, so each word is recognized as
            // in a full read. The caller (OverlayViewModel
            // .RefreshFromOcrAsync) still applies FastPassPolicy afterwards.
            CropGeometry? appliedCrop = null;
            Bitmap? croppedBitmap = null;
            if (allowFastCrop && ExtentMemory.TryGetCrop(region.Width, region.Height, out var candidate))
            {
                appliedCrop = TryRefineCrop(bitmap, candidate);
                if (appliedCrop is { } refined)
                {
                    croppedBitmap = bitmap.Clone(new Rectangle(0, 0, refined.CropWidth, refined.CropHeight), bitmap.PixelFormat);
                }
                else
                {
                    OcrLogger.LogTiming("Timing: fast-pass skipped reason=margin-not-blank");
                }
            }

            string ocrTextValue;
            IReadOnlyList<OcrWord> ocrWords;
            double ocrScaleFactor;
            long ocrMs;
            try
            {
                var ocrStopwatch = Stopwatch.StartNew();
                var ocrText = await _ocrEngine.RecognizeAsync(croppedBitmap ?? bitmap);
                ocrMs = ocrStopwatch.ElapsedMilliseconds;
                ocrTextValue = ocrText.Text;
                ocrWords = ocrText.Words;
                ocrScaleFactor = ocrText.OcrScaleFactor;
            }
            finally
            {
                croppedBitmap?.Dispose();
            }

            var totalMs = totalStopwatch.ElapsedMilliseconds;

            // Structured word dump (branch brief item 7), alongside the
            // flat-text diagnostic log v0 already had — see OcrLogger.LogRead.
            OcrLogger.LogRead(captureMs, ocrMs, totalMs, ocrTextValue, ocrWords);

            return new OcrCaptureResult
            {
                Words = ocrWords,
                RawText = ocrTextValue,
                CaptureMs = captureMs,
                CaptureRegionResolveMs = regionResolveMs,
                CaptureHideWaitMs = hideWaitMs,
                CaptureBlitMs = blitMs,
                OcrMs = ocrMs,
                TotalMs = totalMs,
                CharCount = ocrTextValue.Length,
                OcrScaleFactor = ocrScaleFactor,
                RegionWidth = region.Width,
                RegionHeight = region.Height,
                Crop = appliedCrop
            };
        }
        catch (Exception ex)
        {
            OcrLogger.LogError(ex);
            return new OcrCaptureResult
            {
                Error = $"OCR capture/read failed: {ex.Message}"
            };
        }
    }

    /// <summary>
    /// Reads the captured pixels once and asks BlankMarginCheck which of
    /// the candidate's trimmed margins are provably blank. Null (read the
    /// whole bitmap) when none are, or when the pixels cannot be read —
    /// never throws.
    /// </summary>
    private static CropGeometry? TryRefineCrop(Bitmap bitmap, CropGeometry candidate)
    {
        try
        {
            var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var stride = Math.Abs(data.Stride);
                var bytes = new byte[stride * data.Height];
                Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                return data.Stride > 0
                    ? BlankMarginCheck.Refine(bytes, stride, bitmap.Width, bitmap.Height, candidate)
                    : null; // bottom-up DIB: not what CopyFromScreen produces; just read everything
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The actual hide -&gt; capture -&gt; restore sequence backing the
    /// SELF-OCCLUSION GUARD doc above. Kept as its own method (rather than
    /// inlined in ReadSourceFromOcrAsync) so the finally/restore-even-on-
    /// exception guarantee is easy to see is unconditional, mirroring
    /// Uia/FieldReader.cs ReadSource's tab select/read/restore pattern.
    ///
    /// Returns hide-wait and blit elapsed time separately (latency-fix
    /// diagnosis, branch brief item 2) so ReadSourceFromOcrAsync can log
    /// them as distinct sub-parts of the "capture" bucket instead of one
    /// opaque number. HideWaitMs is 0 when overlayVisibilityController is
    /// null (no guard requested) OR when MainWindow's
    /// SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) succeeded at
    /// startup, in which case HideForCaptureAsync/RestoreAfterCapture are
    /// no-ops — see MainWindow.xaml.cs.
    /// </summary>
    private static async Task<(Bitmap Bitmap, long HideWaitMs, long BlitMs)> CaptureRegionGuardedAsync(Rectangle region, IOverlayVisibilityController? overlayVisibilityController)
    {
        if (overlayVisibilityController is null)
        {
            var unguardedStopwatch = Stopwatch.StartNew();
            var unguardedBitmap = EscriptImageCapture.CaptureRegion(region);
            return (unguardedBitmap, 0, unguardedStopwatch.ElapsedMilliseconds);
        }

        var hideWaitStopwatch = Stopwatch.StartNew();
        await overlayVisibilityController.HideForCaptureAsync();
        var hideWaitMs = hideWaitStopwatch.ElapsedMilliseconds;

        var blitStopwatch = Stopwatch.StartNew();
        try
        {
            var bitmap = EscriptImageCapture.CaptureRegion(region);
            return (bitmap, hideWaitMs, blitStopwatch.ElapsedMilliseconds);
        }
        finally
        {
            // ALWAYS restore, success or exception — the pharmacist must
            // never be left with the overlay hidden because a capture
            // failed partway through.
            overlayVisibilityController.RestoreAfterCapture();
        }
    }

    /// <summary>
    /// v1 cheap pre-gate: is there enough OCR text to bother sending to
    /// the engine at all? v0's IsSourceUsable checked the PARSED record
    /// for patient name + drug name both present — that check no longer
    /// exists here since parsing moved to the TS engine (see class doc).
    /// This is deliberately a much cheaper heuristic (a minimum word
    /// count) rather than re-implementing field detection twice: a
    /// genuinely bad/empty capture will have very few recognized words,
    /// while a real e-script pane (13 labels + 13 values, at minimum)
    /// always has well more than this threshold. A capture that passes
    /// this gate but still doesn't parse into a usable record surfaces
    /// as "not provided" (yellow) verdicts from the engine itself, not a
    /// hard error — see src/ocr/parseEscriptOcr.ts's "never associate a
    /// misassigned value" philosophy. Threshold picked conservatively
    /// low (not tuned against a real capture — flagged in branch report).
    /// </summary>
    private const int MinUsableWordCount = 10;

    public static bool IsSourceUsable(IReadOnlyList<OcrWord> words)
    {
        return words.Count(w => !string.IsNullOrWhiteSpace(w.Text)) >= MinUsableWordCount;
    }
}
