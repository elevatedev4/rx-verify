using System;
using System.Threading.Tasks;

namespace RxVerifyOverlay.Diagnose;

/// <summary>Fixed wording for the Diagnose UI. Pure (unit tested).</summary>
public static class DiagnoseText
{
    public const string HotkeyUnavailable = "Ctrl+Alt+D unavailable (another app uses it) — use the Diagnose button";

    /// <summary>Tooltip for the Diagnose buttons: mentions the hotkey only if it is really registered.</summary>
    public static string ButtonTooltip(bool hotkeyRegistered) =>
        hotkeyRegistered
            ? "Capture Pioneer's window structure (no text) after a 5 second countdown; Ctrl+Alt+D captures immediately. Nothing is sent until you click Send."
            : "Capture Pioneer's window structure (no text) after a 5 second countdown. " + HotkeyUnavailable + ". Nothing is sent until you click Send.";

    /// <summary>The ONLY description of an exception that Diagnose ever shows: its type name. The message can carry window text, so it is never used.</summary>
    public static string FailureName(Exception ex) => ex.GetType().Name;
}

/// <summary>
/// Runs an async Diagnose step so that nothing escapes (the entry points are async void /
/// fire-and-forget, where an escaped exception would crash the app). A failure is reported
/// as its type name only.
/// </summary>
public static class DiagnoseSafe
{
    public static async Task RunAsync(Func<Task> body, Action<string> onFailure)
    {
        try
        {
            await body().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            string name;
            try { name = DiagnoseText.FailureName(ex); }
            catch { name = "Exception"; }
            try { onFailure(name); }
            catch { /* reporting a failure must never throw */ }
        }
    }
}
