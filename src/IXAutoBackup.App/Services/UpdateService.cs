using System.Diagnostics;
using System.Windows;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.Updating;

namespace IXAutoBackup.App.Services;

/// <summary>
/// Checks GitHub for a new release, downloads it, verifies it and swaps it in
/// for the running exe. Automatic on start-up and once a day, interactive from
/// the tray menu. A running backup is never interrupted: when tasks are busy
/// the restart waits until the last one finishes.
/// </summary>
public static class UpdateService
{
    private static bool _checking;
    private static bool _staged;
    private static bool _restartHooked;

    /// <summary>True once a new binary is in place and only a restart is missing.</summary>
    public static bool IsStaged => _staged;

    public static async Task CheckAsync(bool interactive)
    {
        if (_checking)
            return;
        if (_staged)
        {
            if (interactive)
                MessageBox.Show(
                    $"An update is already downloaded and will be active the next time " +
                    $"IX Auto Backup starts.\n\n{GitHubUpdater.ReleasesPageUrl}",
                    "IX Auto Backup", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _checking = true;
        try
        {
            var info = await GitHubUpdater.CheckAsync();
            if (info is null)
            {
                LogFile.Append($"Update check: up to date (v{GitHubUpdater.CurrentVersion}).");
                if (interactive)
                    MessageBox.Show(
                        $"You are up to date.\n\nInstalled version: v{GitHubUpdater.CurrentVersion}" +
                        $"\nAll releases: {GitHubUpdater.ReleasesPageUrl}",
                        "IX Auto Backup", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            LogFile.Append($"Update {info.Version} available (installed v{GitHubUpdater.CurrentVersion}).");
            if (interactive)
            {
                var answer = MessageBox.Show(
                    $"A new version is available: v{info.Version}\n" +
                    $"You have v{GitHubUpdater.CurrentVersion}.\n\n" +
                    "Download and install it now? IX Auto Backup will restart to finish.",
                    "IX Auto Backup — update available",
                    MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (answer != MessageBoxResult.Yes)
                    return;
            }

            await InstallAsync(info, interactive);
        }
        catch (Exception ex)
        {
            LogFile.Append($"Update check failed: {ex.Message}");
            if (interactive)
                MessageBox.Show($"Could not check for updates:\n{ex.Message}", "IX Auto Backup",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _checking = false;
        }
    }

    private static async Task InstallAsync(UpdateInfo info, bool interactive)
    {
        if (UpdateInstaller.IsPortableInstall)
        {
            // A folder install is many files; swapping one exe would mix versions.
            const string msg = "This is a portable (folder) install — download the new " +
                               "package from the releases page and unpack it over the old one.";
            LogFile.Append(msg);
            if (interactive)
                MessageBox.Show($"{msg}\n\n{GitHubUpdater.ReleasesPageUrl}", "IX Auto Backup",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            else
                App.ShowTrayBalloon("Update available",
                    $"Version {info.Version} is out — portable installs update from the website.");
            OpenReleasesPage();
            return;
        }

        string downloaded;
        try
        {
            downloaded = await UpdateInstaller.DownloadAsync(info, LogFile.Append);
        }
        catch (Exception ex)
        {
            LogFile.Append($"Update download failed: {ex.Message}");
            if (interactive)
                MessageBox.Show($"Could not download the update:\n{ex.Message}\n\n" +
                                $"Manual download: {GitHubUpdater.ReleasesPageUrl}",
                    "IX Auto Backup", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!UpdateInstaller.SwapIn(downloaded, null, LogFile.Append))
        {
            // Read-only folder or locked exe — fall back to a manual download.
            const string msg = "The new version was downloaded but could not replace the running " +
                               "file (folder not writable?). Take the manual download instead.";
            LogFile.Append(msg);
            if (interactive)
                MessageBox.Show($"{msg}\n\n{GitHubUpdater.ReleasesPageUrl}", "IX Auto Backup",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            else
                App.ShowTrayBalloon("Update ready", "Automatic install was blocked — download it from the website.");
            OpenReleasesPage();
            return;
        }

        _staged = true;
        if (AppServices.Run.AnyRunning)
        {
            // Never interrupt a backup: finish the run, then restart.
            App.ShowTrayBalloon("Update installed",
                $"Version {info.Version} will be active after the current backup finishes.");
            if (!_restartHooked)
            {
                _restartHooked = true;
                AppServices.Run.StatusChanged += OnStatusChanged;
            }
        }
        else
        {
            App.ShowTrayBalloon("Updating", $"Restarting into version {info.Version}...");
            Restart();
        }
    }

    private static void OnStatusChanged(BackupTask task)
    {
        if (AppServices.Run.AnyRunning)
            return;
        AppServices.Run.StatusChanged -= OnStatusChanged;
        _restartHooked = false;
        Restart();
    }

    private static void Restart()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null)
            {
                App.ExitApp();
                return;
            }
            var args = string.Join(" ", Environment.GetCommandLineArgs()
                .Skip(1).Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
            Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true });
            LogFile.Append("Restarting to finish the update.");
            App.ExitApp();
        }
        catch (Exception ex)
        {
            LogFile.Append($"Automatic restart failed: {ex.Message} — the new version starts " +
                           "the next time IX Auto Backup is opened.");
            _staged = false; // files are already swapped; allow a manual retry prompt
        }
    }

    private static void OpenReleasesPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(GitHubUpdater.ReleasesPageUrl)
                { UseShellExecute = true });
        }
        catch { /* the browser must never break the update flow */ }
    }
}
