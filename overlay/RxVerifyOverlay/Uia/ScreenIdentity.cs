using System;

namespace RxVerifyOverlay.Uia;

/// <summary>
/// The "which PioneerRx screen is this" half of a window's identity
/// (Will, MSG#1850: boxes must clear when the screen changes even if the
/// Rx number is the same, e.g. "Pre-Check Rx - 123 - ..." becoming
/// "Edit Rx - 123 - ..."). PioneerRxWindow.ExtractRxNumber keeps only the
/// number, so a same-Rx screen change used to be invisible to
/// OverlayViewModel.WatchAsync and to RxIdentityGate. Pure/static, no
/// UIA — unit-tested in ScreenIdentityTests.
/// </summary>
public static class ScreenIdentity
{
    private const string Separator = " - ";

    /// <summary>
    /// The screen name: the title text before the first " - "
    /// ("Pre-Check Rx"), trimmed. A title with no separator is returned
    /// whole (trimmed); blank/null titles give null.
    /// </summary>
    public static string? ExtractScreenName(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;

        var index = title.IndexOf(Separator, StringComparison.Ordinal);
        var name = (index >= 0 ? title[..index] : title).Trim();
        return name.Length == 0 ? null : name;
    }

    /// <summary>Case-insensitive equality of two screen names; both null is "same".</summary>
    public static bool SameScreen(string? a, string? b) =>
        string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Same shape as RxIdentityGate.IsStale but for the screen name: true
    /// when PioneerRx is on a different screen than the one the displayed
    /// verdicts were computed on. Both null is not stale (nothing to
    /// compare); a known current screen with no verdict screen is stale.
    /// </summary>
    public static bool IsStale(string? currentScreen, string? verdictsScreen)
    {
        if (currentScreen is null && verdictsScreen is null) return false;
        return !SameScreen(currentScreen, verdictsScreen);
    }

    /// <summary>
    /// WatchAsync's "does this tick warrant a full refresh" rule: the
    /// screen just appeared, OR the Rx number changed, OR (new) the screen
    /// name changed on the same Rx. Disappearance is handled by the caller.
    /// </summary>
    public static bool NeedsRefresh(
        bool previousPresent, string? previousRx, string? previousScreen,
        string? currentRx, string? currentScreen) =>
        !previousPresent
        || previousRx != currentRx
        || !SameScreen(previousScreen, currentScreen);
}
