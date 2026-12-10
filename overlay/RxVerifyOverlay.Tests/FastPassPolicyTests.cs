using System.Collections.Generic;
using System.Linq;
using RxVerifyOverlay.Models;
using RxVerifyOverlay.Ocr;
using Xunit;

namespace RxVerifyOverlay.Tests;

/// <summary>
/// Unit tests for FastPassPolicy / OcrExtentMemory (Ocr/FastPassPolicy.cs) —
/// the pure "may a small-area first read stand in for the full read" decision
/// (Will, MSG#1850). Synthetic words/verdicts only.
/// </summary>
public class FastPassPolicyTests
{
    private static OcrWord Word(string text, double x, double y, double w = 40, double h = 12) =>
        new() { Text = text, X = x, Y = y, W = w, H = h };

    private static FieldVerdict Verdict(string field, string? source, string reason = "match") =>
        new() { Field = field, SourceValue = source, ReasonCode = reason };

    private static VerifyResult CompleteResult() => new()
    {
        Verdicts = FastPassPolicy.KeyFields.Select(f => Verdict(f, "synthetic-" + f)).ToList()
    };

    private static List<OcrWord> WordsWithin(int maxX, int maxY) => new()
    {
        Word("alpha", 10, 10),
        Word("beta", maxX - 80, maxY - 40)
    };

    private static readonly CropGeometry TrimmedCrop = new(RegionWidth: 1000, RegionHeight: 800, CropWidth: 600, CropHeight: 500);
    private static readonly CropGeometry UntrimmedCrop = new(RegionWidth: 1000, RegionHeight: 800, CropWidth: 1000, CropHeight: 800);

    // ---- Decide ---------------------------------------------------------

    [Fact]
    public void Accepts_WhenUsableAllKeyFieldsFoundAndEdgesClear()
    {
        var outcome = FastPassPolicy.Decide(OcrSourceUsabilityDecision.Usable, CompleteResult(), WordsWithin(300, 200), TrimmedCrop, LearnedMedian);
        Assert.Equal(FastPassOutcome.Accept, outcome);
    }

    [Fact]
    public void FallsBack_WhenSparse()
    {
        var outcome = FastPassPolicy.Decide(OcrSourceUsabilityDecision.TooSparse, CompleteResult(), WordsWithin(300, 200), TrimmedCrop, LearnedMedian);
        Assert.Equal(FastPassOutcome.FallbackSparse, outcome);
    }

    [Fact]
    public void FallsBack_WhenEscriptMarkerMissing_BecauseItMayHaveBeenTrimmedAway()
    {
        var outcome = FastPassPolicy.Decide(OcrSourceUsabilityDecision.NotAnEscript, null, WordsWithin(300, 200), TrimmedCrop, LearnedMedian);
        Assert.Equal(FastPassOutcome.FallbackNotEscript, outcome);
    }

    [Fact]
    public void FallsBack_WhenEngineResultMissingOrErrored()
    {
        Assert.Equal(FastPassOutcome.FallbackEngineError,
            FastPassPolicy.Decide(OcrSourceUsabilityDecision.Usable, null, WordsWithin(300, 200), TrimmedCrop, LearnedMedian));

        var errored = CompleteResult();
        errored.Error = "engine unavailable";
        Assert.Equal(FastPassOutcome.FallbackEngineError,
            FastPassPolicy.Decide(OcrSourceUsabilityDecision.Usable, errored, WordsWithin(300, 200), TrimmedCrop, LearnedMedian));
    }

    [Fact]
    public void FallsBack_WhenAKeyFieldIsMissing()
    {
        var result = CompleteResult();
        result.Verdicts.RemoveAll(v => v.Field == "sig");

        var outcome = FastPassPolicy.Decide(OcrSourceUsabilityDecision.Usable, result, WordsWithin(300, 200), TrimmedCrop, LearnedMedian);
        Assert.Equal(FastPassOutcome.FallbackKeyFieldMissing, outcome);
    }

