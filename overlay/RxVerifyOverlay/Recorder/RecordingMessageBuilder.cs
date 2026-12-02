using System;
using System.Collections.Generic;
using System.Linq;
using RxVerifyOverlay.Diagnose;

namespace RxVerifyOverlay.Recorder;

/// <summary>
/// Turns a finished recording into the exact HQ message(s) the preview shows and Send posts.
/// Reuses the Diagnose splitter (numbered parts, trimmed with an explicit marker, never cut
/// silently); only the first line differs:
/// "Recorded steps — Rx Verify build &lt;sha&gt; &lt;UTC&gt; — &lt;N&gt; steps".
/// Pure (unit tested).
/// </summary>
public static class RecordingMessageBuilder
{
    public static string FirstLine(string buildSummary, int stepCount) =>
        $"Recorded steps — {buildSummary} — {stepCount} steps";

    /// <summary>The body: when/how long, a one-line legend, then one line per step.</summary>
    public static List<string> BodyLines(RecordingResult result, bool includeNames)
    {
        var shownNames = includeNames && result.LabelsRecorded;
        var how = result.Reason == RecorderStopReason.AutoStop
            ? $"stopped by the {(int)RecordingRunner.MaxDuration.TotalMinutes} minute limit"
            : "stopped by hand";
        var lines = new List<string>
        {
            $"Recorded {result.StartedUtc:yyyy-MM-dd HH:mm:ss} UTC, {DurationText(result.Duration)} long, {how}",
            "Structure only: typed text is never recorded, only how many chars went into which control; " +
            "titles and names are swapped for their length" +
            (shownNames ? ", except menu, button and tab names that passed the safety rule (names: on)." : " (names: off).")
        };
        lines.AddRange(result.Steps.Select(s => s.Render(shownNames)));
        if (result.CappedAtMaxSteps) lines.Add($"(recording stopped keeping steps at {StepRecorder.MaxSteps}; later steps are not listed)");
        if (result.IncompleteDrain)
        {
            // The steps above are kept; only the events the stop could not wait for are missing.
            lines.Add(result.UnprocessedEvents > 0
                ? $"({result.UnprocessedEvents} later events not processed)"
                : "(the recording ended before every event was processed)");
        }
        if (result.DroppedEvents > 0) lines.Add($"({result.DroppedEvents} events dropped)");
        return lines;
    }

    /// <summary>The message(s) to send, split like a Diagnose capture when long.</summary>
    public static IReadOnlyList<string> BuildParts(string buildSummary, RecordingResult result, bool includeNames) =>
        DiagnoseMessageBuilder.BuildPartsWithFirstLine(
            FirstLine(buildSummary, result.Steps.Count),
            BodyLines(result, includeNames));

    private static string DurationText(TimeSpan duration) =>
        $"{(int)duration.TotalMinutes}m{duration.Seconds:00}s";
}
