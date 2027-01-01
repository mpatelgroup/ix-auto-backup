using System.Windows;
using System.Windows.Threading;
using IXAutoBackup.App.Services;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.Updating;

namespace IXAutoBackup.App;

public partial class App : Application
{
    /// <summary>Set when the user chose Exit so the main window does not hide to tray.</summary>
    public static bool ExitRequested { get; private set; }

    private System.Windows.Forms.NotifyIcon? _tray;
    private System.Drawing.Icon? _trayIcon;
    private DispatcherTimer? _schedulerTimer;
    private DispatcherTimer? _updateTimer;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Remove the ".old" binary left by the previous self-update, if any.
        UpdateInstaller.CleanupPreviousUpdate();

        AppServices.Tasks.Load();
        AppServices.Run.Log += LogFile.Append;
        // Failed run / failed verification / failed upload → tray balloon.
        AppServices.Run.Failed += OnTaskFailed;
        // Trial flips to expired at midnight while running → popup once.
        LicenseGate.StatusChanged += OnLicenseStatusChanged;
        LogFile.Append($"IX Auto Backup started ({AppServices.Tasks.Tasks.Count} task(s) loaded).");

        CreateTrayIcon();

        _schedulerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _schedulerTimer.Tick += (_, _) => Scheduler.Tick();
        _schedulerTimer.Start();

        // Update channel: one check shortly after start, then once a day.
        // Silent — results go to the log file, notifications to the tray.
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
        _updateTimer.Tick += OnUpdateCheckTick;
        _updateTimer.Start();

        Scheduler.RunStartupTasks();

        // "auto start and Hide": launched from the HKCU Run key with /hidden,
        // the window stays out of the way — the tray icon is the interface.
        var startHidden = e.Args.Any(a =>
            a.Equals("/hidden", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--hidden", StringComparison.OrdinalIgnoreCase));

        var window = new MainWindow();
        MainWindow = window;
        if (startHidden)
            LogFile.Append("Started hidden — running in the tray only.");
        else
            window.Show();

        // Trial already over → pop up once per session, hidden start or not.
        if (LicenseGate.Status.IsLocked)
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
                () => TrialExpiredWindow.ShowOnce(window));
    }

    /// <summary>The trial ended (or a key was deactivated) while running.</summary>
    private void OnLicenseStatusChanged() =>
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            () => TrialExpiredWindow.ShowOnce(Current.MainWindow));

    protected override void OnExit(ExitEventArgs e)
    {
        _schedulerTimer?.Stop();
        _updateTimer?.Stop();
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Icon = null;
            _tray.Dispose();
            _tray = null;
        }
        _trayIcon?.Dispose();
        _trayIcon = null;
        LogFile.Append("IX Auto Backup exited.");
        base.OnExit(e);
    }

    public static void ShowMainWindow()
    {
        if (Current.MainWindow is not MainWindow window)
            return;
        window.Show();
        window.WindowState = WindowState.Normal;
        window.Activate();
    }

    public static void OpenWebsite()
    {
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo("https://ixsystems.in") { UseShellExecute = true });
        }
        catch
        {
            // opening the browser must never break the app
        }
    }

    public static void ExitApp()
    {
        ExitRequested = true;
        Current.Shutdown();
    }

    /// <summary>Balloon in the tray — used by the update and failure flows, never throws.</summary>
    public static void ShowTrayBalloon(string title, string text, bool error = false)
    {
        if (Current is not App app || app._tray is null)
            return;
        try
        {
            app._tray.ShowBalloonTip(8000, title, text,
                error ? System.Windows.Forms.ToolTipIcon.Error
                      : System.Windows.Forms.ToolTipIcon.Info);
        }
        catch { /* balloons are best effort */ }
    }

    /// <summary>
    /// Desktop notification for a failed backup, a failed verification or a
    /// failed remote upload — always logged as well, so nothing is lost when
    /// the balloon has already timed out.
    /// </summary>
    private static void OnTaskFailed(BackupTask task, string reason)
    {
        LogFile.Append($"[{task.Name}] NOTIFICATION: {reason}");
        ShowTrayBalloon($"IX Auto Backup — {task.Name}", reason, error: true);
    }

    private void OnUpdateCheckTick(object? sender, EventArgs e)
    {
        _updateTimer!.Interval = TimeSpan.FromHours(24); // first check soon, then daily
        _ = UpdateService.CheckAsync(interactive: false);
    }

    private void CreateTrayIcon()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Open IX Auto Backup", null, (_, _) => ShowMainWindow());
        menu.Items.Add("Run all backups", null, (_, _) =>
            _ = AppServices.Run.RunAllAsync(AppServices.Tasks.Tasks.Where(t => t.Enabled).ToList()));
        menu.Items.Add("ixsystems.in website", null, (_, _) => OpenWebsite());
        menu.Items.Add("License / About...", null, (_, _) =>
        {
            ShowMainWindow();
            if (Current.MainWindow is MainWindow window)
                window.ShowLicenseDialog();
        });
        menu.Items.Add("Check for updates", null, (_, _) =>
            _ = UpdateService.CheckAsync(interactive: true));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());

        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "IX Auto Backup",
            ContextMenuStrip = menu,
            Visible = true
        };
        _tray.DoubleClick += (_, _) => ShowMainWindow();
    }

    /// <summary>
    /// The ixsystems.in logo embedded as a WPF resource, sized for the tray.
    /// Read straight out of this assembly's .g.resources: Application's resource
    /// lookup binds to the entry assembly, which is not necessarily ours.
    /// Falls back to the generic system icon so the tray is never blank.
    /// </summary>
    public static System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var bytes = ReadEmbeddedResource("app.ico");
            if (bytes is { Length: > 0 })
            {
                using var buffer = new MemoryStream(bytes, writable: false);
                // The .ico ships 16–256 px; the tray wants the 16 px frame.
                return new System.Drawing.Icon(buffer, 16, 16);
            }
        }
        catch
        {
            // fall through to the system icon
        }
        return System.Drawing.SystemIcons.Application;
    }

    private static byte[]? ReadEmbeddedResource(string name)
    {
        var assembly = typeof(App).Assembly;
        using var stream = assembly.GetManifestResourceStream("IXAutoBackup.g.resources");
        if (stream is null)
            return null;

        using var reader = new System.Resources.ResourceReader(stream);
        var enumerator = reader.GetEnumerator();
        while (enumerator.MoveNext())
        {
            if (!string.Equals(enumerator.Key as string, name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (enumerator.Value is not UnmanagedMemoryStream resource)
                return null;

            using var copy = new MemoryStream();
            resource.CopyTo(copy);
            return copy.ToArray();
        }
        return null;
    }
}
