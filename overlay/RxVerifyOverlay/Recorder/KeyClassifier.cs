using System;

namespace RxVerifyOverlay.Recorder;

public enum KeyClassKind
{
    /// <summary>Not recorded and not counted (modifier on its own, Backspace, Insert, lock keys, Ctrl+digit...).</summary>
    Ignore,

    /// <summary>An ordinary typed character. Only "one character was typed" survives; WHICH character is never kept.</summary>
    Typed,

    /// <summary>A shortcut or navigation key, recorded by name.</summary>
    Named
}

public readonly record struct KeyClass(KeyClassKind Kind, string? Name);

/// <summary>
/// Decides, inside the keyboard hook callback, what a key press is allowed to become.
/// Pure (virtual-key codes in, a verdict out). Ordinary typed characters are NEVER named:
/// the verdict for them carries no key identity at all, so patient text typed into Pioneer
/// cannot reach the recording even by accident.
///
/// Named: Enter, Esc, Tab, F1-F12, arrows, PageUp/PageDown, Home/End, Delete, and a letter A-Z
/// with Ctrl or Alt (Alt+O, Ctrl+P), each with its Ctrl/Alt/Shift prefix. Ctrl+Alt together is
/// AltGr on many keyboards, which types characters, so a Ctrl+Alt letter counts as typing.
/// </summary>
public static class KeyClassifier
{
    public const int VkBack = 0x08, VkTab = 0x09, VkReturn = 0x0D, VkEscape = 0x1B, VkSpace = 0x20;
    public const int VkPrior = 0x21, VkNext = 0x22, VkEnd = 0x23, VkHome = 0x24;
    public const int VkLeft = 0x25, VkUp = 0x26, VkRight = 0x27, VkDown = 0x28;
    public const int VkDelete = 0x2E;
    public const int VkF1 = 0x70, VkF12 = 0x7B;
    public const int VkProcessKey = 0xE5, VkPacket = 0xE7;

    public static KeyClass Classify(int vk, bool ctrl, bool alt, bool shift, bool win)
    {
        if (win) return new KeyClass(KeyClassKind.Ignore, null);
        if (IsModifierKey(vk) || vk == VkBack) return new KeyClass(KeyClassKind.Ignore, null);

        var key = NavigationKeyName(vk);
        if (key is not null) return new KeyClass(KeyClassKind.Named, Prefix(ctrl, alt, shift) + key);

        var isLetter = vk >= 0x41 && vk <= 0x5A;
        if (isLetter && (ctrl ^ alt))
            return new KeyClass(KeyClassKind.Named, Prefix(ctrl, alt, shift) + (char)vk);

        if (ctrl && alt) return IsPrintable(vk) ? new KeyClass(KeyClassKind.Typed, null) : new KeyClass(KeyClassKind.Ignore, null);

        // Ctrl or Alt held with anything else (Ctrl+1, Alt+numpad digits): not a typed character, not a named shortcut.
        if (ctrl || alt) return new KeyClass(KeyClassKind.Ignore, null);

        return IsPrintable(vk) ? new KeyClass(KeyClassKind.Typed, null) : new KeyClass(KeyClassKind.Ignore, null);
    }

    private static string? NavigationKeyName(int vk)
    {
        if (vk >= VkF1 && vk <= VkF12) return "F" + (vk - VkF1 + 1);
        return vk switch
        {
            VkReturn => "Enter",
            VkEscape => "Esc",
            VkTab => "Tab",
            VkLeft => "Left",
            VkUp => "Up",
            VkRight => "Right",
            VkDown => "Down",
            VkPrior => "PageUp",
            VkNext => "PageDown",
            VkHome => "Home",
            VkEnd => "End",
            VkDelete => "Delete",
            _ => null
        };
    }

    private static string Prefix(bool ctrl, bool alt, bool shift) =>
        (ctrl ? "Ctrl+" : "") + (alt ? "Alt+" : "") + (shift ? "Shift+" : "");

    private static bool IsModifierKey(int vk) =>
        vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C or 0x14 or 0x90 or 0x91;

    /// <summary>A key that produces a character: letters, digit row, numpad digits and operators, Space, punctuation, IME/Unicode packets.</summary>
    private static bool IsPrintable(int vk) =>
        (vk >= 0x30 && vk <= 0x39) ||
        (vk >= 0x41 && vk <= 0x5A) ||
        (vk >= 0x60 && vk <= 0x6F) ||
        vk == VkSpace ||
        (vk >= 0xBA && vk <= 0xC0) ||
        (vk >= 0xDB && vk <= 0xDF) ||
        vk == 0xE2 || vk == VkProcessKey || vk == VkPacket;
}
