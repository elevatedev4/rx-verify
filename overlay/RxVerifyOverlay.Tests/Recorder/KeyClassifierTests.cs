using System.Linq;
using RxVerifyOverlay.Recorder;
using Xunit;

namespace RxVerifyOverlay.Tests.Recorder;

/// <summary>Which key presses may become a named step, which are only counted, which are dropped.</summary>
public class KeyClassifierTests
{
    private static KeyClass C(int vk, bool ctrl = false, bool alt = false, bool shift = false, bool win = false) =>
        KeyClassifier.Classify(vk, ctrl, alt, shift, win);

    [Theory]
    [InlineData(0x0D, false, false, false, "Enter")]
    [InlineData(0x1B, false, false, false, "Esc")]
    [InlineData(0x09, false, false, false, "Tab")]
    [InlineData(0x09, false, false, true, "Shift+Tab")]
    [InlineData(0x70, false, false, false, "F1")]
    [InlineData(0x7B, false, false, false, "F12")]
    [InlineData(0x25, false, false, false, "Left")]
    [InlineData(0x26, false, false, false, "Up")]
    [InlineData(0x27, false, false, false, "Right")]
    [InlineData(0x28, false, false, false, "Down")]
    [InlineData(0x21, false, false, false, "PageUp")]
    [InlineData(0x22, false, false, false, "PageDown")]
    [InlineData(0x24, false, false, false, "Home")]
    [InlineData(0x23, false, false, false, "End")]
    [InlineData(0x2E, false, false, false, "Delete")]
    [InlineData(0x4F, false, true, false, "Alt+O")]
    [InlineData(0x50, true, false, false, "Ctrl+P")]
    [InlineData(0x50, true, false, true, "Ctrl+Shift+P")]
    [InlineData(0x0D, true, false, false, "Ctrl+Enter")]
    public void NavigationAndShortcutKeysAreNamed(int vk, bool ctrl, bool alt, bool shift, string expected)
    {
        var result = C(vk, ctrl, alt, shift);
        Assert.Equal(KeyClassKind.Named, result.Kind);
        Assert.Equal(expected, result.Name);
    }

    [Fact]
    public void OrdinaryTypedCharactersNeverCarryTheKey()
    {
        // Letters, digits, space, punctuation, numpad, with or without Shift.
        var typed = Enumerable.Range(0x41, 26).Concat(Enumerable.Range(0x30, 10)).Concat(new[] { 0x20, 0xBA, 0xBC, 0xBE, 0xBF, 0x60, 0x6B, 0xE7 });
        foreach (var vk in typed)
        {
            foreach (var shift in new[] { false, true })
            {
                var result = C(vk, shift: shift);
                Assert.Equal(KeyClassKind.Typed, result.Kind);
                Assert.Null(result.Name);
            }
        }
    }

    [Fact]
    public void CtrlAltLettersAreAltGrTypingNotAShortcut()
    {
        var result = C(0x45, ctrl: true, alt: true); // AltGr+E types a character on some layouts
        Assert.Equal(KeyClassKind.Typed, result.Kind);
        Assert.Null(result.Name);
    }

    [Fact]
    public void ModifiersBackspaceWindowsKeyAndOtherCombosAreDropped()
    {
        Assert.Equal(KeyClassKind.Ignore, C(0x10).Kind); // Shift alone
        Assert.Equal(KeyClassKind.Ignore, C(0xA2, ctrl: true).Kind); // Left Ctrl
        Assert.Equal(KeyClassKind.Ignore, C(0x12, alt: true).Kind); // Alt
        Assert.Equal(KeyClassKind.Ignore, C(0x08).Kind); // Backspace
        Assert.Equal(KeyClassKind.Ignore, C(0x2D).Kind); // Insert
        Assert.Equal(KeyClassKind.Ignore, C(0x14).Kind); // Caps Lock
        Assert.Equal(KeyClassKind.Ignore, C(0x44, win: true).Kind); // Win+D
        Assert.Equal(KeyClassKind.Ignore, C(0x31, ctrl: true).Kind); // Ctrl+1
        Assert.Equal(KeyClassKind.Ignore, C(0x61, alt: true).Kind); // Alt+numpad digit (types by code)
    }
}
