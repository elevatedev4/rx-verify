using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RxVerifyOverlay.Recorder;

/// <summary>
/// The ONE place the recorder decides whether a control's visible name may be written down.
/// It is applied at capture time, on the raw name, in the same expression that reads it: a
/// name that fails the rule is never stored anywhere (only its length is), so a recording
/// cannot reveal it later.
///
/// A name is kept ONLY when ALL of these hold:
///   1. "Include menu and button names" is on;
///   2. the element is a MenuItem, Button, SplitButton, TabItem, CheckBox, RadioButton or Hyperlink;
///   3. no ancestor is a DataGrid, Table, List, Tree, Edit or Document, or a Custom control that
///      looks like a grid (its class name or id contains "grid") - grid cells and list rows are where
///      patient names and Rx numbers live;
///   4. the name is 1 to 40 characters, with no control characters, quotes, backslashes (file paths) or "@" (e-mail addresses);
///   5. it has no run of 3 or more digits, no comma, and no date-like pattern (digits around a
///      "/" - also "-" and "." to be on the safe side).
/// Pure (unit tested).
/// </summary>
public static class RecorderLabelRule
{
    public const int MaxLabelChars = 40;

    private static readonly HashSet<string> AllowedControlTypes = new(StringComparer.Ordinal)
    {
        "MenuItem", "Button", "SplitButton", "TabItem", "CheckBox", "RadioButton", "Hyperlink"
    };

    private static readonly HashSet<string> GridAncestorTypes = new(StringComparer.Ordinal)
    {
        "DataGrid", "Table", "List", "Tree", "Edit", "Document"
    };

    private static readonly Regex DigitRun = new(@"[0-9]{3,}", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex DateLike = new(@"[0-9]\s*[/\-.]\s*[0-9]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The name to keep, or null when it must stay hidden (the caller then records only its length).</summary>
    public static string? Keep(bool includeNames, string? controlType, IReadOnlyList<RecAncestor> ancestors, string? name)
    {
        if (!includeNames) return null;
        if (controlType is null || !AllowedControlTypes.Contains(controlType)) return null;
        if (HasGridAncestor(ancestors)) return null;
        if (string.IsNullOrEmpty(name) || name.Length > MaxLabelChars) return null;
        foreach (var c in name)
        {
            if (char.IsControl(c) || c == '"' || c == '\\' || c == '@') return null;
        }
        if (name.Contains(',')) return null;
        if (DigitRun.IsMatch(name)) return null;
        if (DateLike.IsMatch(name)) return null;
        return name;
    }

    public static bool HasGridAncestor(IReadOnlyList<RecAncestor> ancestors)
    {
        foreach (var a in ancestors)
        {
            if (a.ControlType is null) continue;
            if (GridAncestorTypes.Contains(a.ControlType)) return true;
            if (a.ControlType == "Custom" && LooksLikeGrid(a)) return true;
        }
        return false;
    }

    private static bool LooksLikeGrid(RecAncestor a) =>
        (a.ClassName?.Contains("grid", StringComparison.OrdinalIgnoreCase) ?? false) ||
        (a.AutomationId?.Contains("grid", StringComparison.OrdinalIgnoreCase) ?? false);
}
