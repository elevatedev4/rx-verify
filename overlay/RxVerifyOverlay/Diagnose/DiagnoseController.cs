using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using RxVerifyOverlay.Diagnose;
using RxVerifyOverlay.Diagnostics;
using RxVerifyOverlay.Models;
using RxVerifyOverlay.Reporting;
using RxVerifyOverlay.Uia;
using RxVerifyOverlay.Update;

namespace RxVerifyOverlay.Diagnose;

/// <summary>
/// The "Diagnose" feature's glue: the Diagnose button (5-second countdown so Will can bring
/// the problem screen up) and the global Ctrl+Alt+D hotkey (captures immediately, and works
/// while a Pioneer modal dialog such as Save As is open, because RegisterHotKey is
/// system-wide and our message window is in our own process). Both end the same way: run
/// <see cref="DiagnoseCapture"/> on a background thread, then open the preview window.
/// NOTHING is sent from here: only the preview window's Send button posts anything.
///
/// Degrades quietly: if another app already owns Ctrl+Alt+D the registration fails,
/// <see cref="HotkeyRegistered"/> stays false and the button still works.
/// </summary>
public sealed class DiagnoseController : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int HotkeyId = 0x4452;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkD = 0x44;
    private static readonly IntPtr HwndMessage = new(-3);

    /// <summary>The whole capture (Win32 + UIA walk) must finish inside this; a partial capture is still shown.</summary>
    private static readonly TimeSpan CaptureBudget = TimeSpan.FromSeconds(60);

    public const int CountdownSeconds = 5;

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly OverlaySettings _settings;
    private HwndSource? _hotkeySource;
    private bool _busy;
    private DiagnosePreviewWindow? _preview;

    public DiagnoseController(OverlaySettings settings)
    {
        _settings = settings;
    }

    public bool HotkeyRegistered { get; private set; }

    /// <summary>Registers Ctrl+Alt+D on a message-only window of this process. Call once, on the UI thread.</summary>
    public void StartHotkey()
    {
        if (_hotkeySource is not null) return;
        try
        {
            var parameters = new HwndSourceParameters("RxVerifyDiagnoseHotkey")
            {
                ParentWindow = HwndMessage, // message-only window: never visible, never in the window list
                WindowStyle = 0,
                Width = 0,
                Height = 0
            };
            _hotkeySource = new HwndSource(parameters);
            _hotkeySource.AddHook(WndProc);
            HotkeyRegistered = RegisterHotKey(_hotkeySource.Handle, HotkeyId, ModControl | ModAlt | ModNoRepeat, VkD);
        }
        catch
        {
            HotkeyRegistered = false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            _ = DiagnoseSafe.RunAsync(() => CaptureAndPreviewAsync("hotkey Ctrl+Alt+D"), ReportFailure);
        }
        return IntPtr.Zero;
    }

    /// <summary>The Diagnose button: "Capturing in 5...4...3...2...1", then capture.</summary>
    public async void BeginWithCountdown() => await DiagnoseSafe.RunAsync(BeginWithCountdownCoreAsync, ReportFailure);

    private async Task BeginWithCountdownCoreAsync()
    {
        if (_busy)
        {
            FocusPreview();
            return;
        }
        _busy = true;
        try
        {
            var countdown = new DiagnoseCountdownWindow();
            countdown.Show();
            try
            {
                for (var n = CountdownSeconds; n >= 1; n--)
                {
                    countdown.SetStep(n);
                    await Task.Delay(TimeSpan.FromSeconds(1));
                }
            }
            finally
            {
                countdown.Close();
            }
        }
        catch
        {
            // Countdown is cosmetic; fall through to the capture.
        }
        finally
        {
            _busy = false;
        }
        await CaptureAndPreviewAsync($"button after a {CountdownSeconds} second countdown");
    }

    /// <summary>Anything that escaped a Diagnose step: say so with the exception TYPE only (never its message, which could carry window text). Nothing was sent.</summary>
    private void ReportFailure(string exceptionName)
    {
        _busy = false;
        MessageBox.Show($"Diagnose could not finish ({exceptionName}). Nothing was sent.", "Rx Verify - Diagnose",
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>Tooltip for the Diagnose buttons; says so when Ctrl+Alt+D could not be registered.</summary>
    public string ButtonTooltip => DiagnoseText.ButtonTooltip(HotkeyRegistered);

    private void FocusPreview()
    {
        try { _preview?.Activate(); }
        catch { /* best effort */ }
    }

    private async Task CaptureAndPreviewAsync(string trigger)
    {
        if (_busy)
        {
            FocusPreview();
            return;
        }
        _busy = true;
        try
        {
            var capturedUtc = DateTime.UtcNow;
            DiagnoseCaptureResult? result = null;
            string? failure = null;

            try
            {
                using var cts = new CancellationTokenSource(CaptureBudget);
                var work = Task.Run(() =>
                {
                    using var source = new WindowsDiagnoseSource();
                    return new DiagnoseCapture(source, FieldMap.TargetProcessNames).Run(cts.Token);
                });
                // A hung provider can block a UIA call that no token can interrupt; do not hang the app with it.
                var finished = await Task.WhenAny(work, Task.Delay(CaptureBudget + TimeSpan.FromSeconds(15)));
                if (finished == work) result = await work;
                else failure = "the capture did not finish in time (a window did not answer)";
            }
            catch (Exception ex)
            {
                failure = ex.GetType().Name;
            }

            if (result is null)
            {
                MessageBox.Show($"Diagnose could not capture: {failure}. Nothing was sent.", "Rx Verify - Diagnose",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var body = DiagnoseMessageBuilder.BodyLines(capturedUtc, trigger, result);
            var parts = DiagnoseMessageBuilder.BuildParts(BuildInfo.Summary, body);
            var session = new DiagnoseSession(parts);
            var sender = new FeedbackPartSender(new FeedbackSubmitter(_settings), !string.IsNullOrWhiteSpace(_settings.RxVerifyReportKey), AppDiagnostics.GetCommitSha());

            var preview = new DiagnosePreviewWindow(session, sender);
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
        finally
        {
            _busy = false;
        }
    }

    public void Dispose()
    {
        try
        {
            if (_hotkeySource is not null)
            {
                if (HotkeyRegistered) UnregisterHotKey(_hotkeySource.Handle, HotkeyId);
                _hotkeySource.RemoveHook(WndProc);
                _hotkeySource.Dispose();
            }
        }
        catch
        {
            // Exit-time cleanup must never throw.
        }
        _hotkeySource = null;
        HotkeyRegistered = false;
    }
}

/// <summary>Small always-on-top "Capturing in 5...4...3...2...1" strip. Never takes focus, so Pioneer's dialog stays the foreground window.</summary>
internal sealed class DiagnoseCountdownWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private readonly TextBlock _text = new()
    {
        Foreground = Brushes.White,
        FontSize = 20,
        FontWeight = FontWeights.Bold,
        Margin = new Thickness(18, 10, 18, 10)
    };

    private string _progress = "";

    public DiagnoseCountdownWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        SizeToContent = SizeToContent.WidthAndHeight;
        Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E));
        Content = _text;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Math.Max(0, (SystemParameters.WorkArea.Width - 340) / 2);
        Top = 24;
        _text.Text = "Capturing in...";

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        };
    }

    /// <summary>"Capturing in 5..." then "Capturing in 5...4..." and so on.</summary>
    public void SetStep(int secondsLeft)
    {
        _progress += (_progress.Length == 0 ? "" : "…") + secondsLeft;
        _text.Text = $"Capturing in {_progress}" + (secondsLeft > 1 ? "…" : "");
    }
}
