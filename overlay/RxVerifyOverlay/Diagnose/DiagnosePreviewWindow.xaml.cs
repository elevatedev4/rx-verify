using System;
using System.ComponentModel;
using System.Threading;
using System.Windows;

namespace RxVerifyOverlay.Diagnose;

/// <summary>
/// Preview of one Diagnose capture. All the decisions (what the text is, what is sent,
/// that Cancel sends nothing) live in <see cref="DiagnoseSession"/> (unit tested); this
/// window only shows the session and forwards the two buttons.
/// </summary>
public partial class DiagnosePreviewWindow : Window
{
    private readonly DiagnoseSession _session;
    private readonly IDiagnosePartSender _sender;
    private CancellationTokenSource? _sendCts;
    private bool _sending;

    public DiagnosePreviewWindow(DiagnoseSession session, IDiagnosePartSender sender)
    {
        InitializeComponent();
        _session = session;
        _sender = sender;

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
