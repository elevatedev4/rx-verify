using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using RxVerifyOverlay.Diagnose;
using RxVerifyOverlay.Diagnostics;
using RxVerifyOverlay.Models;
using RxVerifyOverlay.Reporting;
using RxVerifyOverlay.Uia;
using RxVerifyOverlay.Update;

namespace RxVerifyOverlay.Recorder;

/// <summary>
/// The "Record steps" feature's glue (WPF, Windows only). Button -> a small start window with the
/// "Include menu and button names" checkbox -> hooks on, red "Recording - Stop" pill at the top
/// right -> stop (the pill, the button, or the 15 minute limit) -> the Diagnose preview window
/// with the exact text -> Send to HQ or Cancel. NOTHING is sent from here: only the preview's
/// Send button posts anything, and the recording lives in memory only.
///
/// The hooks are removed on every way out: stop, auto-stop, a failed start, an exception here,
/// app exit (<see cref="Dispose"/>, also from ProcessExit and an unhandled exception).
/// </summary>
public sealed class RecorderController : IDisposable
{
    public const string StartText = "Record steps";
    public const string StopText = "Stop recording";
    public const string Tooltip =
        "Record how you run a report: which window, which control and which keys, with all text hidden. " +
        "You see exactly what would be sent before anything leaves this PC.";
    public const string StopTooltip = "Stop recording and preview what was recorded. Nothing is sent until you click Send.";

    private readonly OverlaySettings _settings;
    private RecordingRunner? _runner;
    private WindowsRecorderSource? _source;
    private WindowsRecorderHooks? _hooks;
    private RecordingPillWindow? _pill;
    private DiagnosePreviewWindow? _preview;
    private bool _busy;
    private bool _disposed;

    public RecorderController(OverlaySettings settings)
    {
        _settings = settings;
        // Belt and braces for "always removed": a crash path or a plain process exit also lets go of the hooks.
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
    }

    public bool IsRecording => _runner?.IsRecording == true;

    public string ButtonText => IsRecording ? StopText : StartText;
    public string ButtonTooltip => IsRecording ? StopTooltip : Tooltip;

    /// <summary>Raised on the UI thread when recording starts or stops; the buttons re-read <see cref="ButtonText"/>.</summary>
    public event EventHandler? RecordingChanged;

    /// <summary>The Record steps / Stop recording button (both places).</summary>
    public async void Toggle() => await DiagnoseSafe.RunAsync(ToggleCoreAsync, ReportFailure);

    private async Task ToggleCoreAsync()
    {
        if (_busy) return;

        // A recording that has stopped (auto-stop at 15 minutes included) but is still being turned into steps,
        // or is waiting to be previewed, still owns the runner: a second Start now would be released by its preview.
        if (_runner is not null && !IsRecording) return;

        if (IsRecording)
        {
            await StopAndPreviewAsync(RecorderStopReason.Manual);
            return;
        }

        if (_preview is not null)
        {
            try { _preview.Activate(); } catch { /* best effort */ }
            return;
        }

        var start = new RecordStartWindow();
        if (start.ShowDialog() != true) return;
        StartRecording(start.IncludeNames);
    }

