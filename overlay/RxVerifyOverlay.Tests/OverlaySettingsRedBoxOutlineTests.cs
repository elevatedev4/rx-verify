using System.Text.Json;
using RxVerifyOverlay.Models;
using Xunit;

namespace RxVerifyOverlay.Tests;

/// <summary>Unit tests for OverlaySettings.RedBoxOutline — pure in-memory JSON, same pattern as OverlaySettingsDisplayModeTests.</summary>
public class OverlaySettingsRedBoxOutlineTests
{
    [Fact]
    public void DefaultsToFalse()
    {
        Assert.False(new OverlaySettings().RedBoxOutline);
    }

    [Fact]
    public void OldSettingsFileWithoutTheKeyLoadsAsFalse()
    {
        const string json = "{\"DisplayMode\":\"Integrated\",\"Method\":\"Ocr\"}";

        var restored = JsonSerializer.Deserialize<OverlaySettings>(json);

        Assert.NotNull(restored);
        Assert.False(restored!.RedBoxOutline);
    }

    [Fact]
    public void TrueRoundTripsThroughSaveJson()
    {
        var original = new OverlaySettings { RedBoxOutline = true };

        var restored = JsonSerializer.Deserialize<OverlaySettings>(original.ToJsonForSave());

        Assert.NotNull(restored);
        Assert.True(restored!.RedBoxOutline);
    }

    [Fact]
    public void FalseRoundTripsThroughSaveJson()
    {
        var restored = JsonSerializer.Deserialize<OverlaySettings>(new OverlaySettings().ToJsonForSave());

        Assert.NotNull(restored);
        Assert.False(restored!.RedBoxOutline);
    }
}
