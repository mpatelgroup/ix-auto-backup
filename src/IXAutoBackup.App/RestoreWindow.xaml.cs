using System.Windows;
using System.Windows.Controls;
using IXAutoBackup.App.Services;
using IXAutoBackup.Core.Compression;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.Restore;
using IXAutoBackup.Core.State;
using IXAutoBackup.Core.Util;
using Microsoft.Win32;

namespace IXAutoBackup.App;

/// <summary>
/// Restore wizard: pick a task (or any .zip/.ixb archive), pick a restore
/// point, and put the files back — to their original locations (mapped
/// through the task's snapshots) or into any chosen folder.
/// </summary>
public partial class RestoreWindow : Window
{
    private const string FileModeLabel = "Archive file (.zip / .ixb)…";

    private readonly List<BackupTask> _tasks = new();
    private CancellationTokenSource? _cts;
    private bool _busy;

    private sealed record PointItem(string Label, string Path, bool IsArchive, bool Encrypted);

    public RestoreWindow()
    {
        InitializeComponent();
        foreach (var task in AppServices.Tasks.Tasks)
        {
            _tasks.Add(task);
            CboSource.Items.Add(task.Name);
        }
        CboSource.Items.Add(FileModeLabel);
        if (CboSource.Items.Count > 0)
            CboSource.SelectedIndex = 0;
        UpdatePasswordVisibility(false);
    }

    private bool IsFileMode => CboSource.SelectedIndex >= _tasks.Count && CboSource.SelectedIndex >= 0;

    private BackupTask? SelectedTask =>
        IsFileMode || CboSource.SelectedIndex < 0 ? null : _tasks[CboSource.SelectedIndex];

    // ---------- selection ----------

    private void CboSource_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var fileMode = IsFileMode;
        LblPoint.Text = fileMode ? "ARCHIVE FILE" : "RESTORE POINT";
        CboPoint.Visibility = fileMode ? Visibility.Collapsed : Visibility.Visible;
        TxtArchive.Visibility = fileMode ? Visibility.Visible : Visibility.Collapsed;
        BtnBrowseArchive.Visibility = fileMode ? Visibility.Visible : Visibility.Collapsed;
        UpdateOriginalAvailability();