    [Fact]
    public void FallsBack_WhenAKeyFieldHasBlankSource()
    {
        var result = CompleteResult();
        result.Verdicts.First(v => v.Field == "quantity").SourceValue = "  ";

        var outcome = FastPassPolicy.Decide(OcrSourceUsabilityDecision.Usable, result, WordsWithin(300, 200), TrimmedCrop, LearnedMedian);
        Assert.Equal(FastPassOutcome.FallbackKeyFieldMissing, outcome);
    }

    [Fact]
    public void FallsBack_WhenAKeyFieldIsUnparseable()
    {
        var result = CompleteResult();
        var refills = result.Verdicts.First(v => v.Field == "refills");
        refills.ReasonCode = "unparseable_source";

        var outcome = FastPassPolicy.Decide(OcrSourceUsabilityDecision.Usable, result, WordsWithin(300, 200), TrimmedCrop, LearnedMedian);
        Assert.Equal(FastPassOutcome.FallbackKeyFieldMissing, outcome);
    }

    [Fact]
    public void NotProvidedReason_DoesNotDisqualifyWhenSourceValueIsPresent()
    {
        // "not_provided" is also used when the ENTERED value is missing — says nothing about the OCR source.
        var result = CompleteResult();
        result.Verdicts.First(v => v.Field == "dateWritten").ReasonCode = "not_provided";

        var outcome = FastPassPolicy.Decide(OcrSourceUsabilityDecision.Usable, result, WordsWithin(300, 200), TrimmedCrop, LearnedMedian);
        Assert.Equal(FastPassOutcome.Accept, outcome);
    }

    [Fact]
    public void FallsBack_WhenTextTouchesTheTrimmedRightEdge()
    {
        var words = new List<OcrWord> { Word("alpha", 10, 10), Word("edge", 590 - 40, 20) }; // right = 590, crop width 600, guard 24
        var outcome = FastPassPolicy.Decide(OcrSourceUsabilityDecision.Usable, CompleteResult(), words, TrimmedCrop, LearnedMedian);
        Assert.Equal(FastPassOutcome.FallbackCropEdgeTouched, outcome);
    }

    [Fact]
    public void FallsBack_WhenTextTouchesTheTrimmedBottomEdge()
    {
        var words = new List<OcrWord> { Word("alpha", 10, 10), Word("edge", 20, 500 - 12 - 5) }; // bottom = 495, crop height 500
        var outcome = FastPassPolicy.Decide(OcrSourceUsabilityDecision.Usable, CompleteResult(), words, TrimmedCrop, LearnedMedian);
        Assert.Equal(FastPassOutcome.FallbackCropEdgeTouched, outcome);
    }

    // ---- scale (DPI/zoom) guard ----------------------------------------

    private const double LearnedMedian = 12;

    [Fact]
    public void FallsBack_WhenTextSizeDiffersFromWhatWasLearned()
    {
        // Same pixel-size region, but this screen's text is 2x taller (e.g. different DPI): the learned area is not about this screen.
        var bigWords = new List<OcrWord> { Word("alpha", 10, 10, 80, 24), Word("beta", 220, 160, 80, 24) };
        var outcome = FastPassPolicy.Decide(OcrSourceUsabilityDecision.Usable, CompleteResult(), bigWords, TrimmedCrop, LearnedMedian);
        Assert.Equal(FastPassOutcome.FallbackScaleChanged, outcome);
    }

    [Fact]
    public void FallsBack_WhenNothingWasLearnedAboutTextSize()
    {
        var outcome = FastPassPolicy.Decide(OcrSourceUsabilityDecision.Usable, CompleteResult(), WordsWithin(300, 200), TrimmedCrop, 0);
        Assert.Equal(FastPassOutcome.FallbackScaleChanged, outcome);
    }

    [Fact]
    public void Accepts_WhenTextSizeIsWithinTolerance()
    {
        // 13px vs learned 12px = +8.3%, inside the 10% tolerance.
        var words = new List<OcrWord> { Word("alpha", 10, 10, 40, 13), Word("beta", 220, 160, 40, 13) };
        var outcome = FastPassPolicy.Decide(OcrSourceUsabilityDecision.Usable, CompleteResult(), words, TrimmedCrop, LearnedMedian);
        Assert.Equal(FastPassOutcome.Accept, outcome);
    }

