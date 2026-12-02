using System;
using System.Collections.Generic;
using System.Linq;
using RxVerifyOverlay.Diagnose;
using Xunit;

namespace RxVerifyOverlay.Tests.Diagnose;

/// <summary>Message building: single message vs numbered parts, nothing lost, nothing over 4000, preview == payload. Synthetic data only.</summary>
public class DiagnoseMessageBuilderTests
{
    private const string Build = "RxVerify build deadbeef 2026-12-02T10:15Z";

    private static List<string> Lines(int count, int width = 60)
    {
        var list = new List<string>();
        for (var i = 0; i < count; i++) list.Add($"L{i:D5} " + new string((char)('a' + i % 26), width));
        return list;
    }

    [Fact]
    public void FirstLineNamesTheCaptureAndTheBuild()
    {
        Assert.Equal("Diagnose capture — " + Build, DiagnoseMessageBuilder.FirstLine(Build));
    }

    [Fact]
    public void AShortCaptureIsOneMessageWithNoPartTag()
    {
        var body = Lines(5);
        var parts = DiagnoseMessageBuilder.BuildParts(Build, body);

        var only = Assert.Single(parts);
        Assert.StartsWith("Diagnose capture — " + Build + "\n", only);
        Assert.DoesNotContain("part 1 of", only);
        Assert.Equal(DiagnoseMessageBuilder.FirstLine(Build) + "\n" + string.Join("\n", body), only);
        Assert.True(only.Length <= DiagnoseMessageBuilder.MaxMessageChars);
    }

    [Fact]
    public void ALongCaptureIsSplitIntoNumberedPartsUnderTheLimit()
    {
        var body = Lines(300);
        var parts = DiagnoseMessageBuilder.BuildParts(Build, body);

        Assert.True(parts.Count > 1);
        for (var i = 0; i < parts.Count; i++)
        {
            Assert.True(parts[i].Length <= DiagnoseMessageBuilder.MaxMessageChars, $"part {i + 1} is {parts[i].Length} chars");
            var lines = parts[i].Split('\n');
            Assert.Equal(DiagnoseMessageBuilder.FirstLine(Build), lines[0]);
            Assert.Equal($"part {i + 1} of {parts.Count}", lines[1]);
        }
    }

    [Fact]
    public void SplittingLosesNothingAndCutsNoLine()
    {
        var body = Lines(300);
        var parts = DiagnoseMessageBuilder.BuildParts(Build, body);

        var rebuilt = parts.SelectMany(p => p.Split('\n').Skip(2)).ToList();
        Assert.Equal(body, rebuilt);
    }

    [Fact]
    public void ACaptureOfExactlyTheLimitStaysOneMessage()
    {
        var first = DiagnoseMessageBuilder.FirstLine(Build);
        var pad = DiagnoseMessageBuilder.MaxMessageChars - first.Length - 1;
        var parts = DiagnoseMessageBuilder.BuildParts(Build, new[] { new string('x', pad) });
        Assert.Single(parts);
        Assert.Equal(DiagnoseMessageBuilder.MaxMessageChars, parts[0].Length);

        var over = DiagnoseMessageBuilder.BuildParts(Build, new[] { new string('x', pad + 1) });
        Assert.True(over.Count > 1);
        Assert.All(over, p => Assert.True(p.Length <= DiagnoseMessageBuilder.MaxMessageChars));
    }

    [Fact]
    public void AnOverlongSingleLineIsSplitNotDropped()
    {
        var body = new List<string> { new string('z', 9000) };
        var parts = DiagnoseMessageBuilder.BuildParts(Build, body);

        Assert.True(parts.Count > 1);
        var total = parts.SelectMany(p => p.Split('\n').Skip(2)).Sum(l => l.Length);
        Assert.Equal(9000, total);
        Assert.All(parts, p => Assert.True(p.Length <= DiagnoseMessageBuilder.MaxMessageChars));
    }

