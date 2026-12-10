using System;
using System.Collections.Generic;
using System.Linq;
using RxVerifyOverlay.Models;

namespace RxVerifyOverlay.Ocr;

/// <summary>
/// Size of the capture region the OCR was asked to read versus the full
/// region the pane normally has — see <see cref="OcrExtentMemory"/>. The
/// crop always keeps the region's top-left origin (so every OCR word's
/// (x, y) means exactly what it would in a full read) and only ever trims
/// the RIGHT and/or BOTTOM blank margin.
/// </summary>
public readonly record struct CropGeometry(int RegionWidth, int RegionHeight, int CropWidth, int CropHeight)
{
    public bool TrimmedRight => CropWidth < RegionWidth;
    public bool TrimmedBottom => CropHeight < RegionHeight;
    public bool IsTrimmed => TrimmedRight || TrimmedBottom;
}

public enum FastPassOutcome
{
    /// <summary>The small-area read found every key field and nothing was cut off — use it, skip the full read.</summary>
    Accept,

    /// <summary>Too few OCR words in the small area.</summary>
    FallbackSparse,

    /// <summary>No "Escript" marker in the small area (the marker may simply have been trimmed away) — only the full read can prove this really is not an e-script.</summary>
    FallbackNotEscript,

    /// <summary>The engine reported an error or returned no result for the small-area words.</summary>
    FallbackEngineError,

    /// <summary>At least one key field has no usable source value in the small-area read.</summary>
    FallbackKeyFieldMissing,

    /// <summary>Text reaches the trimmed edge of the small area, so the pane may continue past it.</summary>
    FallbackCropEdgeTouched,

    /// <summary>The text size in this read differs from the size the area was learned at (different DPI/scale/zoom with the same pixel size), so the learned area does not describe this screen.</summary>
    FallbackScaleChanged
}

/// <summary>
/// "Read a small area, look for the key info" (Will, MSG#1850) — the pure
/// decision half. A first-pass OCR of only the part of the Escript pane
/// that previously held text (see <see cref="OcrExtentMemory"/>) is used
/// ONLY when it gives the same answer the full read would.
///
/// THE PROOF is not in this class: OcrFieldReader captures the FULL
/// region and trims a margin only where <see cref="BlankMarginCheck"/>
/// shows the captured pixels are one flat colour — a margin that cannot
/// hold a glyph — so nothing any comparator reads (Substitutions/DAW,
/// phone, addresses, an "Available" date, notes) can be hiding in what
/// was not read, even a field the previous Rx did not have. Every pixel
/// that is read is read at the same 2x scale and origin as a full read.
///
/// This class is the DEFENSE IN DEPTH on top of that proof; ANY doubt
/// falls back to the full read in the same refresh (today's behavior):
///
///   1. the text size matches what the area was learned at (a DPI/zoom
///      change with the same pixel size means the memory is not about
///      this screen);
///   2. no text sits within a guard distance of an edge that was trimmed;
///   3. every key field the engine compares came back with a usable
///      source value (not missing, not "unparseable").
///
/// Pure/static, no WPF/UIA/WinRT — unit-tested in FastPassPolicyTests.
/// </summary>
public static class FastPassPolicy
{
    /// <summary>
    /// Fields whose SOURCE value must be present for the fast pass to be
    /// trusted. Address and phone fields are excluded on purpose: some real
    /// e-scripts never carry them, and requiring them would make the fast
    /// pass fail on every such Rx. DAW is a checkbox, not text.
    /// </summary>
    public static readonly IReadOnlyList<string> KeyFields = new[]
    {
        "patientName",
        "patientDOB",
        "prescriberName",
        "prescriberNpi",
        "dateWritten",
        "quantity",
        "refills",
        "drug",
        "sig"
    };

    /// <summary>Median OCR word height — a proxy for the text size at this screen's DPI/scale. Zero for an empty list.</summary>
    public static double MedianWordHeight(IReadOnlyList<OcrWord> words)
    {
        var heights = words.Where(w => !string.IsNullOrWhiteSpace(w.Text) && w.H > 0).Select(w => w.H).OrderBy(h => h).ToList();
        if (heights.Count == 0) return 0;
        return heights[heights.Count / 2];
    }

