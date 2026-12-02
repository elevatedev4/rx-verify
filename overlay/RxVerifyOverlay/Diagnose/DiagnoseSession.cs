using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RxVerifyOverlay.Reporting;

namespace RxVerifyOverlay.Diagnose;

/// <summary>Posts one message to HQ. The real one wraps FeedbackSubmitter; tests use a fake.</summary>
public interface IDiagnosePartSender
{
    /// <summary>False when HQ reporting is not set up on this PC (no report key): nothing can be sent.</summary>
    bool IsConfigured { get; }

    Task<bool> SendAsync(string message, CancellationToken ct);
}

/// <summary>Same HQ path the Reports log uses: FeedbackSubmitter -> /api/rxverify-feedback with the dedicated report key (app rx-verify).</summary>
public sealed class FeedbackPartSender : IDiagnosePartSender
{
    private readonly FeedbackSubmitter _submitter;
    private readonly bool _hasReportKey;
    private readonly string? _commit;

    public FeedbackPartSender(FeedbackSubmitter submitter, bool hasReportKey, string? commit)
    {
        _submitter = submitter;
        _hasReportKey = hasReportKey;
        _commit = commit;
    }

    public bool IsConfigured => _hasReportKey;

    public async Task<bool> SendAsync(string message, CancellationToken ct)
    {
        try
        {
            var payload = FeedbackBuilder.Build(message, null, _commit, DateTime.UtcNow);
            var ok = await _submitter.SubmitAsync(payload, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested(); // Cancel aborted the in-flight request: stop, do not report a retryable failure
            return ok;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }
}

public enum DiagnoseSessionState { Previewing, Sending, Sent, Cancelled }

/// <summary>
/// One Diagnose capture waiting for Will's decision. Holds ONLY the already-sanitized text
/// (the capture never exposes anything else). Nothing is sent or saved unless
/// <see cref="SendAsync"/> is called; <see cref="Cancel"/> discards the text and from then
/// on <see cref="SendAsync"/> does nothing. Pure apart from the injected sender (unit tested).
/// </summary>
public sealed class DiagnoseSession
{
    /// <summary>HQ allows 20 posts a minute per key, so parts are spaced out (3.2 s -> under 19 a minute).</summary>
    public static readonly TimeSpan PartSpacing = TimeSpan.FromMilliseconds(3200);

    /// <summary>A part that fails is retried once after this wait (covers HQ's rate-limit window), then sending stops so Will can press Send again.</summary>
    public static readonly TimeSpan RetryWait = TimeSpan.FromSeconds(10);

    private IReadOnlyList<string> _parts;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private int _sentCount;

    public DiagnoseSession(IReadOnlyList<string> parts, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _parts = parts;
        _delay = delay ?? Task.Delay;
        PreviewText = DiagnoseMessageBuilder.PreviewText(parts);
        LineCount = CountLines(PreviewText);
        CharCount = PreviewText.Length;
        PartCount = parts.Count;
    }

    public DiagnoseSessionState State { get; private set; } = DiagnoseSessionState.Previewing;

    /// <summary>The exact text the preview window shows.</summary>
    public string PreviewText { get; private set; }

    public int LineCount { get; }
    public int CharCount { get; }
    public int PartCount { get; }

    /// <summary>The messages that will be posted (empty after Cancel).</summary>
    public IReadOnlyList<string> Parts => _parts;

    /// <summary>"N lines, N characters, sent as N message(s)" - for the preview window.</summary>
    public string SizeSummary => PartCount == 1
        ? $"{LineCount} lines, {CharCount} characters, 1 message"
        : $"{LineCount} lines, {CharCount} characters, sent as {PartCount} messages";

    /// <summary>Discard the capture. Nothing was sent; nothing is kept.</summary>
    public void Cancel()
    {
        if (State == DiagnoseSessionState.Sending) return; // a send in progress finishes or fails on its own
        _parts = Array.Empty<string>();
        PreviewText = "";
        if (State != DiagnoseSessionState.Sent) State = DiagnoseSessionState.Cancelled;
    }

    /// <summary>
    /// Posts the parts in order, spaced out for HQ's rate limit; progress lines go to
    /// <paramref name="progress"/>. Returns the final line for the window. A failed send
    /// leaves the state at Previewing with <see cref="SentCount"/> parts delivered, and
    /// calling this again resumes with the first unsent part (never re-sends a delivered one).
    /// </summary>
    public async Task<string> SendAsync(IDiagnosePartSender sender, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (State == DiagnoseSessionState.Cancelled || _parts.Count == 0) return "Cancelled - nothing was sent.";
        if (State == DiagnoseSessionState.Sending) return "Already sending.";
        if (State == DiagnoseSessionState.Sent) return "Already sent.";
        if (!sender.IsConfigured) return "Not sent - no report key is set on this PC (re-run the setup line from HQ).";

        State = DiagnoseSessionState.Sending;
        try
        {
            while (_sentCount < _parts.Count)
            {
                if (_sentCount > 0) await _delay(PartSpacing, ct).ConfigureAwait(false);
                progress?.Report($"Sending {_sentCount + 1} of {_parts.Count}...");

                var ok = await sender.SendAsync(_parts[_sentCount], ct).ConfigureAwait(false);
                if (!ok)
                {
                    progress?.Report($"Message {_sentCount + 1} of {_parts.Count} did not go through; retrying once...");
                    await _delay(RetryWait, ct).ConfigureAwait(false);
                    ok = await sender.SendAsync(_parts[_sentCount], ct).ConfigureAwait(false);
                }
                if (!ok)
                {
                    State = DiagnoseSessionState.Previewing;
                    return $"Not all sent: {_sentCount} of {_parts.Count} message(s) delivered; HQ could not be reached or is busy. Click Send to retry the rest.";
                }
                _sentCount++;
            }

            State = DiagnoseSessionState.Sent;
            return _parts.Count == 1 ? "Sent." : $"Sent ({_parts.Count} messages).";
        }
        catch (OperationCanceledException)
        {
            State = DiagnoseSessionState.Previewing;
            return $"Send stopped: {_sentCount} of {_parts.Count} message(s) delivered.";
        }
        catch
        {
            State = DiagnoseSessionState.Previewing;
            return $"Not all sent: {_sentCount} of {_parts.Count} message(s) delivered; HQ could not be reached. Click Send to retry the rest.";
        }
    }

    /// <summary>How many parts HQ has accepted so far.</summary>
    public int SentCount => _sentCount;

    private static int CountLines(string text)
    {
        if (text.Length == 0) return 0;
        var n = 1;
        foreach (var c in text) if (c == '\n') n++;
        return n;
    }
}
