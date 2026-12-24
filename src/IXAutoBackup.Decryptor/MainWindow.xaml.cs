using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using IXAutoBackup.Core.Compression;
using IXAutoBackup.Core.Util;
using Microsoft.Win32;

namespace IXAutoBackup.Decryptor;

public partial class MainWindow : Window
{
    private static readonly Brush TextPrimaryBrush = Frozen(0x0B, 0x0B, 0x0C);
    private static readonly Brush ErrorBrush = Frozen(0xD3, 0x2F, 0x2F);
    private static readonly Brush SuccessBrush = Frozen(0x1B, 0x7A, 0x3E);

    private CancellationTokenSource? _cts;
    private bool _encrypted;
    private bool _busy;
    private bool _destAuto = true;
    private bool _closeWhenDone;

    public MainWindow()
    {
        InitializeComponent();
        TitleBar.Apply(this);
        SetStatus("Drop an .ixb or .zip backup here, or use Browse.");
        UpdateInputEnabled(); // password stays disabled until a file is chosen
    }

    // ---------- file / folder picking ----------

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select backup archive",
            Filter = "Backup archives (*.ixb;*.zip)|*.ixb;*.zip|Encrypted backups (*.ixb)|*.ixb|ZIP archives (*.zip)|*.zip",
        };
        if (dlg.ShowDialog(this) == true)
            SetArchive(dlg.FileName);
    }

    private void BtnBrowseDest_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose where to extract the files" };
        if (dlg.ShowDialog(this) == true)
        {
            TxtDest.Text = dlg.FolderName;
            _destAuto = false;
        }
    }

    private void SetArchive(string path)
    {
        try
        {
            _encrypted = ArchiveExtractor.IsEncrypted(path);
        }
        catch (Exception ex)
        {
            SetStatus($"Cannot read that file — {ex.Message}", isError: true);
            return;
        }

        if (ChkShow.IsChecked == true)
            ChkShow.IsChecked = false; // swap back to the password box before clearing
        Pwd.Clear();
        TxtPwdPlain.Clear();

        TxtArchive.Text = path;
        UpdateInputEnabled();

        if (_encrypted)
        {
            SetStatus("Encrypted archive — enter its password.");
            Log($"Opened {Path.GetFileName(path)} (encrypted .ixb)");
        }
        else
        {
            SetStatus("Plain ZIP archive — no password needed.");
            Log($"Opened {Path.GetFileName(path)} (ZIP, not encrypted)");
        }

        if (_destAuto || string.IsNullOrWhiteSpace(TxtDest.Text))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
            TxtDest.Text = Path.Combine(dir, Path.GetFileNameWithoutExtension(path) + "_extracted");
            _destAuto = true;
        }
    }

    // ---------- password reveal ----------

    private void ChkShow_Changed(object sender, RoutedEventArgs e)
    {
        if (ChkShow.IsChecked == true)
        {
            TxtPwdPlain.Text = Pwd.Password;
            Pwd.Visibility = Visibility.Collapsed;
            TxtPwdPlain.Visibility = Visibility.Visible;
        }
        else
        {
            Pwd.Password = TxtPwdPlain.Text;
            TxtPwdPlain.Visibility = Visibility.Collapsed;
            Pwd.Visibility = Visibility.Visible;
        }
    }

    private string CurrentPassword => ChkShow.IsChecked == true ? TxtPwdPlain.Text : Pwd.Password;

    // ---------- extraction ----------

    private async void BtnExtract_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var archive = TxtArchive.Text.Trim();
        var dest = TxtDest.Text.Trim();

        if (archive.Length == 0 || !File.Exists(archive))
        {
            SetStatus("Choose a backup archive first.", isError: true);
            return;
        }
        if (dest.Length == 0)
        {
            SetStatus("Choose where to extract the files.", isError: true);
            return;
        }

        string? password = null;
        if (_encrypted)
        {
            password = CurrentPassword;
            if (string.IsNullOrEmpty(password))
            {
                SetStatus("This archive is encrypted — enter its password.", isError: true);
                return;
            }
        }

        try
        {
            var destFull = Path.GetFullPath(dest);
            if (Directory.Exists(destFull) && Directory.EnumerateFileSystemEntries(destFull).Any())
            {
                SetStatus("The destination folder must be empty — pick a new or empty folder.", isError: true);
                return;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            SetStatus("The destination path is not valid.", isError: true);
            return;
        }

        _cts = new CancellationTokenSource();
        SetBusy(true);
        Bar.Value = 0;
        Log($"Extracting {Path.GetFileName(archive)} → {dest}");

        var progress = new Progress<ExtractProgress>(OnProgress);
        var keepZip = ChkKeepZip.IsChecked == true;

        try
        {
            var token = _cts.Token;
            var result = await Task.Run(() =>
                ArchiveExtractor.Extract(archive, dest, password, progress, token, keepZip));

            Bar.Value = 100;
            var size = PathUtil.FormatBytes(result.OutputBytes);
            SetStatus($"Done — {result.FileCount} files ({size}) extracted to {result.Destination}", success: true);
            Log($"Done: {result.FileCount} files, {size} → {result.Destination}");
            if (result.KeptZipPath is { } kept)
                Log($"Decrypted ZIP kept: {kept}");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Cancelled — partial files were removed.", isError: true);
            Log("Cancelled.");
        }
        catch (CryptographicException)
        {
            SetStatus("Wrong password — or the archive is damaged.", isError: true);
            Log("Failed: wrong password or damaged archive.");
        }
        catch (InvalidDataException ex)
        {
            SetStatus(_encrypted ? "Wrong password — or the archive is damaged." : ex.Message, isError: true);
            Log($"Failed: {ex.Message}");
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, isError: true);
            Log($"Failed: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
            _cts?.Dispose();
            _cts = null;
            if (_closeWhenDone) Close();
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not { IsCancellationRequested: false }) return;
        _cts.Cancel();
        BtnCancel.IsEnabled = false;
        SetStatus("Cancelling…", isError: true);
        Log("Cancelling…");
    }

    private void OnProgress(ExtractProgress p)
    {
        var pct = p.Total > 0 ? Math.Min(100, p.Done * 100 / p.Total) : 0;
        Bar.Value = pct;
        TxtStatus.Foreground = TextPrimaryBrush;

        if (p.Phase == "Decrypting")
        {
            TxtStatus.Text = pct < 100
                ? $"Decrypting… {pct}%  ({PathUtil.FormatBytes(p.Done)} of {PathUtil.FormatBytes(p.Total)})"
                : "Decrypting… finishing up";
        }
        else
        {
            TxtStatus.Text = p.Detail.Length > 0
                ? $"Extracting… {p.Done} of {p.Total} files  —  {p.Detail}"
                : $"Extracting… {p.Done} of {p.Total} files";
        }
    }

    // ---------- drag & drop, website, closing ----------

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (_busy) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        var file = files[0];
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext is ".ixb" or ".zip")
        {
            SetArchive(file);
        }
        else
        {
            SetStatus("Only .ixb and .zip backup archives can be opened.", isError: true);
        }
    }

    private void Website_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://ixsystems.in") { UseShellExecute = true });
        }
        catch
        {
            // browser missing — nothing to do
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_busy && _cts is { IsCancellationRequested: false })
        {
            // Cancel first and close cleanly when the extraction unwinds (temp/partial files removed).
            e.Cancel = true;
            _closeWhenDone = true;
            _cts.Cancel();
            BtnCancel.IsEnabled = false;
            SetStatus("Cancelling…", isError: true);
            Log("Window closed — cancelling…");
            return;
        }
        base.OnClosing(e);
    }

    // ---------- helpers ----------

    private void SetBusy(bool busy)
    {
        _busy = busy;
        BtnExtract.IsEnabled = !busy;
        BtnCancel.IsEnabled = busy;
        TxtHint.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        UpdateInputEnabled();
    }

    private void UpdateInputEnabled()
    {
        var unlocked = !_busy;
        BtnBrowse.IsEnabled = unlocked;
        BtnBrowseDest.IsEnabled = unlocked;
        TxtDest.IsEnabled = unlocked;
        ChkKeepZip.IsEnabled = unlocked;

        var passwordEnabled = unlocked && _encrypted;
        Pwd.IsEnabled = passwordEnabled;
        TxtPwdPlain.IsEnabled = passwordEnabled;
        ChkShow.IsEnabled = passwordEnabled;
    }

    private void SetStatus(string text, bool isError = false, bool success = false)
    {
        TxtStatus.Text = text;
        TxtStatus.Foreground = isError ? ErrorBrush : success ? SuccessBrush : TextPrimaryBrush;
    }

    private void Log(string message)
    {
        TxtLog.AppendText($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
        TxtLog.ScrollToEnd();
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