    /// <summary>How far the median text height may differ from the learned one (as a fraction of the learned one) and still count as the same screen scale.</summary>
    public const double ScaleTolerance = 0.10;

    /// <summary>
    /// True when the text size now matches the size the area was learned at
    /// (within <see cref="ScaleTolerance"/>). The learned area is keyed on
    /// the region's pixel size only, so the same WxH at a different DPI or
    /// zoom would otherwise reuse an area measured for different text.
    /// Either height unknown (&lt;= 0) counts as NOT agreeing.
    /// </summary>
    public static bool MedianHeightsAgree(double learned, double current)
    {
        if (learned <= 0 || current <= 0) return false;
        return Math.Abs(current - learned) <= learned * ScaleTolerance;
    }

    /// <summary>Blank margin kept beyond the learned text extent: about 5 text lines, never less than 60px.</summary>
    public static int MarginFor(double medianWordHeight) => (int)Math.Ceiling(Math.Max(60.0, 5.0 * medianWordHeight));

    /// <summary>Distance from a trimmed edge inside which text means "might be cut off": about 2 text lines, never less than 24px. Always smaller than <see cref="MarginFor"/>.</summary>
    public static int GuardFor(double medianWordHeight) => (int)Math.Ceiling(Math.Max(24.0, 2.0 * medianWordHeight));

    /// <summary>
    /// True when no recognized word comes within the guard distance of a
    /// TRIMMED edge (untrimmed edges are the real pane edge, so text there
    /// is normal and never counts). Empty word lists are trivially clear.
    /// </summary>
    public static bool CropEdgesClear(IReadOnlyList<OcrWord> words, CropGeometry crop)
    {
        if (!crop.IsTrimmed) return true;

        var guard = GuardFor(MedianWordHeight(words));
        foreach (var word in words)
        {
            if (string.IsNullOrWhiteSpace(word.Text)) continue;
            if (crop.TrimmedRight && word.X + word.W > crop.CropWidth - guard) return false;
            if (crop.TrimmedBottom && word.Y + word.H > crop.CropHeight - guard) return false;
        }

        return true;
    }

    /// <summary>
    /// A key field counts as found only when its SOURCE (OCR) value is
    /// non-blank AND the comparator could parse it (reason code not
    /// "unparseable_*"). "not_provided" alone is NOT disqualifying: the
    /// comparators use it for a missing ENTERED value too, which says
    /// nothing about whether the OCR found the source value.
    /// </summary>
    public static bool IsKeyFieldUsable(FieldVerdict? verdict) =>
        verdict is not null
        && !string.IsNullOrWhiteSpace(verdict.SourceValue)
        && !(verdict.ReasonCode ?? "").StartsWith("unparseable", StringComparison.Ordinal);

    /// <summary>Key fields that are missing or unusable in <paramref name="result"/> (empty list = all found). A verdict absent from the result counts as missing.</summary>
    public static IReadOnlyList<string> MissingKeyFields(VerifyResult result)
    {
        var missing = new List<string>();
        foreach (var field in KeyFields)
        {
            var verdict = result.Verdicts.FirstOrDefault(v => v.Field == field);
            if (!IsKeyFieldUsable(verdict)) missing.Add(field);
        }

        return missing;
    }

    /// <summary>
    /// The one decision: may this small-area read stand in for the full
    /// read? <paramref name="usability"/> is OcrSourceUsability.Evaluate on
    /// the small-area words; <paramref name="engineResult"/> is the engine's
    /// Phase 1 result for those same words (null when it could not run).
    /// Checks run cheapest-and-most-fundamental first; the first failing
    /// check names the fallback reason (numbers/enum names only — safe to log).
    /// </summary>
    public static FastPassOutcome Decide(
        OcrSourceUsabilityDecision usability,
        VerifyResult? engineResult,
        IReadOnlyList<OcrWord> words,
        CropGeometry crop,
        double learnedMedianWordHeight)
    {
        if (usability == OcrSourceUsabilityDecision.TooSparse) return FastPassOutcome.FallbackSparse;
        if (usability == OcrSourceUsabilityDecision.NotAnEscript) return FastPassOutcome.FallbackNotEscript;
        if (engineResult is null || !string.IsNullOrEmpty(engineResult.Error)) return FastPassOutcome.FallbackEngineError;
        if (!MedianHeightsAgree(learnedMedianWordHeight, MedianWordHeight(words))) return FastPassOutcome.FallbackScaleChanged;
        if (!CropEdgesClear(words, crop)) return FastPassOutcome.FallbackCropEdgeTouched;
        if (MissingKeyFields(engineResult).Count > 0) return FastPassOutcome.FallbackKeyFieldMissing;
        return FastPassOutcome.Accept;
    }
}

