using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RxVerifyOverlay.Diagnose;

/// <summary>
/// Turns a capture into the exact HQ message(s) the preview shows and Send posts.
///
/// HQ rejects a feedback message longer than <see cref="MaxMessageChars"/> and its feedback
/// endpoint takes JSON only (no file attachment), so a capture longer than one message is
/// sent as numbered parts ("part 2 of 5"), split between lines so no line is cut. Every part
/// starts with the same first line, "Diagnose capture - Rx Verify build &lt;sha&gt; &lt;UTC&gt;".
///
/// HQ also allows only 20 posts a minute per key, so a runaway capture is bounded at
/// <see cref="MaxParts"/> messages: the lines that would not fit are dropped from the END
/// (the window list and the foreground window's trees come first) and one explicit line
/// says how many were not listed. Nothing is ever cut silently.
///
/// Pure (unit tested).
/// </summary>
public static class DiagnoseMessageBuilder
{
    /// <summary>HQ rejects a feedback message longer than this (FEEDBACK_MESSAGE_MAX_LENGTH in manager-hq; same as ReportsLogUpload.MaxMessageChars).</summary>
    public const int MaxMessageChars = 4000;

    public const int MaxParts = 40;

    /// <summary>Room reserved in every part for the "part NN of NN" line.</summary>
    private const string PartTagReserve = "part 99 of 99";

    public static string FirstLine(string buildSummary) => $"Diagnose capture — {buildSummary}";

    /// <summary>The report body: when/how it was captured, a one-line legend, then the capture's own lines.</summary>
    public static List<string> BodyLines(DateTime capturedUtc, string trigger, DiagnoseCaptureResult capture)
    {
        var lines = new List<string>
        {
            $"Captured {capturedUtc:yyyy-MM-dd HH:mm:ss} UTC via {trigger}",
            "Structure only: every title, name, value, help and status text is swapped for its length; " +
            "ids are kept only if code-style without long digit runs. Caps: depth=" + DiagnoseCapture.MaxDepth + " nodes=" + DiagnoseCapture.MaxNodes + " per tree."
        };
        lines.AddRange(capture.Lines);
        return lines;
    }

    /// <summary>The message(s) to send. One message when it fits; otherwise numbered parts.</summary>
    public static IReadOnlyList<string> BuildParts(string buildSummary, IReadOnlyList<string> bodyLines, int maxChars = MaxMessageChars, int maxParts = MaxParts) =>
        BuildPartsWithFirstLine(FirstLine(buildSummary), bodyLines, maxChars, maxParts);

    /// <summary>Same splitting with a caller-chosen first line (the "Record steps" feature reuses this; Diagnose's own first line is unchanged).</summary>
    public static IReadOnlyList<string> BuildPartsWithFirstLine(string first, IReadOnlyList<string> bodyLines, int maxChars = MaxMessageChars, int maxParts = MaxParts)
    {

        // One message?
        var single = new StringBuilder(first);
        foreach (var line in bodyLines) single.Append('\n').Append(line);
        if (single.Length <= maxChars) return new[] { single.ToString() };

        // Numbered parts: budget for body lines in each part.
        var budget = maxChars - first.Length - 1 - PartTagReserve.Length - 1;
        if (budget < 100) budget = Math.Max(1, budget);

        var chunks = new List<List<string>> { new() };
        var used = 0;
        foreach (var raw in bodyLines)
        {
            foreach (var line in SplitLongLine(raw, budget))
            {
                var cost = line.Length + 1; // newline before it
                if (used + cost > budget && chunks[^1].Count > 0)
                {
                    chunks.Add(new List<string>());
                    used = 0;
                }
                chunks[^1].Add(line);
                used += cost;
            }
        }

        if (chunks.Count > maxParts)
        {
            var totalLines = chunks.Sum(c => c.Count);
            chunks = chunks.Take(maxParts).ToList();
            var last = chunks[^1];
            var keptLines = chunks.Sum(c => c.Count);

            // Make room in the last part for the one line that says what was dropped.
            string Marker() => $"(capture trimmed: {totalLines - keptLines} line(s) at the end not listed; it would need more than {maxParts} messages)";
            while (last.Count > 1 && last.Sum(l => l.Length + 1) + Marker().Length + 1 > budget)
            {
                last.RemoveAt(last.Count - 1);
                keptLines--;
            }
            last.Add(Marker());
        }

        var parts = new List<string>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            var sb = new StringBuilder(first);
            sb.Append('\n').Append($"part {i + 1} of {chunks.Count}");
            foreach (var line in chunks[i]) sb.Append('\n').Append(line);
            parts.Add(sb.ToString());
        }
        return parts;
    }

    /// <summary>A line longer than a whole part (should not happen: every field is bounded) is split rather than lost.</summary>
    private static IEnumerable<string> SplitLongLine(string line, int budget)
    {
        if (line.Length + 1 <= budget) { yield return line; yield break; }
        var size = Math.Max(1, budget - 1);
        for (var i = 0; i < line.Length; i += size) yield return line.Substring(i, Math.Min(size, line.Length - i));
    }

    /// <summary>
    /// The exact text the preview window shows: the message(s) as they will be sent, with a
    /// divider line between messages (the divider is preview-only; it is not sent).
    /// </summary>
    public static string PreviewText(IReadOnlyList<string> parts)
    {
        if (parts.Count == 1) return parts[0];
        var sb = new StringBuilder();
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append($"======== message {i + 1} of {parts.Count} (preview divider, not sent) ========\n");
            sb.Append(parts[i]);
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }
}
