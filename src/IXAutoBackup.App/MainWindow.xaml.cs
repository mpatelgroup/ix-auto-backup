using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using IXAutoBackup.App.Services;
using IXAutoBackup.App.ViewModels;
using IXAutoBackup.Core.Engine;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.Verification;

namespace IXAutoBackup.App;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<TaskRow> _rows = new();
    private bool _checking; // Check Data in flight — keep its button disabled

    public MainWindow()
    {
        InitializeComponent();
        TitleBar.Apply(this);
        TasksGrid.ItemsSource = _rows;
        AppServices.Run.Log += OnLog;
        AppServices.Run.StatusChanged += OnStatusChanged;
        AppServices.Run.Progress += OnProgress;
        LicenseGate.StatusChanged += OnLicenseStatusChanged;
        ChkStartWithWindows.IsChecked = WindowsStartup.IsEnabled();
        LoadRows();
        LicenseGate.Refresh();
        AppendSystemLog($"Loaded {_rows.Count} task(s). Close hides the window to the tray.");
        UpdateButtons();
        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        PromptIfLocked();
    }

    private bool _lockPromptShown;

    /// <summary>Shows the license dialog (toolbar, tray or automatic lock prompt).</summary>
    public void ShowLicenseDialog()
    {
        var dialog = new LicenseDialog { Owner = this };
        dialog.ShowDialog();
    }

    private void PromptIfLocked()
    {
        if (LicenseGate.Status.IsLocked && !_lockPromptShown && IsVisible)
        {
            _lockPromptShown = true;
            ShowLicenseDialog();
        }
        else if (!LicenseGate.Status.IsLocked)
        {
            _lockPromptShown = false;
        }
    }

    private void OnLicenseStatusChanged() =>
        Dispatcher.BeginInvoke(() =>
        {
            UpdateButtons();
            PromptIfLocked();
        });

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (App.ExitRequested)
            return;
        e.Cancel = true;
        Hide();
    }

    private void LoadRows()
    {
        _rows.Clear();
        foreach (var task in AppServices.Tasks.Tasks)
            _rows.Add(new TaskRow(task));
    }

    private TaskRow? SelectedRow() => TasksGrid.SelectedItem as TaskRow;

    // ---------- log / status ----------

    private void OnLog(string message) =>
        Dispatcher.BeginInvoke(() => AppendSystemLog(message));

    private void AppendSystemLog(string message)
    {
        LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }

    private void OnStatusChanged(BackupTask task) =>
        Dispatcher.BeginInvoke(() =>
        {
            var row = _rows.FirstOrDefault(r => r.Task.Id == task.Id);
            if (row is null) return;
            row.Status = !AppServices.Run.IsRunning(task.Id)
                ? "Idle"
                : AppServices.Run.IsPaused(task.Id) ? "Paused" : "Running...";
            row.Refresh();
            UpdateButtons();
        });

    /// <summary>Progress arrives on the engine thread; hop to the UI thread.</summary>
    private void OnProgress(BackupTask task, BackupProgress progress) =>
        Dispatcher.BeginInvoke(() =>
        {
            var row = _rows.FirstOrDefault(r => r.Task.Id == task.Id);
            if (row is not null)
            {
                row.Percent = progress.Percent;
                row.SpeedBps = progress.BytesPerSecond;
            }
        });

    private void UpdateButtons()
    {
        var row = SelectedRow();
        var running = row is not null && AppServices.Run.IsRunning(row.Task.Id);
        var paused = row is not null && AppServices.Run.IsPaused(row.Task.Id);
        var locked = LicenseGate.Status.IsLocked;

        BtnNew.IsEnabled = !locked;
        BtnEdit.IsEnabled = !locked && row is not null;
        BtnClone.IsEnabled = !locked && row is not null;
        BtnDelete.IsEnabled = !locked && row is not null;
        BtnRun.IsEnabled = !locked && row is not null && !running;
        BtnPause.IsEnabled = !locked && running;
        BtnPause.Content = paused ? "Resume" : "Pause";
        BtnStop.IsEnabled = !locked && running;
        BtnCheckData.IsEnabled = row is not null && !running && !_checking;
        BtnOpen.IsEnabled = row is not null;
        BtnRunAll.IsEnabled = !locked
                              && _rows.Any(r => r.Task.Enabled)
                              && _rows.Any(r => !AppServices.Run.IsRunning(r.Task.Id));
        ChkStartWithWindows.IsEnabled = true;
        BtnLicense.Content = locked ? "License ⚠" : "License";
    }

    // ---------- toolbar ----------

    private void BtnNew_Click(object sender, RoutedEventArgs e)
    {
        if (LicenseGate.Status.IsLocked)
        {
            ShowLicenseDialog();
            return;
        }
        var task = new BackupTask();
        if (EditTask(task, isNew: true) == true)
        {
            AppServices.Tasks.Tasks.Add(task);
            AppServices.Tasks.Save();
            LoadRows();
            TasksGrid.SelectedItem = _rows.LastOrDefault(r => r.Task.Id == task.Id);
            AppendSystemLog($"Created task \"{task.Name}\".");
        }
    }

    private void BtnEdit_Click(object sender, RoutedEventArgs e) => EditSelected();

    private void BtnClone_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedRow();
        if (row is null) return;
        if (LicenseGate.Status.IsLocked)
        {
            ShowLicenseDialog();
            return;
        }

        // Deep copy with a fresh Id; give it a unique name so the pair is
        // obvious in the list, then let the user Edit it (destination etc.).
        var clone = row.Task.Clone();
        clone.Name = UniqueCopyName(row.Task.Name);
        AppServices.Tasks.Tasks.Add(clone);
        AppServices.Tasks.Save();
        LoadRows();
        TasksGrid.SelectedItem = _rows.FirstOrDefault(r => r.Task.Id == clone.Id);
        UpdateButtons();
        AppendSystemLog($"Cloned task \"{row.Task.Name}\" → \"{clone.Name}\".");
    }

    /// <summary>"Backup" → "Backup (copy)", "Backup (copy)" → "Backup (copy 2)".</summary>
    private string UniqueCopyName(string baseName)
    {
        var name = $"{baseName} (copy)";
        var n = 2;
        while (_rows.Any(r => string.Equals(r.Task.Name, name, StringComparison.OrdinalIgnoreCase)))
            name = $"{baseName} (copy {n++})";
        return name;
    }

    private async void BtnCheckData_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedRow();
        if (row is null || _checking) return;
        if (AppServices.Run.IsRunning(row.Task.Id))
        {
            MessageBox.Show(this, "The task is currently running — wait for it to finish.",
                "IX Auto Backup", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _checking = true;
        UpdateButtons();
        AppendSystemLog($"[{row.Name}] Checking backup data...");
        try
        {
            // The scan can read gigabytes (and decrypt .ixb archives), so it
            // must never run on the UI thread.
            var result = await Task.Run(() =>
                DataChecker.Check(row.Task, m => Dispatcher.BeginInvoke(() =>
                    AppendSystemLog($"[{row.Name}] {m}"))));

            var text = result.Message;
            if (result.Problems.Count > 0)
                text += "\n\n" + string.Join("\n", result.Problems);
            if (!result.Success && result.Present < result.Expected)
                text += "\n\nRun the task to copy the missing/changed files again.";

            MessageBox.Show(this, text, "Check Data — " + row.Task.Name,
                MessageBoxButton.OK,
                result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            AppendSystemLog($"[{row.Name}] Check failed: {ex.Message}");
            MessageBox.Show(this, $"The check could not run:\n{ex.Message}", "Check Data",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _checking = false;
            UpdateButtons();
        }
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedRow();
        if (row is null) return;
        if (AppServices.Run.IsRunning(row.Task.Id))
        {
            MessageBox.Show(this, "The task is currently running.", "IX Auto Backup",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var answer = MessageBox.Show(this,
            $"Delete task \"{row.Task.Name}\"?\n\nBackups already written to the destination are kept.",
            "IX Auto Backup", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;

        AppServices.Tasks.Tasks.Remove(row.Task);
        AppServices.Tasks.Save();
        LoadRows();
        UpdateButtons();
        AppendSystemLog($"Deleted task \"{row.Name}\".");
    }

    private async void BtnRun_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedRow();
        if (row is null) return;
        await RunOne(row);
    }

    private void BtnPause_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedRow();
        if (row is null || !AppServices.Run.IsRunning(row.Task.Id)) return;

        if (AppServices.Run.IsPaused(row.Task.Id))
            AppServices.Run.Resume(row.Task);
        else
            AppServices.Run.Pause(row.Task);

        row.Status = AppServices.Run.IsPaused(row.Task.Id) ? "Paused" : "Running...";
        UpdateButtons();
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedRow();
        if (row is null || !AppServices.Run.IsRunning(row.Task.Id)) return;
        AppServices.Run.Cancel(row.Task);
        AppendSystemLog($"[{row.Name}] Stop requested — the run aborts within the current file.");
    }

    private async void BtnRunAll_Click(object sender, RoutedEventArgs e)
    {
        var enabled = _rows.Where(r => r.Task.Enabled).Select(r => r.Task).ToList();
        if (enabled.Count == 0)
        {
            AppendSystemLog("No enabled tasks to run.");
            return;
        }
        UpdateButtons();
        await AppServices.Run.RunAllAsync(enabled);
        foreach (var row in _rows)
            row.Refresh();
        UpdateButtons();
    }

    private void BtnLicense_Click(object sender, RoutedEventArgs e) => ShowLicenseDialog();

    private void BtnWebsite_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://ixsystems.in") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendSystemLog($"Could not open website: {ex.Message}");
        }
    }

    private void BtnOpen_Click(object sender, RoutedEventArgs e)
    {
        var row = SelectedRow();
        var path = row is not null && !string.IsNullOrWhiteSpace(row.Task.Destination)
            ? row.Task.Destination
            : AppServices.DataDir;
        try
        {
            if (!Directory.Exists(path))
                Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendSystemLog($"Could not open folder: {ex.Message}");
        }
    }

    private void ChkStartWithWindows_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return; // initial state set in constructor
        try
        {
            WindowsStartup.SetEnabled(ChkStartWithWindows.IsChecked == true);
            AppendSystemLog(ChkStartWithWindows.IsChecked == true
                ? "Will start with Windows — hidden, in the tray."
                : "No longer starts with Windows.");
        }
        catch (Exception ex)
        {
            AppendSystemLog($"Could not change startup setting: {ex.Message}");
            ChkStartWithWindows.IsChecked = WindowsStartup.IsEnabled();
        }
    }

    // ---------- grid ----------

    private void TasksGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateButtons();

    private void TasksGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedRow() is not null)
            EditSelected();
    }

    private bool? EditSelected()
    {
        var row = SelectedRow();
        if (row is null) return null;
        return EditTask(row.Task, isNew: false);
    }

    private bool? EditTask(BackupTask task, bool isNew)
    {
        if (LicenseGate.Status.IsLocked)
        {
            ShowLicenseDialog();
            return null;
        }
        if (AppServices.Run.IsRunning(task.Id))
        {
            MessageBox.Show(this, "The task is currently running.", "IX Auto Backup",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        var dialog = new TaskEditorWindow(task, isNew) { Owner = this };
        var result = dialog.ShowDialog();
        if (result == true)
        {
            AppServices.Tasks.Save();
            var row = _rows.FirstOrDefault(r => r.Task.Id == task.Id);
            if (row is null)
                LoadRows();
            else
                row.Refresh();
            UpdateButtons();
        }
        return result;
    }

    private async Task RunOne(TaskRow row)
    {
        if (AppServices.Run.IsRunning(row.Task.Id)) return;
        row.Status = "Running...";
        UpdateButtons();
        await AppServices.Run.RunAsync(row.Task);
        row.Status = "Idle";
        row.Refresh();
        UpdateButtons();
    }
}