/// <summary>
/// Remembers how much of the Escript capture region actually held text the
/// last time a COMPLETE full read happened (all key fields found), so the
/// next new-Rx read can PROPOSE to OCR just that area plus a safety margin.
/// It is only a proposal: the margin it would drop must still be proven
/// blank in the new capture (BlankMarginCheck), because the next Rx may have
/// text this one did not. Learned
/// only from full reads, never from fast ones; reset on any fallback so a
/// longer-than-usual Rx costs one wasted attempt and then re-learns.
/// Single-threaded (UI thread) — no locking.
/// </summary>
public sealed class OcrExtentMemory
{
    /// <summary>Not worth a second code path unless the small area saves at least this share of the pixels.</summary>
    public const double MinSavingFraction = 0.15;

    private int _regionWidth;
    private int _regionHeight;
    private int _cropWidth;
    private int _cropHeight;
    private bool _learned;
    private double _medianWordHeight;

    public bool HasMemory => _learned;

    /// <summary>Median OCR word height of the full read the area was learned from (0 when nothing learned) — compared against the fast read's own by <see cref="FastPassPolicy.MedianHeightsAgree"/>.</summary>
    public double LearnedMedianWordHeight => _learned ? _medianWordHeight : 0;

    public void Reset() => _learned = false;

    /// <summary>
    /// Records the text extent of a complete full read. Call only when the
    /// read passed usability and every key field was found
    /// (FastPassPolicy.MissingKeyFields is empty).
    /// </summary>
    public void Learn(IReadOnlyList<OcrWord> words, int regionWidth, int regionHeight)
    {
        if (regionWidth <= 0 || regionHeight <= 0) { Reset(); return; }

        double maxRight = 0, maxBottom = 0;
        foreach (var word in words)
        {
            if (string.IsNullOrWhiteSpace(word.Text)) continue;
            maxRight = Math.Max(maxRight, word.X + word.W);
            maxBottom = Math.Max(maxBottom, word.Y + word.H);
        }

        if (maxRight <= 0 || maxBottom <= 0) { Reset(); return; }

        var median = FastPassPolicy.MedianWordHeight(words);
        if (median <= 0) { Reset(); return; }

        var margin = FastPassPolicy.MarginFor(median);
        _medianWordHeight = median;
        _regionWidth = regionWidth;
        _regionHeight = regionHeight;
        _cropWidth = (int)Math.Min(regionWidth, Math.Ceiling(maxRight) + margin);
        _cropHeight = (int)Math.Min(regionHeight, Math.Ceiling(maxBottom) + margin);
        _learned = true;
    }

    /// <summary>
    /// The small area to try for a region of this exact size, or false when
    /// nothing is learned, the region changed size (window resized, another
    /// monitor, explicit-region edit), or the saving is too small to matter.
    /// </summary>
    public bool TryGetCrop(int regionWidth, int regionHeight, out CropGeometry crop)
    {
        crop = default;
        if (!_learned || regionWidth != _regionWidth || regionHeight != _regionHeight) return false;

        var candidate = new CropGeometry(regionWidth, regionHeight, _cropWidth, _cropHeight);
        var savedFraction = 1.0 - ((double)_cropWidth * _cropHeight) / ((double)regionWidth * regionHeight);
        if (!candidate.IsTrimmed || savedFraction < MinSavingFraction) return false;

        crop = candidate;
        return true;
    }
}
