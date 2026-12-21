namespace RxVerifyOverlay.Uia;

/// <summary>
/// Maps one read of an entered-side control to what the engine is sent, keeping three
/// states apart (a plain string? read collapses them all into null):
///   null  = NOT READ: the control was not found, or reading it failed. The engine makes no
///           comparison from it (no C2 calculation, no Available row).
///   ""    = FOUND AND EMPTY: the control is on screen and holds nothing.
///   other = the value.
/// Used for the date controls whose AutomationIds drive the C2 written-from-Expire
/// calculation and the Available-for-fill comparison. Pure, so it is unit tested directly.
/// </summary>
public static class EnteredFieldPresence
{
    public static string? Classify(bool found, bool readFailed, string? value)
    {
        if (!found || readFailed) return null;
        return string.IsNullOrWhiteSpace(value) ? string.Empty : value;
    }
}
