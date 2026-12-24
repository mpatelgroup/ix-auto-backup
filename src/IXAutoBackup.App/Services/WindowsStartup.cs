using Microsoft.Win32;

namespace IXAutoBackup.App.Services;

/// <summary>Registers/unregisters the app under HKCU Run so it starts with Windows.</summary>
public static class WindowsStartup
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "IXAutoBackup";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(ValueName) is string;
        }
        catch
        {
            return false;
        }
    }

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                        ?? throw new InvalidOperationException("Cannot open the HKCU Run key.");
        if (enabled)
        {
            // Prefer the per-user install so the Run entry survives a moved/deleted
            // working copy; fall back to whatever executable is running.
            var installed = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "IX Auto Backup", "IXAutoBackup.exe");
            var exe = File.Exists(installed)
                ? installed
                : Environment.ProcessPath
                  ?? throw new InvalidOperationException("Cannot determine the executable path.");
            // /hidden: start in the tray without showing the main window.
            key.SetValue(ValueName, $"\"{exe}\" /hidden");
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
