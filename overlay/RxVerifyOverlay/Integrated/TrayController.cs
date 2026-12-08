using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Threading;
using RxVerifyOverlay.Diagnose;
using RxVerifyOverlay.Recorder;
using RxVerifyOverlay.Reports;

namespace RxVerifyOverlay.Integrated;

/// <summary>
/// "When Pioneer is not open, minimize RxVerify to the task tray as an
/// icon" (Will, HQ MSG#1839). Owns the single notification-area icon and
/// the window Show/Hide side effects; WHEN to move is decided by the pure
/// TrayRule (edges only, covered by xUnit tests).
///
/// While PioneerRx is not running: MainWindow (and the Reports / Diagnose
/// preview windows, if open) are hidden, so nothing is on the taskbar, and
/// one icon sits in the tray. The integrated control box / boxes / hover
/// popup hide themselves exactly as before (IntegratedOverlayCoordinator
/// hides them when PioneerRx doesn't exist). When PioneerRx starts the
/// icon is removed and MainWindow goes back to what it does today for the
/// display mode: shown in Separate, hidden in Integrated.
///
/// Uses System.Windows.Forms.NotifyIcon (no extra package). Every WinForms
/// type is fully qualified here so nothing clashes with the WPF names.
/// The icon is removed on every exit path: <see cref="Dispose"/> is called
/// from App.OnExit (covers the X button, Quit, and the auto-update
/// shutdown, which all end in Application.Shutdown) and from the
/// unhandled-exception / process-exit hooks in App via
/// <see cref="DisposeInstance"/>.
/// </summary>
public sealed class TrayController : IDisposable
{
    /// <summary>Tooltip text for the tray icon (acceptance criterion 1).</summary>
    public const string Tooltip = "Rx Verify — waiting for PioneerRx";

    private const string IconResourceUri = "pack://application:,,,/Assets/rxverify-tray.ico";
    private const int ProbeIntervalMs = 500;

    // The one live controller, so crash/exit hooks that have no reference
    // to MainWindow can still pull the icon (a ghost icon otherwise
    // lingers in the tray until the mouse passes over it).
    private static TrayController? s_instance;

    private readonly Window _mainWindow;
    private readonly Func<bool> _isSeparateMode;
    private readonly Func<bool> _probe;
    private readonly DispatcherTimer _timer;
    private readonly List<Window> _hiddenByTray = new();

    private TrayState _state = TrayState.Initial;
    private System.Windows.Forms.NotifyIcon? _icon;
    private System.Windows.Forms.ContextMenuStrip? _menu;
    private bool _disposed;

