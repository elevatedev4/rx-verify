using System;
using System.ComponentModel;
using System.Threading;
using System.Windows;

namespace RxVerifyOverlay.Diagnose;

/// <summary>
/// Optional extras for the preview window (used by "Record steps"; Diagnose passes none): its own
/// title and intro, and one checkbox whose change rebuilds the session (the new session replaces
/// the old one, which is cancelled; nothing is sent by a rebuild).
/// </summary>
public sealed record DiagnosePreviewOptions(
    string Title,
    string Intro,
    string CheckBoxText,
    bool CheckBoxChecked,
    bool CheckBoxEnabled,
    Func<bool, DiagnoseSession>? OnCheckBoxChanged);

/// <summary>
/// Preview of one Diagnose capture. All the decisions (what the text is, what is sent,
/// that Cancel sends nothing) live in <see cref="DiagnoseSession"/> (unit tested); this
/// window only shows the session and forwards the two buttons.
/// </summary>
public partial class DiagnosePreviewWindow : Window
{
    private DiagnoseSession _session;
    private readonly IDiagnosePartSender _sender;
    private readonly DiagnosePreviewOptions? _options;
    private CancellationTokenSource? _sendCts;
    private bool _sending;
    private bool _settingOption;

    public DiagnosePreviewWindow(DiagnoseSession session, IDiagnosePartSender sender, DiagnosePreviewOptions? options = null)
    {
        InitializeComponent();
        _session = session;
        _sender = sender;
        _options = options;

        if (options is not null)
        {
            // "Record steps" reuses this window: its own title and intro, plus one checkbox that rebuilds the text.
            Title = options.Title;
            IntroText.Text = options.Intro;
            _settingOption = true;
            OptionCheckBox.Content = options.CheckBoxText;
            OptionCheckBox.IsChecked = options.CheckBoxChecked;
            OptionCheckBox.IsEnabled = options.CheckBoxEnabled;
            OptionCheckBox.Visibility = Visibility.Visible;
            _settingOption = false;
        }

        PreviewTextBox.Text = session.PreviewText;
        SizeText.Text = session.SizeSummary;
        if (!sender.IsConfigured)
        {
            NotSetUpNoteText.Visibility = Visibility.Visible;
            SendButton.IsEnabled = false;
        }

        // Closing the window by any route other than a finished send is a Cancel: the capture is discarded.
        Closing += OnClosing;
    }

    private async void OnSendClick(object sender, RoutedEventArgs e)
    {
        if (_sending) return;
        _sending = true;
        OptionCheckBox.IsEnabled = false; // the text is now what is being sent: no more rebuilding
        SendButton.IsEnabled = false;
        _sendCts = new CancellationTokenSource();
        var progress = new Progress<string>(line => StatusText.Text = line);

        string result;
        try
        {
            result = await _session.SendAsync(_sender, progress, _sendCts.Token);
        }
        catch (Exception ex)
        {
            result = $"Not sent: {ex.GetType().Name}";
        }

        _sending = false;
        StatusText.Text = result;
        CancelButton.Content = _session.State == DiagnoseSessionState.Sent ? "Close" : "Cancel";
        // After a partial failure Send resumes with the first unsent message.
        SendButton.IsEnabled = _session.State == DiagnoseSessionState.Previewing && _sender.IsConfigured;
    }

    /// <summary>The checkbox ("Include menu and button names"): the text is rebuilt and shown again. Nothing has been sent at this point, and a send in progress locks it.</summary>
    private void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_settingOption || _options?.OnCheckBoxChanged is null || _sending) return;
        if (_session.State != DiagnoseSessionState.Previewing || _session.SentCount > 0) return;

        var rebuilt = _options.OnCheckBoxChanged(OptionCheckBox.IsChecked == true);
        _session.Cancel();
        _session = rebuilt;
        PreviewTextBox.Text = rebuilt.PreviewText;
        SizeText.Text = rebuilt.SizeSummary;
        StatusText.Text = "";
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (_sending)
        {
            _sendCts?.Cancel();
            StatusText.Text = "Stopping...";
        }
        Close();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _sendCts?.Cancel();
        _session.Cancel(); // no-op once sent; otherwise discards the text, nothing is sent
        PreviewTextBox.Clear();
    }
}
