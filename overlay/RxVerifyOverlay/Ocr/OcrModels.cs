using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using RxVerifyOverlay.Models;

namespace RxVerifyOverlay.Ocr;

/// <summary>
/// Raw OCR output for one recognized region — text (both as one blob and
/// split into the lines the OCR engine itself detected) PLUS, as of v1,
/// every recognized WORD with its on-screen bounding box (Words). Kept
/// engine-agnostic (no Windows.Media.Ocr types here) so IOcrEngine could
/// be swapped for a Tesseract implementation later without touching any
/// caller (see IOcrEngine doc) — Words uses the plain Models.OcrWord DTO,
/// not WinRT's own OcrWord type.
///
/// WHY WORDS NOW MATTER (v1): the TS engine's src/ocr/parseEscriptOcr.ts
/// needs real (x, y, w, h) geometry to reconstruct the on-screen layout
/// (lines, label-vs-value blocks) and to skip the toolbar — Text/Lines
/// alone (v0's only output) can't support that. Text/Lines are kept
/// unchanged for diagnostics/logging (Ocr/OcrLogger.cs, the overlay's
/// "Raw OCR text" view) — they're just no longer what gets parsed.
/// </summary>
public sealed class OcrTextResult
{
    public string Text { get; init; } = "";
    public IReadOnlyList<string> Lines { get; init; } = Array.Empty<string>();
    public IReadOnlyList<OcrWord> Words { get; init; } = Array.Empty<OcrWord>();

    /// <summary>
    /// Small-text accuracy fix: how much the engine upscaled the
    /// captured bitmap before recognizing it (e.g. 2.0 = 2x), purely for
    /// diagnostics — see WindowsMediaOcrEngine's UPSCALE doc. Words'
    /// (x, y, w, h) are ALREADY divided back down to the ORIGINAL
    /// captured-bitmap coordinate space by the engine before this result
    /// is returned, so this factor carries no information callers need
    /// for geometry — it exists only so Will's logs can confirm
    /// upscaling is actually active (see Ocr/OcrCaptureResult.cs
    /// OcrScaleFactor / ViewModels/OverlayViewModel.cs OcrStatusText).
    /// Defaults to 1.0 (no upscaling) for any IOcrEngine implementation
    /// that doesn't set it.
    /// </summary>
    public double OcrScaleFactor { get; init; } = 1.0;
}

/// <summary>
/// Small seam between "read text off a bitmap" and everything that
/// consumes it (capture, logging, parsing). WindowsMediaOcrEngine (this
/// branch's only implementation) wraps Windows.Media.Ocr.OcrEngine — see
/// that class's doc for the unpackaged-WinRT build risk. A future
/// Tesseract-based implementation (or any other local OCR engine) is a
/// drop-in behind this same interface; nothing else in the OCR pipeline
/// (EscriptImageCapture, OcrEscriptParser, OcrFieldReader, OcrLogger)
/// depends on which one is wired up.
/// </summary>
public interface IOcrEngine
{
    Task<OcrTextResult> RecognizeAsync(Bitmap bitmap, CancellationToken cancellationToken = default);
}

/// <summary>
/// Full result of one OCR source-read pass (Uia/OcrFieldReader.cs
/// ReadSourceFromOcrAsync): the structured OCR Words for the engine to
/// parse (v1 — see class doc on OcrTextResult.Words), PLUS every
/// diagnostic Will needs to judge OCR quality/speed on his own screen —
/// raw text, per-stage timing, char count. Error is non-null (and Words
/// is empty) on any capture/OCR failure; callers must check it before
/// trusting Words — see OverlayViewModel.RefreshAsync.
///
/// v0 HAD a `Record` property here (the C# OcrEscriptParser's parsed
/// PrescriptionRecord). RETIRED in v1: parsing moved entirely into the
/// TS engine (src/ocr/parseEscriptOcr.ts, called from src/cli.ts), which
/// EngineClient.VerifyAsync now sends Words to directly — see
/// Engine/EngineClient.cs VerifyAsync(IReadOnlyList&lt;OcrWord&gt;, ...).
/// The overlay no longer holds a parsed PrescriptionRecord for the
/// source side at all.
/// </summary>
public sealed class OcrCaptureResult
{
    public IReadOnlyList<OcrWord> Words { get; init; } = Array.Empty<OcrWord>();
    public string RawText { get; init; } = "";

    /// <summary>Sum of CaptureRegionResolveMs + CaptureHideWaitMs + CaptureBlitMs — see those three for the breakdown (latency-fix diagnosis: this used to be the ONLY capture number, and only covered hide-wait+blit, silently excluding region-resolve — see OcrFieldReader.ReadSourceFromOcrAsync).</summary>
    public long CaptureMs { get; init; }

    /// <summary>Time to resolve the screen rectangle to capture (Ocr/EscriptImageCapture.cs ResolveCaptureRegion) — a UIA tree walk on a cache miss, near-zero on a cache hit (see Ocr/CaptureRegionCache.cs).</summary>
    public long CaptureRegionResolveMs { get; init; }

    /// <summary>Time spent in IOverlayVisibilityController.HideForCaptureAsync — the overlay's hide + repaint-settle wait before the screen blit. Zero when the overlay was excluded from capture at the OS level (SetWindowDisplayAffinity) and the hide/show round-trip was skipped entirely — see MainWindow.xaml.cs.</summary>
    public long CaptureHideWaitMs { get; init; }

    /// <summary>Time for the actual GDI Graphics.CopyFromScreen blit (Ocr/EscriptImageCapture.cs CaptureRegion).</summary>
    public long CaptureBlitMs { get; init; }

    public long OcrMs { get; init; }
    public long TotalMs { get; init; }
    public int CharCount { get; init; }

    /// <summary>See OcrTextResult.OcrScaleFactor — passed straight through from the engine's result, diagnostics only.</summary>
    public double OcrScaleFactor { get; init; } = 1.0;

    /// <summary>Full capture-region size this read resolved (before any fast-pass crop) — what OcrExtentMemory is keyed on. Zero when the region could not be resolved.</summary>
    public int RegionWidth { get; init; }
    public int RegionHeight { get; init; }

    /// <summary>Non-null when this read OCR'd only a small top-left area of the region (fast first pass, see FastPassPolicy); null for a normal full read.</summary>
    public CropGeometry? Crop { get; init; }

    /// <summary>Non-null on any capture/recognition failure — see OcrFieldReader.ReadSourceFromOcrAsync's catch block. Words is empty in that case, never partially populated.</summary>
    public string? Error { get; init; }
}
