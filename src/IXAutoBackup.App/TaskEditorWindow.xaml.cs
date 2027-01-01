using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using IXAutoBackup.App.Services;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.Scheduling;
using IXAutoBackup.Core.Util;
using Microsoft.Win32;

namespace IXAutoBackup.App;

public partial class TaskEditorWindow : Window
{
    private readonly BackupTask _task;

    private static readonly string[] SectionNames = { "General", "Files", "Schedule", "Archive", "Verify", "Remote" };

    public TaskEditorWindow(BackupTask task, bool isNew)
    {
        InitializeComponent();
        _task = task;
        Title = isNew ? "New backup task" : "Edit backup task";

        TxtName.Text = task.Name;
        BannerName.Text = string.IsNullOrWhiteSpace(task.Name) ? "New backup task" : task.Name;
        LoadGroups(task.Group);
        ChkEnabled.IsChecked = task.Enabled;
        ChkIncludeSubdirs.IsChecked = task.IncludeSubdirs;
        ChkSeparated.IsChecked = task.SeparatedBackups;
        ChkArchiveAttrs.IsChecked = task.UseArchiveAttributes;

        foreach (var source in task.Sources)
            LstSources.Items.Add(source);
        TxtDest.Text = task.Destination;

        foreach (var ext in ExtensionFilter.ParseEntries(task.IncludeExtensions))
            LstIncludeExt.Items.Add(ext);
        foreach (var ext in ExtensionFilter.ParseEntries(task.ExcludeExtensions))
            LstExcludeExt.Items.Add(ext);
        TxtMaxSpeed.Text = task.MaxSpeedKBps.ToString();

        CheckType(task.Type);
        CboSchedule.SelectedIndex = (int)task.Schedule.Mode;
        TxtInterval.Text = Math.Max(1,
            task.Schedule.Mode == ScheduleMode.EveryHours
                ? task.Schedule.IntervalHours
                : task.Schedule.IntervalMinutes).ToString();
        TxtDailyTime.Text = task.Schedule.DailyTime;
        ChkCompress.IsChecked = task.Compress;
        ChkEncrypt.IsChecked = task.Encrypt;
        PwPassword.Password = task.Password ?? "";
        ChkMirrorDelete.IsChecked = task.MirrorDelete;

        ChkVss.IsChecked = task.UseVss;
        CboVerify.SelectedIndex = Math.Clamp((int)task.Verify, 0, 3);
        CboReport.SelectedIndex = Math.Clamp((int)task.Report, 0, 3);
        LoadRemote(task.Remote);
        UpdateRemoteUi();

        UpdateTypeUi();
        UpdateScheduleUi();
        UpdateEncryptUi();
        UpdateFooter();
    }