    [Fact]
    public void MoreThanMaxPartsIsTrimmedFromTheEndWithAnExplicitMarker()
    {
        var body = Lines(5000);
        var parts = DiagnoseMessageBuilder.BuildParts(Build, body, maxParts: 5);

        Assert.Equal(5, parts.Count);
        Assert.All(parts, p => Assert.True(p.Length <= DiagnoseMessageBuilder.MaxMessageChars));
        var last = parts[^1].Split('\n');
        Assert.Matches(@"^\(capture trimmed: \d+ line\(s\) at the end not listed; it would need more than 5 messages\)$", last[^1]);

        // The kept lines are an exact prefix of the body; the marker's number accounts for the rest.
        var kept = parts.SelectMany(p => p.Split('\n').Skip(2)).ToList();
        kept.RemoveAt(kept.Count - 1); // marker
        Assert.Equal(body.Take(kept.Count).ToList(), kept);
        var dropped = int.Parse(System.Text.RegularExpressions.Regex.Match(last[^1], @"\d+").Value);
        Assert.Equal(body.Count - kept.Count, dropped);
    }

    [Fact]
    public void TheDefaultCapIsFortyMessages()
    {
        Assert.Equal(40, DiagnoseMessageBuilder.MaxParts);
        var parts = DiagnoseMessageBuilder.BuildParts(Build, Lines(20000));
        Assert.Equal(40, parts.Count);
    }

    [Fact]
    public void ThePreviewOfASingleMessageIsExactlyThePayload()
    {
        var parts = DiagnoseMessageBuilder.BuildParts(Build, Lines(3));
        Assert.Equal(parts[0], DiagnoseMessageBuilder.PreviewText(parts));
    }

    [Fact]
    public void ThePreviewOfPartsShowsEveryMessageExactlyWithOnlyDividersAdded()
    {
        var parts = DiagnoseMessageBuilder.BuildParts(Build, Lines(300));
        var preview = DiagnoseMessageBuilder.PreviewText(parts);

        foreach (var p in parts) Assert.Contains(p, preview);
        var nonDivider = preview.Split('\n').Where(l => !l.StartsWith("========", StringComparison.Ordinal)).ToList();
        var expected = parts.SelectMany(p => p.Split('\n')).Where(l => l.Length > 0 || true).ToList();
        Assert.Equal(parts.Count, preview.Split('\n').Count(l => l.StartsWith("========", StringComparison.Ordinal)));
        Assert.Equal(expected.Where(l => l.Length > 0), nonDivider.Where(l => l.Length > 0));
    }

    [Fact]
    public void BodyLinesStartWithWhenAndHowThenTheLegendThenTheCapture()
    {
        var result = new DiagnoseCaptureResult(new List<string> { "WINDOWS: 1", "W 0x1" }, 1, 0, 0, false);
        var body = DiagnoseMessageBuilder.BodyLines(new DateTime(2026, 12, 2, 10, 15, 30, DateTimeKind.Utc), "hotkey", result);

        Assert.Equal("Captured 2026-12-02 10:15:30 UTC via hotkey", body[0]);
        Assert.StartsWith("Structure only:", body[1]);
        Assert.Equal("WINDOWS: 1", body[2]);
        Assert.Equal("W 0x1", body[3]);
    }

    [Fact]
    public void ARealCaptureOfTheFakeDesktopLeaksNothingInPartsOrPreview()
    {
        var capture = new DiagnoseCapture(FakeSource.Build(), FakeSource.PioneerNames).Run(default);
        var body = DiagnoseMessageBuilder.BodyLines(new DateTime(2026, 12, 2, 10, 15, 30, DateTimeKind.Utc), "button", capture);
        var parts = DiagnoseMessageBuilder.BuildParts(Build, body);

        foreach (var p in parts) Fakes.AssertNoLeak(p, "payload part");
        Fakes.AssertNoLeak(DiagnoseMessageBuilder.PreviewText(parts), "preview");
    }
}