    [Theory]
    [InlineData(12, 12, true)]
    [InlineData(12, 13.1, true)]   // just inside +10%
    [InlineData(12, 13.4, false)]
    [InlineData(12, 10.9, true)]   // just inside -10%
    [InlineData(12, 10.6, false)]
    [InlineData(0, 12, false)]
    [InlineData(12, 0, false)]
    [InlineData(-1, -1, false)]
    public void MedianHeightsAgree_UsesAboutTenPercent(double learned, double current, bool expected)
    {
        Assert.Equal(expected, FastPassPolicy.MedianHeightsAgree(learned, current));
    }

    // ---- edge guard -----------------------------------------------------

    [Fact]
    public void EdgesClear_IsTriviallyTrueForAnUntrimmedCrop()
    {
        var words = new List<OcrWord> { Word("far", 980, 790, 18, 8) };
        Assert.True(FastPassPolicy.CropEdgesClear(words, UntrimmedCrop));
    }

    [Fact]
    public void EdgesClear_IgnoresTheUntrimmedAxis()
    {
        // Only the right edge is trimmed; text at the (real) bottom edge is normal.
        var rightOnly = new CropGeometry(1000, 800, 600, 800);
        var words = new List<OcrWord> { Word("low", 20, 780, 40, 18) };
        Assert.True(FastPassPolicy.CropEdgesClear(words, rightOnly));
    }

    [Fact]
    public void EdgesClear_IgnoresBlankWords()
    {
        var words = new List<OcrWord> { Word("", 590, 20), Word("ok", 10, 10) };
        Assert.True(FastPassPolicy.CropEdgesClear(words, TrimmedCrop));
    }

    // ---- margins --------------------------------------------------------

    [Theory]
    [InlineData(0, 60)]
    [InlineData(10, 60)]
    [InlineData(12, 60)]
    [InlineData(20, 100)]
    public void MarginFor_IsFiveLinesWithAFloor(double medianHeight, int expected)
    {
        Assert.Equal(expected, FastPassPolicy.MarginFor(medianHeight));
    }

    [Fact]
    public void GuardIsAlwaysSmallerThanMargin()
    {
        foreach (var h in new[] { 0.0, 8, 12, 20, 40, 100 })
        {
            Assert.True(FastPassPolicy.GuardFor(h) < FastPassPolicy.MarginFor(h));
        }
    }

    [Fact]
    public void MedianWordHeight_IgnoresBlankWordsAndHandlesEmpty()
    {
        Assert.Equal(0, FastPassPolicy.MedianWordHeight(new List<OcrWord>()));

        var words = new List<OcrWord> { Word("a", 0, 0, 10, 10), Word("", 0, 0, 10, 99), Word("b", 0, 0, 10, 14), Word("c", 0, 0, 10, 12) };
        Assert.Equal(12, FastPassPolicy.MedianWordHeight(words));
    }

    // ---- key-field completeness ----------------------------------------

    [Fact]
    public void MissingKeyFields_ListsEveryMissingOne()
    {
        var result = CompleteResult();
        result.Verdicts.RemoveAll(v => v.Field is "drug" or "prescriberNpi");

        var missing = FastPassPolicy.MissingKeyFields(result);
        Assert.Equal(new[] { "prescriberNpi", "drug" }, missing.ToArray());
    }

    [Fact]
    public void MissingKeyFields_IsEmptyForACompleteResult()
    {
        Assert.Empty(FastPassPolicy.MissingKeyFields(CompleteResult()));
    }

    [Fact]
    public void AddressAndPhoneAreNotKeyFields()
    {
        Assert.DoesNotContain("patientAddress", FastPassPolicy.KeyFields);
        Assert.DoesNotContain("prescriberAddress", FastPassPolicy.KeyFields);
        Assert.DoesNotContain("daw", FastPassPolicy.KeyFields);
    }
}

public class OcrExtentMemoryTests
{
    private static OcrWord Word(string text, double x, double y, double w = 40, double h = 12) =>
        new() { Text = text, X = x, Y = y, W = w, H = h };

    [Fact]
    public void NothingLearned_GivesNoCrop()
    {
        var memory = new OcrExtentMemory();
        Assert.False(memory.HasMemory);
        Assert.False(memory.TryGetCrop(1000, 800, out _));
    }