    // ---------- nav ----------

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ShowSection(NavList.SelectedIndex < 0 ? 0 : NavList.SelectedIndex);
    }

    private void ShowSection(int index)
    {
        if (index < 0 || index >= SectionNames.Length) return;

        PnlGeneral.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        PnlFiles.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        PnlSchedule.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        PnlArchive.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        PnlVerify.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        PnlRemote.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;

        BannerSection.Text = SectionNames[index].ToUpperInvariant();
        UpdateFooter();
    }

    private void UpdateFooter()
    {
        FooterHint.Text = NavList.SelectedIndex switch
        {
            0 => "Name, group, type, filters, VSS and speed limit",
            1 => "What to back up, and where to",
            2 => "When the backup runs",
            3 => "Compression, encryption, mirror",
            4 => "Automatic verification and run reports",
            5 => "Upload each finished run to S3 or FTP",
            _ => ""
        };
    }

    private void GotoSection(int index)
    {
        if (NavList.SelectedIndex != index)
            NavList.SelectedIndex = index;
        else
            ShowSection(index);
    }

    // ---------- general ----------

    private void LoadGroups(string current)
    {
        var groups = AppServices.Tasks.Tasks
            .Select(t => t.Group?.Trim() ?? "")
            .Where(g => g.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
            .ToList();

        CboGroup.Items.Clear();
        CboGroup.Items.Add("(No group)");
        foreach (var g in groups)
            CboGroup.Items.Add(g);

        CboGroup.SelectedIndex = string.IsNullOrWhiteSpace(current) ? 0 : -1;
        CboGroup.Text = string.IsNullOrWhiteSpace(current) ? "" : current;
    }

    private void TxtName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (BannerName is null) return;
        var name = TxtName.Text.Trim();
        BannerName.Text = name.Length == 0 ? "New backup task" : name;
    }

    private void CheckType(BackupType type)
    {
        var radio = type switch
        {
            BackupType.Incremental => RdoIncremental,
            BackupType.Differential => RdoDifferential,
            BackupType.Mirror => RdoMirror,
            _ => RdoFull
        };
        radio.IsChecked = true;
    }

    private BackupType SelectedType =>
        RdoIncremental.IsChecked == true ? BackupType.Incremental :
        RdoDifferential.IsChecked == true ? BackupType.Differential :
        RdoMirror.IsChecked == true ? BackupType.Mirror :
        BackupType.Full;

    private ScheduleMode SelectedMode => (ScheduleMode)CboSchedule.SelectedIndex;

    private void TypeRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateTypeUi();
    }

    // ---------- UI state ----------

    private void UpdateTypeUi()
    {
        var mirror = SelectedType == BackupType.Mirror;
        PnlMirrorBox.Visibility = mirror ? Visibility.Visible : Visibility.Collapsed;
        ChkCompress.IsEnabled = !mirror;
        ChkEncrypt.IsEnabled = !mirror;
        // Mirror copies every file anyway, so archive bits carry no information
        // there. Every other type either selects by the bit (delta) or clears it
        // after the copy, so the option stays clickable.
        ChkArchiveAttrs.IsEnabled = !mirror;
        ChkArchiveAttrs.ToolTip = mirror
            ? "Mirror copies every file anyway, so archive attributes are not used."
            : "Counts a file as changed while its archive attribute is set, and clears the bit after a successful copy.";
        if (mirror)
        {
            ChkCompress.IsChecked = false;
            ChkEncrypt.IsChecked = false;
        }

        LblTypeHint.Text = SelectedType switch
        {
            BackupType.Full => "Copies every file on every run and resets the incremental baseline.",
            BackupType.Incremental => "Copies only files changed since the previous run of this task.",
            BackupType.Differential => "Copies only files changed since the last full backup — the first run creates that full backup.",
            BackupType.Mirror => "Keeps the destination folder identical to the source.",
            _ => ""
        };
        UpdateEncryptUi();
    }

    private void UpdateScheduleUi()
    {
        var mode = SelectedMode;
        PnlInterval.Visibility = mode is ScheduleMode.EveryMinutes or ScheduleMode.EveryHours
            ? Visibility.Visible : Visibility.Collapsed;
        LblIntervalUnit.Text = mode == ScheduleMode.EveryHours ? "hour(s)" : "minutes";
        PnlDaily.Visibility = mode == ScheduleMode.Daily ? Visibility.Visible : Visibility.Collapsed;
        PnlStartupHint.Visibility = mode == ScheduleMode.OnStartup ? Visibility.Visible : Visibility.Collapsed;
        PnlManualHint.Visibility = mode == ScheduleMode.Manual ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateEncryptUi()
    {
        var encrypt = ChkEncrypt.IsChecked == true;
        PnlPassword.Visibility = encrypt ? Visibility.Visible : Visibility.Collapsed;
        if (encrypt)
            ChkCompress.IsChecked = true;
        ChkCompress.IsEnabled = !encrypt && SelectedType != BackupType.Mirror;
    }

    private void CboSchedule_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateScheduleUi();
    }

    private void ChkEncrypt_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateEncryptUi();
    }

    // ---------- verify / remote ----------

    private void CboRemote_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateRemoteUi();
    }

    private void UpdateRemoteUi()
    {
        var kind = (RemoteKind)Math.Max(0, CboRemote.SelectedIndex);
        PnlS3.Visibility = kind == RemoteKind.S3 ? Visibility.Visible : Visibility.Collapsed;
        PnlFtp.Visibility = kind == RemoteKind.Ftp ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadRemote(RemoteConfig? remote)
    {
        var cfg = remote ?? new RemoteConfig();
        CboRemote.SelectedIndex = Math.Clamp((int)cfg.Kind, 0, 2);
        TxtS3Endpoint.Text = cfg.Endpoint;
        TxtS3Region.Text = string.IsNullOrWhiteSpace(cfg.Region) ? "us-east-1" : cfg.Region;
        TxtS3Bucket.Text = cfg.Bucket;
        TxtS3Prefix.Text = cfg.Prefix;
        TxtS3AccessKey.Text = cfg.AccessKey;
        PwS3SecretKey.Password = cfg.SecretKey ?? "";
        TxtFtpHost.Text = cfg.Endpoint;
        TxtFtpRoot.Text = cfg.Bucket;
        TxtFtpUser.Text = cfg.AccessKey;
        PwFtpPassword.Password = cfg.SecretKey ?? "";
        ChkFtpSsl.IsChecked = cfg.UseSsl;
    }

    // ---------- extension lists ----------

    private void ExtBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        if (ReferenceEquals(sender, TxtIncludeExt))
            AddExtensions(TxtIncludeExt, LstIncludeExt);
        else
            AddExtensions(TxtExcludeExt, LstExcludeExt);
    }

    private void BtnAddIncludeExt_Click(object sender, RoutedEventArgs e)
        => AddExtensions(TxtIncludeExt, LstIncludeExt);

    private void BtnAddExcludeExt_Click(object sender, RoutedEventArgs e)
        => AddExtensions(TxtExcludeExt, LstExcludeExt);

    private void BtnRemoveIncludeExt_Click(object sender, RoutedEventArgs e)
        => RemoveSelected(LstIncludeExt);

    private void BtnRemoveExcludeExt_Click(object sender, RoutedEventArgs e)
        => RemoveSelected(LstExcludeExt);

    /// <summary>Adds every normalized entry typed into the box (txt, .txt, *.txt, a;b c).</summary>
    private void AddExtensions(TextBox box, ListBox list)
    {
        foreach (var ext in ExtensionFilter.ParseEntries(box.Text))
        {
            if (!list.Items.Contains(ext))
                list.Items.Add(ext);
        }
        box.Clear();
        box.Focus();
    }

    private static void RemoveSelected(ListBox list)
    {
        while (list.SelectedIndex >= 0)
            list.Items.RemoveAt(list.SelectedIndex);
    }

    // ---------- folder pickers ----------

    private void BtnAddSource_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Add source folder" };
        if (dialog.ShowDialog(this) != true)
            return;
        if (!LstSources.Items.Contains(dialog.FolderName))
            LstSources.Items.Add(dialog.FolderName);
    }

    private void BtnRemoveSource_Click(object sender, RoutedEventArgs e)
    {
        if (LstSources.SelectedIndex >= 0)
            LstSources.Items.RemoveAt(LstSources.SelectedIndex);
    }

    private void BtnBrowseDest_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Choose destination folder" };
        if (!string.IsNullOrWhiteSpace(TxtDest.Text) && Directory.Exists(TxtDest.Text))
            dialog.InitialDirectory = TxtDest.Text;
        if (dialog.ShowDialog(this) == true)
            TxtDest.Text = dialog.FolderName;
    }

    // ---------- save ----------

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        // General
        var name = TxtName.Text.Trim();
        if (name.Length == 0)
        {
            Fail("Please enter a task name.");
            GotoSection(0);
            return;
        }

        var group = CboGroup.Text.Trim();
        if (group.Equals("(No group)", StringComparison.OrdinalIgnoreCase))
            group = "";

        var maxSpeedText = TxtMaxSpeed.Text.Trim();
        if (!int.TryParse(maxSpeedText, out var maxSpeed) || maxSpeed < 0 || maxSpeed > 10_000_000)
        {
            Fail("Please enter a copy speed limit in whole KB/s (0 = unlimited, max 10000000).");
            GotoSection(0);
            return;
        }

        // Files
        var sources = LstSources.Items.Cast<string>().ToList();
        if (sources.Count == 0)
        {
            Fail("Please add at least one source folder.");
            GotoSection(1);
            return;
        }
        var missing = sources.FirstOrDefault(s => !Directory.Exists(s));
        if (missing is not null)
        {
            Fail($"Source folder does not exist:\n{missing}");
            GotoSection(1);
            return;
        }

        var dest = TxtDest.Text.Trim();
        if (dest.Length == 0)
        {
            Fail("Please choose a destination folder.");
            GotoSection(1);
            return;
        }

        // Schedule
        if (SelectedMode is ScheduleMode.EveryMinutes or ScheduleMode.EveryHours)
        {
            if (!int.TryParse(TxtInterval.Text, out var interval) || interval < 1)
            {
                Fail("Please enter an interval of at least 1.");
                GotoSection(2);
                return;
            }
            if (SelectedMode == ScheduleMode.EveryMinutes)
                _task.Schedule.IntervalMinutes = interval;
            else
                _task.Schedule.IntervalHours = interval;
        }

        if (SelectedMode == ScheduleMode.Daily &&
            !ScheduleEvaluator.TryParseTime(TxtDailyTime.Text, out _))
        {
            Fail("Please enter a valid daily time in 24-hour format (e.g. 02:00).");
            GotoSection(2);
            return;
        }

        // Archive
        var encrypt = ChkEncrypt.IsChecked == true;
        if (encrypt && PwPassword.Password.Length < 4)
        {
            Fail("Please enter an encryption password of at least 4 characters.");
            GotoSection(3);
            return;
        }

        // Remote
        var remoteKind = (RemoteKind)Math.Max(0, CboRemote.SelectedIndex);
        if (remoteKind == RemoteKind.S3)
        {
            if (TxtS3Bucket.Text.Trim().Length == 0)
            {
                Fail("Please enter the S3 bucket name.");
                GotoSection(5);
                return;
            }
            if (TxtS3AccessKey.Text.Trim().Length == 0 || PwS3SecretKey.Password.Length == 0)
            {
                Fail("Please enter the S3 access key id and secret access key.");
                GotoSection(5);
                return;
            }
        }
        else if (remoteKind == RemoteKind.Ftp)
        {
            if (TxtFtpHost.Text.Trim().Length == 0)
            {
                Fail("Please enter the FTP server (host or host:port).");
                GotoSection(5);
                return;
            }
            if (TxtFtpRoot.Text.Trim().Length == 0)
            {
                Fail("Please enter the remote root folder for the FTP uploads.");
                GotoSection(5);
                return;
            }
            if (TxtFtpUser.Text.Trim().Length == 0)
            {
                Fail("Please enter the FTP user name.");
                GotoSection(5);
                return;
            }
        }

        _task.Name = name;
        _task.Group = group;
        _task.Enabled = ChkEnabled.IsChecked == true;
        _task.IncludeSubdirs = ChkIncludeSubdirs.IsChecked == true;
        _task.SeparatedBackups = ChkSeparated.IsChecked == true;
        _task.UseArchiveAttributes = ChkArchiveAttrs.IsChecked == true;
        _task.UseVss = ChkVss.IsChecked == true;
        _task.Verify = (VerifyMode)Math.Max(0, CboVerify.SelectedIndex);
        _task.Report = (ReportFormat)Math.Max(0, CboReport.SelectedIndex);
        _task.Remote = remoteKind switch
        {
            RemoteKind.S3 => new RemoteConfig
            {
                Kind = RemoteKind.S3,
                Endpoint = TxtS3Endpoint.Text.Trim(),
                Bucket = TxtS3Bucket.Text.Trim(),
                Prefix = TxtS3Prefix.Text.Trim(),
                AccessKey = TxtS3AccessKey.Text.Trim(),
                SecretKey = PwS3SecretKey.Password,
                Region = string.IsNullOrWhiteSpace(TxtS3Region.Text) ? "us-east-1" : TxtS3Region.Text.Trim()
            },
            RemoteKind.Ftp => new RemoteConfig
            {
                Kind = RemoteKind.Ftp,
                Endpoint = TxtFtpHost.Text.Trim(),
                Bucket = TxtFtpRoot.Text.Trim(),
                AccessKey = TxtFtpUser.Text.Trim(),
                SecretKey = PwFtpPassword.Password,
                UseSsl = ChkFtpSsl.IsChecked == true
            },
            _ => new RemoteConfig()
        };
        _task.IncludeExtensions = string.Join(";", LstIncludeExt.Items.Cast<string>());
        _task.ExcludeExtensions = string.Join(";", LstExcludeExt.Items.Cast<string>());
        _task.MaxSpeedKBps = maxSpeed;
        _task.Sources = sources;
        _task.Destination = dest;
        _task.Type = SelectedType;
        _task.Schedule.Mode = SelectedMode;
        _task.Schedule.DailyTime = TxtDailyTime.Text.Trim();
        _task.Compress = ChkCompress.IsChecked == true;
        _task.Encrypt = encrypt;
        _task.Password = encrypt ? PwPassword.Password : "";
        _task.MirrorDelete = ChkMirrorDelete.IsChecked == true;

        DialogResult = true;
    }

    private void Fail(string message)
    {
        MessageBox.Show(this, message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