        if (fileMode)
        {
            CboPoint.Items.Clear();
            LblPointHint.Text = "Any .zip or .ixb backup archive — restored into the folder chosen below.";
            UpdatePasswordVisibility();
        }
        else
        {
            LoadPoints();
        }
    }

    private void LoadPoints()
    {
        CboPoint.Items.Clear();
        var task = SelectedTask;
        if (task is null)
            return;

        var taskDir = StateStore.GetTaskDir(task);
        if (!Directory.Exists(taskDir))
        {
            LblPointHint.Text = "This task has never run — there is no restore point yet.";
            UpdateOriginalAvailability();
            return;
        }

        var points = new List<PointItem>();
        try
        {
            foreach (var dir in Directory.GetDirectories(taskDir))
            {
                var name = Path.GetFileName(dir);
                if (name.Equals("reports", StringComparison.OrdinalIgnoreCase))
                    continue;
                points.Add(new PointItem(
                    $"{name}   ·   folder   ·   {File.GetLastWriteTime(dir):yyyy-MM-dd HH:mm}",
                    dir, IsArchive: false, Encrypted: false));
            }
            foreach (var file in Directory.GetFiles(taskDir))
            {
                var ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext is not (".zip" or ".ixb"))
                    continue;
                points.Add(new PointItem(
                    $"{Path.GetFileName(file)}   ·   {PathUtil.FormatBytes(new FileInfo(file).Length)}   ·   {File.GetLastWriteTime(file):yyyy-MM-dd HH:mm}",
                    file, IsArchive: true, Encrypted: ArchiveExtractor.IsEncrypted(file)));
            }
        }
        catch (Exception ex)
        {
            LblPointHint.Text = "Could not list restore points: " + ex.Message;
            return;
        }

        points.Sort((a, b) => File.GetLastWriteTime(b.Path).CompareTo(File.GetLastWriteTime(a.Path)));
        foreach (var p in points)
            CboPoint.Items.Add(p);

        if (points.Count == 0)
        {
            LblPointHint.Text = "No restore points found in the destination yet.";
            UpdateOriginalAvailability();
            return;
        }

        CboPoint.SelectedIndex = 0; // fires CboPoint_SelectionChanged
        LblPointHint.Text = points[0].IsArchive
            ? "An archive restore point."
            : "A folder exactly as it was copied by the backup.";
        UpdateOriginalAvailability();
    }

    private void CboPoint_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CboPoint.SelectedItem is not PointItem point)
            return;
        LblPointHint.Text = point.IsArchive
            ? point.Encrypted
                ? "Encrypted archive — enter the task's password below before restoring."
                : "ZIP archive — files are placed with the backup's folder structure."
            : "Folder holding the backed-up files.";
        UpdatePasswordVisibility(point.IsArchive && point.Encrypted);
    }

    /// <summary>"Original location" needs a recorded snapshot to map files back.</summary>
    private void UpdateOriginalAvailability()
    {
        var task = SelectedTask;
        var canOriginal = false;
        if (task is not null && !IsFileMode)
        {
            try
            {
                var state = StateStore.Load(StateStore.GetTaskDir(task));
                canOriginal = Restorer.BuildOriginalMap(task, state).Count > 0;
            }
            catch { /* no data */ }
        }

        RdoOriginal.IsEnabled = canOriginal;
        RdoOriginal.ToolTip = canOriginal
            ? "Every file goes back to the folder it was backed up from."
            : "No recorded snapshot to map the files back with — choose a folder instead.";
        if (!canOriginal && RdoOriginal.IsChecked == true)
            RdoFolder.IsChecked = true;
        TargetRadio_Checked(this, new RoutedEventArgs());
    }

    private void UpdatePasswordVisibility(bool? show = null)
    {
        var visible = show ?? (IsFileMode && !string.IsNullOrWhiteSpace(TxtArchive.Text) &&
                               File.Exists(TxtArchive.Text) && ArchiveExtractor.IsEncrypted(TxtArchive.Text));
        PnlPassword.Visibility = visible == true ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- browse ----------

    private void BtnBrowseArchive_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a backup archive",
            Filter = "Backup archives (*.zip;*.ixb)|*.zip;*.ixb|All files (*.*)|*.*"
        };
        if (!string.IsNullOrWhiteSpace(TxtArchive.Text) && File.Exists(TxtArchive.Text))
            dialog.InitialDirectory = Path.GetDirectoryName(TxtArchive.Text);
        if (dialog.ShowDialog(this) != true)
            return;
        TxtArchive.Text = dialog.FileName;
        LblPointHint.Text = PathUtil.FormatBytes(new FileInfo(dialog.FileName).Length) +
                            " archive — restored into the folder chosen below.";
        UpdatePasswordVisibility();
    }

    private void BtnBrowseTarget_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose the restore folder" };
        if (!string.IsNullOrWhiteSpace(TxtTarget.Text) && Directory.Exists(TxtTarget.Text))
            dialog.InitialDirectory = TxtTarget.Text;
        if (dialog.ShowDialog(this) == true)
            TxtTarget.Text = dialog.FolderName;
    }

    private void TargetRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (TxtTarget is null)
            return;
        var original = RdoOriginal.IsChecked == true;
        TxtTarget.IsEnabled = !original;
        BtnBrowseTarget.IsEnabled = !original;
        if (original)
            LblStatus.Text = "Every file will be put back to the folder it was backed up from.";
        else if (!_busy && (TxtTarget.Text.Length == 0))
            LblStatus.Text = "Choose the folder to restore into.";
    }

    // ---------- restore ----------

    private async void BtnRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        string path;
        bool isArchive;
        string? targetRoot;
        BackupTask task;
        TaskState state;
        var overwrite = ChkOverwrite.IsChecked == true;

        if (IsFileMode)
        {
            path = TxtArchive.Text.Trim();
            if (path.Length == 0 || !File.Exists(path))
            {
                Warn("Please choose a backup archive file.");
                return;
            }
            targetRoot = TxtTarget.Text.Trim();
            if (targetRoot.Length == 0)
            {
                Warn("Please choose the folder to restore into.");
                return;
            }
            // File mode has no task context, so mapping is unavailable by
            // design — the archive's structure is kept under the folder.
            task = new BackupTask { Name = Path.GetFileNameWithoutExtension(path) };
            state = new TaskState();
            isArchive = true;
        }
        else
        {
            if (CboPoint.SelectedItem is not PointItem point)
            {
                Warn("Please choose a restore point.");
                return;
            }
            task = SelectedTask!;
            if (AppServices.Run.IsRunning(task.Id))
            {
                Warn("The task is currently running — wait for it to finish before restoring.");
                return;
            }
            try
            {
                state = StateStore.Load(StateStore.GetTaskDir(task));
            }
            catch (Exception ex)
            {
                Warn("Could not read the task state: " + ex.Message);
                return;
            }
            path = point.Path;
            isArchive = point.IsArchive;
            targetRoot = RdoOriginal.IsChecked == true ? null : TxtTarget.Text.Trim();
            if (targetRoot is not null && targetRoot.Length == 0)
            {
                Warn("Please choose the folder to restore into.");
                return;
            }
        }

        _busy = true;
        _cts = new CancellationTokenSource();
        SetBusyUi(restoring: true);
        LblStatus.Text = isArchive ? "Preparing archive..." : "Restoring...";

        try
        {
            var progress = new Progress<RestoreProgress>(p =>
                LblStatus.Text = p.Phase == "Extracting"
                    ? $"{p.Phase}: {p.Detail}"
                    : $"Restored {p.FilesDone} file(s) ({PathUtil.FormatBytes(p.BytesDone)}) — {p.Detail}");

            var log = new Action<string>(m => Dispatcher.BeginInvoke(() => LblStatus.Text = m));
            var token = _cts.Token;
            var result = await Task.Run(() => isArchive
                ? Restorer.RestoreArchive(path, PwPassword.Password, task, state, targetRoot,
                    overwrite, log, progress, token)
                : Restorer.RestoreFolder(path, task, state, targetRoot,
                    overwrite, log, progress, token), token);

            LblStatus.Text = result.Message;
            var text = result.Message;
            if (result.Problems.Count > 0)
                text += "\n\n" + string.Join("\n", result.Problems);
            MessageBox.Show(this, text,
                "Restore — " + (SelectedTask?.Name ?? Path.GetFileName(path)),
                MessageBoxButton.OK,
                result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (OperationCanceledException)
        {
            LblStatus.Text = "Restore cancelled.";
        }
        catch (Exception ex)
        {
            LblStatus.Text = "Restore failed: " + ex.Message;
            MessageBox.Show(this, "The restore could not run:\n" + ex.Message, "Restore",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _busy = false;
            SetBusyUi(restoring: false);
        }
    }

    private void SetBusyUi(bool restoring)
    {
        BtnRestore.IsEnabled = !restoring;
        BtnClose.Content = restoring ? "Cancel" : "Close";
        Prb.Visibility = restoring ? Visibility.Visible : Visibility.Collapsed;
        Prb.IsIndeterminate = restoring;
        if (restoring)
            Prb.Value = 50;
    }

    private void Warn(string message) =>
        MessageBox.Show(this, message, "Restore", MessageBoxButton.OK, MessageBoxImage.Warning);

    // ---------- close ----------

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            _cts?.Cancel();
            LblStatus.Text = "Cancelling — the current file finishes first...";
            return;
        }
        Close();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_busy)
            return;
        // Never yank a running restore — ask for cancellation instead.
        _cts?.Cancel();
        LblStatus.Text = "Cancelling — the current file finishes first...";
        e.Cancel = true;
    }
}