    [Fact]
    public void Learn_ThenCropIsExtentPlusMargin()
    {
        var memory = new OcrExtentMemory();
        memory.Learn(new List<OcrWord> { Word("a", 10, 10), Word("b", 300, 200, 40, 12) }, 1000, 800);

        Assert.True(memory.TryGetCrop(1000, 800, out var crop));
        Assert.Equal(340 + 60, crop.CropWidth);   // maxRight 340 + 60px floor margin
        Assert.Equal(212 + 60, crop.CropHeight);  // maxBottom 212 + 60px floor margin
        Assert.Equal(1000, crop.RegionWidth);
        Assert.Equal(800, crop.RegionHeight);
        Assert.True(crop.IsTrimmed);
    }

    [Fact]
    public void CropNeverExceedsTheRegion()
    {
        var memory = new OcrExtentMemory();
        // maxRight 990 + 60 margin > 1000 -> width clamps to the region; height is small, so a crop is worthwhile.
        memory.Learn(new List<OcrWord> { Word("a", 10, 10), Word("b", 900, 100, 90, 12) }, 1000, 800);

        Assert.True(memory.TryGetCrop(1000, 800, out var crop));
        Assert.Equal(1000, crop.CropWidth);
        Assert.Equal(112 + 60, crop.CropHeight);
        Assert.True(crop.TrimmedBottom);
        Assert.False(crop.TrimmedRight);
    }

    [Fact]
    public void ResizedRegion_GivesNoCrop()
    {
        var memory = new OcrExtentMemory();
        memory.Learn(new List<OcrWord> { Word("a", 10, 10), Word("b", 300, 200) }, 1000, 800);

        Assert.False(memory.TryGetCrop(1200, 800, out _));
        Assert.False(memory.TryGetCrop(1000, 900, out _));
    }

    [Fact]
    public void Learn_RemembersTheMedianWordHeight()
    {
        var memory = new OcrExtentMemory();
        Assert.Equal(0, memory.LearnedMedianWordHeight);

        memory.Learn(new List<OcrWord> { Word("a", 10, 10, 40, 10), Word("b", 300, 200, 40, 12), Word("c", 100, 100, 40, 14) }, 1000, 800);
        Assert.Equal(12, memory.LearnedMedianWordHeight);

        memory.Reset();
        Assert.Equal(0, memory.LearnedMedianWordHeight);
    }

    [Fact]
    public void Learn_WithNoMeasurableTextHeight_LearnsNothing()
    {
        var memory = new OcrExtentMemory();
        memory.Learn(new List<OcrWord> { Word("a", 10, 10, 40, 0), Word("b", 300, 200, 40, 0) }, 1000, 800);
        Assert.False(memory.HasMemory);
    }

    [Fact]
    public void Reset_ForgetsTheExtent()
    {
        var memory = new OcrExtentMemory();
        memory.Learn(new List<OcrWord> { Word("a", 10, 10), Word("b", 300, 200) }, 1000, 800);
        memory.Reset();

        Assert.False(memory.HasMemory);
        Assert.False(memory.TryGetCrop(1000, 800, out _));
    }

    [Fact]
    public void TooSmallASaving_GivesNoCrop()
    {
        var memory = new OcrExtentMemory();
        // Text fills almost the whole region: the small area would save < 15% of the pixels.
        memory.Learn(new List<OcrWord> { Word("a", 10, 10), Word("b", 850, 650, 90, 12) }, 1000, 800);

        Assert.False(memory.TryGetCrop(1000, 800, out _));
    }

    [Fact]
    public void LearningFromNoTextOrBadRegion_ClearsMemory()
    {
        var memory = new OcrExtentMemory();
        memory.Learn(new List<OcrWord> { Word("a", 10, 10), Word("b", 300, 200) }, 1000, 800);

        memory.Learn(new List<OcrWord> { Word("", 5, 5) }, 1000, 800);
        Assert.False(memory.HasMemory);

        memory.Learn(new List<OcrWord> { Word("a", 10, 10) }, 0, 800);
        Assert.False(memory.HasMemory);
    }
}