    /// <param name="mainWindow">The Rx Verify main window (the one the tray icon opens).</param>
    /// <param name="isSeparateMode">True when DisplayMode is Separate (decides what MainWindow does when PioneerRx comes back).</param>
    /// <param name="probe">"Does PioneerRx exist anywhere" (IntegratedOverlayCoordinator.ProbePioneerPresence).</param>
    public TrayController(Window mainWindow, Func<bool> isSeparateMode, Func<bool> probe)
    {
        _mainWindow = mainWindow;
        _isSeparateMode = isSeparateMode;
        _probe = probe;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ProbeIntervalMs) };
        _timer.Tick += (_, _) => ProbeNow();
        s_instance = this;
    }

    /// <summary>True while Rx Verify is parked in the tray (PioneerRx closed and the icon is up). MainWindow uses it to send a minimize back to the tray.</summary>
    public bool InTray => !_disposed && _state.InTray && _icon is { Visible: true };

    /// <summary>Starts the periodic probe. Call once, after the startup probe.</summary>
    public void Start() => _timer.Start();

    /// <summary>Removes the icon of the one live controller, if any. Safe to call from any exit path, any number of times, never throws.</summary>
    public static void DisposeInstance()
    {
        try { s_instance?.Dispose(); } catch { /* exit path: best-effort only */ }
    }

    /// <summary>
    /// Runs one probe and applies the rule's decision. Called at startup
    /// (before MainWindow could be shown, so no window flashes up) and then
    /// by the timer. Returns whether Rx Verify is now in the tray.
    /// </summary>
    public bool ProbeNow()
    {
        if (_disposed) return false;

        bool exists;
        try { exists = _probe(); }
        catch { exists = true; } // a probe failure must never push the app into the tray

        var decision = TrayRule.Decide(_state, exists);
        _state = decision.NewState;

        if (decision.EnterTray) EnterTray();
        else if (decision.ExitTray) ExitTray();

        return InTray;
    }

    private void EnterTray()
    {
        try
        {
            EnsureIcon();
            _icon!.Visible = true;
        }
        catch
        {
            // No icon means no way back: never hide the app then. Show the
            // main window instead (the old "Waiting for PioneerRx" behaviour).
            try { _mainWindow.Show(); } catch { /* best-effort */ }
            return;
        }

        _hiddenByTray.Clear();
        try { _mainWindow.Hide(); } catch { /* best-effort */ }

        if (Application.Current is { } app)
        {
            foreach (Window window in app.Windows)
            {
                if (ReferenceEquals(window, _mainWindow) || !window.IsVisible) continue;
                // Non-modal windows only. The modal ReportErrorWindow is left
                // alone (hiding it would end its ShowDialog and lose the report).
                // A recording in progress keeps running; only its pill is
                // hidden and it is restored when PioneerRx returns.
                if (window is not (ReportsWindow or DiagnosePreviewWindow or FeedbackWindow or RecordingPillWindow)) continue;
                try
                {
                    window.Hide();
                    _hiddenByTray.Add(window);
                }
                catch { /* best-effort */ }
            }
        }
    }

    private void ExitTray()
    {
        if (_icon is not null) _icon.Visible = false;

        // PioneerRx is starting (its login window may be in front): restore
        // WITHOUT activating, so Rx Verify never steals focus from it.
        foreach (var window in _hiddenByTray)
        {
            try { ShowWithoutActivating(window); } catch { /* closed meanwhile */ }
        }
        _hiddenByTray.Clear();

        try
        {
            if (_isSeparateMode()) ShowWithoutActivating(_mainWindow);
            else _mainWindow.Hide(); // same as the old fallback: Integrated mode has no separate window
        }
        catch { /* best-effort */ }
    }

    /// <summary>Show() without taking focus (ShowActivated is switched off just for this call). A minimized window is put back to Normal.</summary>
    private static void ShowWithoutActivating(Window window)
    {
        var previous = window.ShowActivated;
        window.ShowActivated = false;
        try
        {
            window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        }
        finally
        {
            window.ShowActivated = previous;
        }
    }

    /// <summary>Tray left/double-click and "Open Rx Verify": show the main window and bring it forward.</summary>
    private void ShowMainWindow()
    {
        if (_disposed) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    /// <summary>"Quit Rx Verify": identical to the X button (MainWindow.Close runs the shared Closed cleanup and Application.Shutdown).</summary>
    private void Quit()
    {
        try { _mainWindow.Close(); }
        catch
        {
            // Quit must always end the process, even if Close() throws.
            Dispose();
            Application.Current?.Shutdown();
        }
    }

    private void EnsureIcon()
    {
        if (_icon is not null) return;

        _menu = new System.Windows.Forms.ContextMenuStrip();
        var open = new System.Windows.Forms.ToolStripMenuItem("Open Rx Verify");
        open.Font = new System.Drawing.Font(open.Font, System.Drawing.FontStyle.Bold);
        open.Click += (_, _) => ShowMainWindow();
        var quit = new System.Windows.Forms.ToolStripMenuItem("Quit Rx Verify");
        quit.Click += (_, _) => Quit();
        _menu.Items.Add(open);
        _menu.Items.Add(quit);

        var icon = new System.Windows.Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = Tooltip,
            ContextMenuStrip = _menu,
            Visible = false,
        };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == System.Windows.Forms.MouseButtons.Left) ShowMainWindow();
        };
        icon.DoubleClick += (_, _) => ShowMainWindow();
        _icon = icon;
    }

    private static System.Drawing.Icon LoadIcon()
    {
        try
        {
            var info = Application.GetResourceStream(new Uri(IconResourceUri));
            if (info?.Stream is { } stream)
            {
                using (stream)
                {
                    return new System.Drawing.Icon(stream, System.Windows.Forms.SystemInformation.SmallIconSize);
                }
            }
        }
        catch
        {
            // Fall through to the stock icon: an icon of any kind beats no icon.
        }
        return System.Drawing.SystemIcons.Application;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (ReferenceEquals(s_instance, this)) s_instance = null;

        try { _timer.Stop(); } catch { /* exit path */ }
        try
        {
            if (_icon is not null)
            {
                _icon.Visible = false; // pulls it from the tray right now
                _icon.Dispose();
                _icon = null;
            }
        }
        catch { /* exit path */ }
        try { _menu?.Dispose(); } catch { /* exit path */ }
        _menu = null;
    }
}
