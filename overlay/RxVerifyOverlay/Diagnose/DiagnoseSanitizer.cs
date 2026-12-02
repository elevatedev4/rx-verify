using System;
using System.Text.RegularExpressions;

namespace RxVerifyOverlay.Diagnose;

/// <summary>
/// The ONE place the Diagnose capture decides what may be written about a piece of
/// Pioneer's screen. Pharmacy privacy rule (Will: "I don't want you to be sending
/// patient info anywhere"): the capture is STRUCTURE ONLY. Every text a window or
/// control exposes (title, UIA Name, Value, HelpText, ItemStatus, grid cells, edit
/// contents, file paths) is replaced by its LENGTH — "&lt;hidden, N chars&gt;" — and
/// nothing else about it survives. The capture code calls these functions on the raw
/// string in the same expression that reads it, so a raw string is only ever a
/// transient return value: it is never assigned to a field, stored in a model, logged,
/// written to a file or shown in the preview.
///
/// AutomationId and class name are developer-chosen identifiers, not screen text, so
/// they are useful for finding controls, but a few UI toolkits bind a row's text into
/// the id. So an AutomationId is kept ONLY when it looks like a code identifier
/// (<see cref="AutomationIdPattern"/>) and holds no run of 3+ digits (a Rx number, a
/// date or a phone number); anything else becomes "&lt;hidden id, N chars&gt;".
///
/// Pure (no Windows dependency) so the unit tests exercise it directly.
/// </summary>
public static class DiagnoseSanitizer
{
    /// <summary>A code-style identifier: starts with a letter or underscore, then letters, digits, underscore or dot, 40 chars max. \z (not $) so a trailing newline cannot slip through.</summary>
    private static readonly Regex AutomationIdPattern = new(@"^[A-Za-z_][A-Za-z0-9_.]{0,39}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DigitRun = new(@"[0-9]{3,}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A window class name: toolkit class names are made of letters, digits and . _ : - + $ # only. Digits are allowed (WinForms class names carry hash suffixes).</summary>
    private static readonly Regex ClassNamePattern = new(@"^[A-Za-z_#][A-Za-z0-9_.:+\-$#]{0,127}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The ONLY form screen text takes in the capture: its length.</summary>
    public static string Hidden(string? text) => HiddenLength(text?.Length ?? 0);

    /// <summary>The same form from a length alone (window captions: only WM_GETTEXTLENGTH is asked, the text itself is never read).</summary>
    public static string HiddenLength(int length) => $"<hidden, {Math.Max(0, length)} chars>";

    /// <summary>Empty/missing id prints as "-" (nothing to hide); a code-style id without a 3+ digit run is kept; anything else is replaced by its length.</summary>
    public static string AutomationId(string? id)
    {
        if (string.IsNullOrEmpty(id)) return "-";
        if (AutomationIdPattern.IsMatch(id) && !DigitRun.IsMatch(id)) return id;
        return $"<hidden id, {id.Length} chars>";
    }

    /// <summary>Same idea for a class name: kept only when it is made of toolkit-identifier characters, otherwise replaced by its length.</summary>
    public static string ClassName(string? className)
    {
        if (string.IsNullOrEmpty(className)) return "-";
        if (ClassNamePattern.IsMatch(className)) return className;
        return $"<hidden class, {className.Length} chars>";
    }

    /// <summary>A text property (Name, Value, HelpText, ItemStatus): omitted when empty, else "key=&lt;hidden, N chars&gt;".</summary>
    public static string HiddenProperty(string key, string? text) =>
        string.IsNullOrEmpty(text) ? "" : $" {key}={Hidden(text)}";

    /// <summary>Process names are file names of executables (no path, no user text); still bounded to identifier-ish characters.</summary>
    public static string ProcessName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "-";
        return ClassNamePattern.IsMatch(name) ? name : $"<hidden process, {name.Length} chars>";
    }

    /// <summary>A UIA ControlType / pattern name, which comes from a fixed enum; anything not identifier-shaped is dropped to "?".</summary>
    public static string EnumName(string? name) =>
        !string.IsNullOrEmpty(name) && ClassNamePattern.IsMatch(name) ? name : "?";
}