    private void StartRecording(bool includeNames)
    {
        var source = new WindowsRecorderSource(FieldMap.TargetProcessNames);
        var hooks = new WindowsRecorderHooks();
        var runner = new RecordingRunner(source, hooks, FieldMap.TargetProcessNames, includeNames);
        var pill = new RecordingPillWindow(() => Toggle());
        try
        {
            // The pill is up (and its window known) BEFORE the hooks go in, so its own opening is not recorded.
            pill.Show();
            runner.IgnoreWindow(new WindowInteropHelper(pill).Handle.ToInt64());
            runner.AutoStopped += OnAutoStopped;
            runner.Start();
        }
        catch
        {
            try { runner.Dispose(); } catch { /* best effort */ }
            try { hooks.Uninstall(); } catch { /* best effort */ }
            try { source.Dispose(); } catch { /* best effort */ }
            try { pill.Close(); } catch { /* best effort */ }
            throw;
        }

        _source = source;
        _hooks = hooks;
        _runner = runner;
        _pill = pill;
        RecordingChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnAutoStopped(RecordingResult result)
    {
        // Runs on a thread-pool thread after the runner stopped itself at the 15 minute limit.
        var dispatcher = Application.Current?.Dispatcher;
        dispatcher?.BeginInvoke(new Action(() => _ = DiagnoseSafe.RunAsync(() => FinishAsync(result), ReportFailure)));
    }

    private async Task StopAndPreviewAsync(RecorderStopReason reason)
    {
        var runner = _runner;
        if (runner is null) return;
        _busy = true;
        RecordingResult? result;
        try
        {
            result = await Task.Run(() => runner.Stop(reason));
        }
        finally
        {
            _busy = false;
        }
        if (result is null) return; // the auto-stop got there first and shows the preview itself
        await FinishAsync(result);
    }

    private Task FinishAsync(RecordingResult result)
    {
        ReleaseRecording();
        RecordingChanged?.Invoke(this, EventArgs.Empty);
        ShowPreview(result);
        return Task.CompletedTask;
    }

    /// <summary>Closes the pill and lets go of the runner, hooks and UIA client.</summary>
    private void ReleaseRecording()
    {
        try { _pill?.Close(); } catch { /* best effort */ }
        _pill = null;
        try { _runner?.Dispose(); } catch { /* best effort */ }
        try { _hooks?.Uninstall(); } catch { /* best effort */ }
        try { _source?.Dispose(); } catch { /* best effort */ }
        _runner = null;
        _hooks = null;
        _source = null;
    }

    private void ShowPreview(RecordingResult result)
    {
        var build = BuildInfo.Summary;
        DiagnoseSession Make(bool names) => new(RecordingMessageBuilder.BuildParts(build, result, names));

        var namesRecorded = result.LabelsRecorded;
        var session = Make(namesRecorded);
        var sender = new FeedbackPartSender(new FeedbackSubmitter(_settings), !string.IsNullOrWhiteSpace(_settings.RxVerifyReportKey), AppDiagnostics.GetCommitSha());
        var options = new DiagnosePreviewOptions(
            "Record steps - exactly what will be sent to HQ",
            "This is exactly what will be sent to HQ: the steps you took, by control type and id. Typed text is never recorded, only how many chars went into which control; " +
            "titles and values are replaced by their length. Nothing is sent unless you click Send to HQ; Cancel throws the recording away.",
            namesRecorded ? "Include menu and button names" : "Include menu and button names (names were not recorded)",
            namesRecorded,
            namesRecorded,
            Make);

        var preview = new DiagnosePreviewWindow(session, sender, options);
        _preview = preview;
        preview.Closed += (_, _) => { if (ReferenceEquals(_preview, preview)) _preview = null; };
        preview.ContentRendered += (_, _) =>
        {
            preview.Activate();
            preview.Topmost = false;
            preview.Topmost = true;
        };
        preview.Show();
    }

    /// <summary>Anything that escaped a Record steps step: the exception TYPE only, never its message. Nothing was sent.</summary>
    private void ReportFailure(string exceptionName)
    {
        _busy = false;
        try { ReleaseRecording(); } catch { /* best effort */ }
        try { RecordingChanged?.Invoke(this, EventArgs.Empty); } catch { /* best effort */ }
        MessageBox.Show($"Record steps could not finish ({exceptionName}). Nothing was sent.", "Rx Verify - Record steps",
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OnProcessExit(object? sender, EventArgs e) => SafeDispose();

    private void OnUnhandledException(object? sender, UnhandledExceptionEventArgs e) => SafeDispose();

    private void SafeDispose()
    {
        try { _runner?.Dispose(); } catch { /* exit-time cleanup must never throw */ }
        try { _hooks?.Uninstall(); } catch { /* exit-time cleanup must never throw */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        try { ReleaseRecording(); } catch { /* exit-time cleanup must never throw */ }
    }
}

/// <summary>Small always-on-top red "Recording - Stop" pill at the top right of the screen. Never takes focus; a click anywhere on it stops the recording.</summary>
internal sealed class RecordingPillWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    public RecordingPillWindow(Action onStop)
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        Background = new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28));
        Cursor = Cursors.Hand;
        AutomationProperties.SetAutomationId(this, RecorderIds.Pill);
        Content = new TextBlock
        {
            Text = "● Recording — Stop",
            Foreground = Brushes.White,
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(14, 6, 14, 6)
        };
        WindowStartupLocation = WindowStartupLocation.Manual;
        Top = SystemParameters.WorkArea.Top + 8;
        Left = Math.Max(0, SystemParameters.WorkArea.Right - 220);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        };
        Loaded += (_, _) => Left = Math.Max(0, SystemParameters.WorkArea.Right - ActualWidth - 12);
        MouseLeftButtonUp += (_, _) => onStop();
    }
}

/// <summary>The small window before recording: what it does, and the "Include menu and button names" checkbox (default on).</summary>
internal sealed class RecordStartWindow : Window
{
    private readonly CheckBox _names = new()
    {
        Content = "Include menu and button names",
        IsChecked = true,
        Margin = new Thickness(0, 10, 0, 0),
        ToolTip = "Keeps the name of menus, buttons and tabs (never names inside lists or grids, never anything with numbers, commas or dates). Off: every name is replaced by its length."
    };

    public RecordStartWindow()
    {
        Title = "Rx Verify - Record steps";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ShowInTaskbar = true;

        var info = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 420,
            Text = "Run your report as usual in Pioneer. Rx Verify records which windows open, which controls you click and which shortcut keys you press. " +
                   "Typed text is never recorded, only how many chars went into which control, and all text on screen is hidden. " +
                   "When you stop (click the red pill, or after 15 minutes) you see exactly what would be sent. Nothing is sent until you click Send."
        };
        var start = new Button { Content = "Start recording", Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var cancel = new Button { Content = "Cancel", Padding = new Thickness(14, 4, 14, 4), IsCancel = true };
        start.Click += (_, _) => { IncludeNames = _names.IsChecked == true; DialogResult = true; };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(start);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(info);
        panel.Children.Add(_names);
        panel.Children.Add(buttons);
        Content = panel;
    }

    /// <summary>The checkbox as it was when Start recording was clicked.</summary>
    public bool IncludeNames { get; private set; } = true;
}
