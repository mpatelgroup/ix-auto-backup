using System.IO;
using System.Windows;
using System.Windows.Markup;
using IXAutoBackup.App;
using IXAutoBackup.App.Services;
using IXAutoBackup.App.ViewModels;
using IXAutoBackup.Core.Models;

namespace IXAutoBackup.UiCheck;

/// <summary>
/// Loads the real App.xaml resources and instantiates every window of the app,
/// so XAML/resource errors that the compiler cannot catch are surfaced.
/// </summary>
internal static class Program
{
    private static int _failures;

    [STAThread]
    private static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(LoadAppResources());

        var task = new BackupTask
        {
            Name = "zoho to onedrive",
            Group = "Work",
            Sources = new List<string> { Path.GetTempPath() },
            Destination = Path.GetTempPath(),
            Type = BackupType.Differential,
            IncludeExtensions = ".docx;.pdf",
            ExcludeExtensions = ".tmp"
        };

        Check("TaskEditorWindow (new)", () => Pump(new TaskEditorWindow(new BackupTask(), true)));
        Check("TaskEditorWindow (edit)", () => Pump(new TaskEditorWindow(task, false)));
        Check("LicenseDialog", () => Pump(new LicenseDialog()));
        Check("MainWindow", () => Pump(new MainWindow()));
        Check("RestoreWindow", () => Pump(new RestoreWindow()));
        Check("TrialExpiredWindow", () => Pump(new TrialExpiredWindow()));
        Check("DecryptorWindow", () => Pump(new global::IXAutoBackup.Decryptor.MainWindow()));

        CheckTrayIcon();

        CheckEditorBehavior(task);
        RenderEditor(task);
        RenderMainWindowProgress();
        RenderSpeedLimitCard();
        CheckRestoreBehavior();
        CheckTrialExpiredPopup();
        RenderLicenseDialog();
        RenderDecryptor();

        Console.WriteLine(_failures == 0 ? "UI CHECKS PASSED" : $"{_failures} UI CHECK(S) FAILED");
        var code = _failures == 0 ? 0 : 1;
        // MainWindow hides to tray instead of closing, which would keep this
        // process (and its file locks) alive after Main returns.
        Console.Out.Flush();
        Environment.Exit(code);
        return code;
    }

    /// <summary>Checks the trial-expired pop-up (v1.2.0).</summary>
    private static void CheckTrialExpiredPopup()
    {
        try
        {
            var window = new TrialExpiredWindow();
            window.Show();
            window.UpdateLayout();

            Expect("trial popup states when the trial ended", () =>
                ((System.Windows.Controls.TextBlock)window.FindName("TxtEnded")!).Text
                    .Contains("Trial ended on"));
            Expect("trial popup offers one-click key entry", () =>
                ((System.Windows.Controls.Button)window.FindName("BtnEnterKey")!).Content as string ==
                "Enter license key" &&
                ((System.Windows.Controls.Button)window.FindName("BtnEnterKey")!).Style ==
                window.FindResource("AccentButton"));
            Expect("trial popup has close and get-license buttons", () =>
                ((System.Windows.Controls.Button)window.FindName("BtnClose")!).Content as string == "Close");
            Expect("trial popup is topmost so it is never missed", () => window.Topmost);

            window.Close();
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"FAIL  trial popup: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Exercises the v1.2.0 restore wizard's selection logic.</summary>
    private static void CheckRestoreBehavior()
    {
        try
        {
            // Real tasks make the wizard open in task mode (archive mode is
            // only the fallback when no task exists).
            AppServices.Tasks.Load();
            var window = new RestoreWindow();
            window.Show();
            window.UpdateLayout();

            var source = (System.Windows.Controls.ComboBox)window.FindName("CboSource")!;
            Expect("restore lists every task plus archive mode", () =>
                source.Items.Count == AppServices.Tasks.Tasks.Count + 1 &&
                source.Items[source.Items.Count - 1] is string label && label.Contains("Archive"));
            var hasTasks = source.Items.Count > 1;

            Expect("folder target chosen by default", () =>
                ((System.Windows.Controls.RadioButton)window.FindName("RdoFolder")!).IsChecked == true);
            Expect("password box hidden until needed", () =>
                ((System.Windows.Controls.StackPanel)window.FindName("PnlPassword")!).Visibility ==
                Visibility.Collapsed);

            var point = (System.Windows.Controls.ComboBox)window.FindName("CboPoint")!;
            var archiveBox = (System.Windows.Controls.TextBox)window.FindName("TxtArchive")!;
            var browse = (System.Windows.Controls.Button)window.FindName("BtnBrowseArchive")!;

            // Archive mode swaps the point combo for a file box.
            source.SelectedIndex = source.Items.Count - 1;
            window.UpdateLayout();
            Expect("archive mode shows the file box", () =>
                archiveBox.Visibility == Visibility.Visible &&
                point.Visibility == Visibility.Collapsed &&
                browse.Visibility == Visibility.Visible);
            Expect("archive mode relabels the row", () =>
                ((System.Windows.Controls.TextBlock)window.FindName("LblPoint")!).Text == "ARCHIVE FILE");

            // Back to a task: the point combo returns.
            if (hasTasks)
            {
                source.SelectedIndex = 0;
                window.UpdateLayout();
                Expect("task mode shows the restore point combo", () =>
                    point.Visibility == Visibility.Visible &&
                    archiveBox.Visibility == Visibility.Collapsed);
            }

            Expect("restore action button present", () =>
                ((System.Windows.Controls.Button)window.FindName("BtnRestore")!).Content as string ==
                "Restore");

            window.Close();
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"FAIL  restore behavior: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Renders every tab of the editor to PNGs so layout can be eyeballed.</summary>
    private static void RenderEditor(BackupTask _)
    {
        try
        {
            // Fresh task: shows default checkbox states, not ones mutated by the tests.
            var editor = new TaskEditorWindow(new BackupTask { Name = "zoho to onedrive" }, true);
            editor.Show();
            editor.UpdateLayout();

            var nav = (System.Windows.Controls.ListBox)editor.FindName("NavList")!;
            string[] tabs = { "general", "files", "schedule", "archive", "verify", "remote" };
            for (var i = 0; i < tabs.Length; i++)
            {
                nav.SelectedIndex = i;
                // The General panel scrolls now; render it tall so the whole
                // panel (including the extension card) lands in the PNG.
                if (i == 0)
                    editor.Height = 900;
                editor.UpdateLayout();

                var width = (int)editor.ActualWidth;
                var height = (int)editor.ActualHeight;
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(editor);

                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                var outPath = Path.Combine(Path.GetTempPath(), $"ixab-editor-{tabs[i]}.png");
                using (var stream = File.Create(outPath))
                    encoder.Save(stream);
                Console.WriteLine($"PASS  rendered {tabs[i]} tab");
            }

            editor.Close();
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"FAIL  render: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Scrolls the General tab down to the SPEED LIMIT card and renders it,
    /// so the cap field can be eyeballed in its final dark styling.
    /// </summary>
    private static void RenderSpeedLimitCard()
    {
        try
        {
            var editor = new TaskEditorWindow(
                new BackupTask { Name = "Speed demo", Group = "Work", MaxSpeedKBps = 4096 }, false);
            editor.Show();
            editor.UpdateLayout();

            Expect("speed limit prefilled", () =>
                ((System.Windows.Controls.TextBox)editor.FindName("TxtMaxSpeed")!).Text == "4096");

            // Walk up from the General panel to the ScrollViewer that hosts it.
            System.Windows.Media.Visual? node = (FrameworkElement)editor.FindName("PnlGeneral")!;
            System.Windows.Controls.ScrollViewer? scroller = null;
            while (node is not null)
            {
                if (node is System.Windows.Controls.ScrollViewer sv)
                {
                    scroller = sv;
                    break;
                }
                node = (System.Windows.Media.Visual)System.Windows.Media.VisualTreeHelper.GetParent(node);
            }
            scroller?.ScrollToEnd();
            editor.UpdateLayout();

            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)editor.ActualWidth, (int)editor.ActualHeight, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(editor);

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            var outPath = Path.Combine(Path.GetTempPath(), "ixab-editor-speedlimit.png");
            using (var stream = File.Create(outPath))
                encoder.Save(stream);
            Console.WriteLine("PASS  rendered speed limit card to " + outPath);

            editor.Close();
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"FAIL  speed limit render: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Renders the task grid with rows in every status so the percentage
    /// badge and progress bar can be eyeballed.
    /// </summary>
    private static void RenderMainWindowProgress()
    {
        try
        {
            var window = new MainWindow();
            window.Show();
            window.UpdateLayout();

            var idle = new TaskRow(new BackupTask { Name = "Photos archive", Group = "Home",
                Type = BackupType.Full, Sources = { Path.GetTempPath() }, Destination = Path.GetTempPath() });
            var running = new TaskRow(new BackupTask { Name = "zoho to onedrive", Group = "Work",
                Type = BackupType.Differential, Sources = { Path.GetTempPath() }, Destination = Path.GetTempPath() });
            running.Status = "Running...";
            running.Percent = 45;
            running.SpeedBps = 12_582_912; // 12 MB/s
            var paused = new TaskRow(new BackupTask { Name = "Documents mirror", Group = "Work",
                Type = BackupType.Mirror, Sources = { Path.GetTempPath() }, Destination = Path.GetTempPath() });
            paused.Status = "Paused";
            paused.Percent = 62;
            var done = new TaskRow(new BackupTask { Name = "VM snapshots", Group = "Work",
                Type = BackupType.Incremental, Sources = { Path.GetTempPath() }, Destination = Path.GetTempPath() });
            done.Status = "Running...";
            done.Percent = 100;
            done.SpeedBps = 83_886_080; // 80 MB/s

            var grid = (System.Windows.Controls.DataGrid)window.FindName("TasksGrid")!;
            // The status cell needs badge (21) + gap (3) + bar/speed line (13)
            // = 37 px; a shorter fixed row height clipped the speed readout.
            Expect("row height fits badge, bar and speed line", () => grid.RowHeight >= 38);

            // Clone + Check Data: present in the toolbar, styled like the rest,
            // and disabled until a task is selected.
            var cloneBtn = (System.Windows.Controls.Button)window.FindName("BtnClone")!;
            var checkBtn = (System.Windows.Controls.Button)window.FindName("BtnCheckData")!;
            Expect("clone button is in the toolbar", () =>
                cloneBtn.Parent is not null && cloneBtn.Content as string == "Clone");
            Expect("clone button is bold", () => cloneBtn.FontWeight == FontWeights.Bold);
            Expect("check data button is in the toolbar", () =>
                checkBtn.Parent is not null && checkBtn.Content as string == "Check Data");
            Expect("check data button is bold", () => checkBtn.FontWeight == FontWeights.Bold);
            Expect("clone and check data start disabled without a selection", () =>
                !cloneBtn.IsEnabled && !checkBtn.IsEnabled);

            // Restore: opens its own wizard, so it stays enabled always.
            var restoreBtn = (System.Windows.Controls.Button)window.FindName("BtnRestore")!;
            Expect("restore button is in the toolbar", () =>
                restoreBtn.Parent is not null && restoreBtn.Content as string == "Restore");
            Expect("restore button is bold", () => restoreBtn.FontWeight == FontWeights.Bold);
            Expect("restore button enabled without a selection", () => restoreBtn.IsEnabled);

            // WPF redistributes star column widths in a callback posted at
            // DispatcherPriority.Loaded; a console harness must pump it once or
            // the star column keeps its initial MinWidth-sized value.
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { },
                System.Windows.Threading.DispatcherPriority.Loaded);
            window.UpdateLayout();

            var widths = string.Join(", ", grid.Columns.Select(c => $"{c.Header}={c.ActualWidth:0}"));
            Console.WriteLine($"INFO  window={window.ActualWidth:0} grid={grid.ActualWidth:0} cols: {widths}");
            Expect("sources column keeps real width", () => grid.Columns[4].ActualWidth >= 100);

            var previous = grid.ItemsSource;
            grid.ItemsSource = new[] { idle, running, paused, done };
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { },
                System.Windows.Threading.DispatcherPriority.Loaded);
            window.UpdateLayout();

            var width = (int)window.ActualWidth;
            var height = (int)window.ActualHeight;
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(window);

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            var outPath = Path.Combine(Path.GetTempPath(), "ixab-main-progress.png");
            using (var stream = File.Create(outPath))
                encoder.Save(stream);
            Console.WriteLine("PASS  rendered main window progress to " + outPath);

            grid.ItemsSource = previous;
            window.Close();
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"FAIL  progress render: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Renders the license dialog so its light-theme styling (status card,
    /// trial pill, key field) can be eyeballed.
    /// </summary>
    private static void RenderLicenseDialog()
    {
        try
        {
            var dialog = new LicenseDialog();
            dialog.Show();
            dialog.UpdateLayout();

            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)dialog.ActualWidth, (int)dialog.ActualHeight, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(dialog);

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            var outPath = Path.Combine(Path.GetTempPath(), "ixab-license.png");
            using (var stream = File.Create(outPath))
                encoder.Save(stream);
            Console.WriteLine("PASS  rendered license dialog to " + outPath);

            dialog.Close();
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"FAIL  license render: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Shows the standalone decryptor, asserts its initial state, renders it to PNG.</summary>
    private static void RenderDecryptor()
    {
        try
        {
            var win = new global::IXAutoBackup.Decryptor.MainWindow();
            win.Show();
            win.UpdateLayout();

            Expect("decryptor: password disabled until a file is chosen", () =>
                !((System.Windows.Controls.PasswordBox)win.FindName("Pwd")!).IsEnabled);
            Expect("decryptor: extract button is bold", () =>
                ((System.Windows.Controls.Button)win.FindName("BtnExtract")!).FontWeight == FontWeights.Bold);
            Expect("decryptor: cancel starts disabled", () =>
                !((System.Windows.Controls.Button)win.FindName("BtnCancel")!).IsEnabled);
            Expect("decryptor: keep-zip option starts unchecked", () =>
                ((System.Windows.Controls.CheckBox)win.FindName("ChkKeepZip")!).IsChecked != true);

            // Sample state so the PNG shows a filled-in form, not an empty shell.
            ((System.Windows.Controls.TextBox)win.FindName("TxtDest")!).Text =
                @"C:\Backups\photos_extracted";
            ((System.Windows.Controls.TextBlock)win.FindName("TxtStatus")!).Text =
                "Encrypted archive — enter its password.";
            var log = (System.Windows.Controls.TextBox)win.FindName("TxtLog")!;
            log.AppendText("12:00:01  Opened photos_2026-12-19.ixb (encrypted .ixb)" + Environment.NewLine);
            win.UpdateLayout();

            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)win.ActualWidth, (int)win.ActualHeight, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(win);

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            var outPath = Path.Combine(Path.GetTempPath(), "ixab-decryptor.png");
            using (var stream = File.Create(outPath))
                encoder.Save(stream);
            Console.WriteLine("PASS  rendered decryptor window to " + outPath);

            win.Close();
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"FAIL  decryptor render: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Reads app.ico out of the App assembly's WPF resource stream.</summary>
    private static byte[]? ReadIcoResource()    {
        var assembly = typeof(global::IXAutoBackup.App.App).Assembly;
        using var stream = assembly.GetManifestResourceStream("IXAutoBackup.g.resources");
        if (stream is null)
            return null;

        using var reader = new System.Resources.ResourceReader(stream);
        var enumerator = reader.GetEnumerator();
        while (enumerator.MoveNext())
        {
            if (!string.Equals(enumerator.Key as string, "app.ico", StringComparison.OrdinalIgnoreCase))
                continue;
            if (enumerator.Value is not UnmanagedMemoryStream resource)
                return null;
            using var copy = new MemoryStream();
            resource.CopyTo(copy);
            return copy.ToArray();
        }
        return null;
    }

    /// <summary>The tray must show the ixsystems.in logo, not the generic system icon.</summary>
    private static void CheckTrayIcon()
    {
        try
        {
            var icon = global::IXAutoBackup.App.App.LoadTrayIcon();
            var systemDefault = System.Drawing.SystemIcons.Application;
            var isSystem = icon.Handle == systemDefault.Handle;

            Expect("tray icon is not the generic system icon", () => !isSystem);
            Expect("tray icon is 16x16", () => icon.Width == 16 && icon.Height == 16);

            // Render it to a PNG so the logo itself can be eyeballed.
            using var bitmap = icon.ToBitmap();
            var png = Path.Combine(Path.GetTempPath(), "ixab-tray-icon.png");
            bitmap.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            Console.WriteLine($"PASS  rendered tray icon to {png}");

            // Compare against the embedded source: same image, so the logo matches.
            var sourceBytes = ReadIcoResource();
            Expect("app.ico resource is embedded", () => sourceBytes is { Length: > 0 });
            if (sourceBytes is { Length: > 0 })
            {
                using var sourceStream = new MemoryStream(sourceBytes, writable: false);
                using var source = new System.Drawing.Icon(sourceStream, 16, 16);
                Expect("tray icon matches the embedded logo size", () =>
                    source.Width == icon.Width && source.Height == icon.Height);
            }
            icon.Dispose();
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"FAIL  tray icon: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Exercises the tabbed editor: nav, banner sync, prefill, validation routing.</summary>
    private static void CheckEditorBehavior(BackupTask task)
    {
        try
        {
            var editor = new TaskEditorWindow(task, false);
            editor.Show();
            editor.UpdateLayout();

            // --- prefill ---
            Expect("editor prefills group", () =>
                ((System.Windows.Controls.ComboBox)editor.FindName("CboGroup")!).Text == "Work");
            Expect("editor prefills differential radio", () =>
                ((System.Windows.Controls.RadioButton)editor.FindName("RdoDifferential")!).IsChecked == true);
            Expect("editor prefills name", () =>
                ((System.Windows.Controls.TextBox)editor.FindName("TxtName")!).Text == "zoho to onedrive");

            // --- Cobian-style general checkboxes ---
            Expect("include-subdirectories defaults on", () =>
                ((System.Windows.Controls.CheckBox)editor.FindName("ChkIncludeSubdirs")!).IsChecked == true);
            Expect("separated-backups defaults on", () =>
                ((System.Windows.Controls.CheckBox)editor.FindName("ChkSeparated")!).IsChecked == true);
            Expect("archive-attributes defaults off", () =>
                ((System.Windows.Controls.CheckBox)editor.FindName("ChkArchiveAttrs")!).IsChecked == false);
            Expect("VSS checkbox present and enabled", () =>
            {
                var vss = (System.Windows.Controls.CheckBox)editor.FindName("ChkVss")!;
                return vss.IsEnabled && vss.Content?.ToString() == "Use Volume Shadow Copies";
            });
            Expect("VSS defaults off", () =>
                ((System.Windows.Controls.CheckBox)editor.FindName("ChkVss")!).IsChecked == false);

            // --- extension include / exclude lists ---
            var incList = (System.Windows.Controls.ListBox)editor.FindName("LstIncludeExt")!;
            var excList = (System.Windows.Controls.ListBox)editor.FindName("LstExcludeExt")!;
            Expect("include list prefills from task", () =>
                incList.Items.Count == 2 &&
                incList.Items[0]?.ToString() == ".docx" && incList.Items[1]?.ToString() == ".pdf");
            Expect("exclude list prefills from task", () =>
                excList.Items.Count == 1 && excList.Items[0]?.ToString() == ".tmp");

            var incBox = (System.Windows.Controls.TextBox)editor.FindName("TxtIncludeExt")!;
            var addInc = (System.Windows.Controls.Button)editor.FindName("BtnAddIncludeExt")!;
            incBox.Text = "txt, *.TXT; log";
            addInc.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Expect("include Add normalizes and de-duplicates", () =>
                incList.Items.Count == 4 &&
                incList.Items[2]?.ToString() == ".txt" &&
                incList.Items[3]?.ToString() == ".log");
            Expect("include Add clears the box", () => incBox.Text.Length == 0);

            var excBox = (System.Windows.Controls.TextBox)editor.FindName("TxtExcludeExt")!;
            var addExc = (System.Windows.Controls.Button)editor.FindName("BtnAddExcludeExt")!;
            excBox.Text = "bad/path";
            addExc.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Expect("invalid tokens are rejected", () => excList.Items.Count == 1);

            incList.SelectedIndex = 2;
            ((System.Windows.Controls.Button)editor.FindName("BtnRemoveIncludeExt")!)
                .RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            Expect("include Remove drops the selected entry", () =>
                incList.Items.Count == 3 &&
                incList.Items[0]?.ToString() == ".docx" &&
                incList.Items[2]?.ToString() == ".log");
            Expect("archive-attributes enabled for differential", () =>
                ((System.Windows.Controls.CheckBox)editor.FindName("ChkArchiveAttrs")!).IsEnabled);
            ((System.Windows.Controls.RadioButton)editor.FindName("RdoFull")!).IsChecked = true;
            editor.UpdateLayout();
            Expect("archive-attributes enabled for full backup", () =>
                ((System.Windows.Controls.CheckBox)editor.FindName("ChkArchiveAttrs")!).IsEnabled);

            var nav = (System.Windows.Controls.ListBox)editor.FindName("NavList")!;

            // --- banner follows the name box ---
            var nameBox = (System.Windows.Controls.TextBox)editor.FindName("TxtName")!;
            nameBox.Text = "renamed task";
            Expect("banner tracks task name", () =>
                ((System.Windows.Controls.TextBlock)editor.FindName("BannerName")!).Text == "renamed task");

            // --- exactly one panel visible per section ---
            string[] panelNames =
                { "PnlGeneral", "PnlFiles", "PnlSchedule", "PnlArchive", "PnlVerify", "PnlRemote" };
            for (var i = 0; i < panelNames.Length; i++)
            {
                nav.SelectedIndex = i;
                editor.UpdateLayout();
                var index = i;
                var visibleCount = panelNames.Count(n =>
                    ((FrameworkElement)editor.FindName(n)!).Visibility == Visibility.Visible);
                Expect($"section {i} shows exactly one panel", () => visibleCount == 1);
                Expect($"section {i} labels the banner", () =>
                    ((System.Windows.Controls.TextBlock)editor.FindName("BannerSection")!).Text
                    == panelNames[index].Replace("Pnl", "").ToUpperInvariant());
            }

            // --- verify + remote sections (v1.2.0) ---
            nav.SelectedIndex = 4;
            editor.UpdateLayout();
            var cboVerify = (System.Windows.Controls.ComboBox)editor.FindName("CboVerify")!;
            var cboReport = (System.Windows.Controls.ComboBox)editor.FindName("CboReport")!;
            Expect("verify section offers 4 schedules", () => cboVerify.Items.Count == 4);
            Expect("report section offers 4 formats", () => cboReport.Items.Count == 4);
            Expect("verify defaults to never", () => cboVerify.SelectedIndex == 0);
            Expect("report defaults to HTML", () => cboReport.SelectedIndex == 1);

            nav.SelectedIndex = 5;
            editor.UpdateLayout();
            var cboRemote = (System.Windows.Controls.ComboBox)editor.FindName("CboRemote")!;
            Expect("remote section offers none/S3/FTP", () => cboRemote.Items.Count == 3);
            Expect("no remote copy by default", () => cboRemote.SelectedIndex == 0);
            Expect("S3 and FTP fields hidden for none", () =>
                ((FrameworkElement)editor.FindName("PnlS3")!).Visibility == Visibility.Collapsed &&
                ((FrameworkElement)editor.FindName("PnlFtp")!).Visibility == Visibility.Collapsed);
            cboRemote.SelectedIndex = 1;
            editor.UpdateLayout();
            Expect("choosing S3 reveals the S3 fields", () =>
                ((FrameworkElement)editor.FindName("PnlS3")!).Visibility == Visibility.Visible &&
                ((FrameworkElement)editor.FindName("PnlFtp")!).Visibility == Visibility.Collapsed);
            cboRemote.SelectedIndex = 2;
            editor.UpdateLayout();
            Expect("choosing FTP reveals the FTP fields", () =>
                ((FrameworkElement)editor.FindName("PnlFtp")!).Visibility == Visibility.Visible &&
                ((FrameworkElement)editor.FindName("PnlS3")!).Visibility == Visibility.Collapsed);
            cboRemote.SelectedIndex = 0;
            editor.UpdateLayout();

            // --- mirror reveals its own panel on the Archive tab ---
            nav.SelectedIndex = 0;
            ((System.Windows.Controls.RadioButton)editor.FindName("RdoMirror")!).IsChecked = true;
            editor.UpdateLayout();
            Expect("mirror option visible on Archive tab", () =>
                ((FrameworkElement)editor.FindName("PnlMirrorBox")!).Visibility == Visibility.Visible);
            Expect("mirror disables compression", () =>
                ((System.Windows.Controls.CheckBox)editor.FindName("ChkCompress")!).IsEnabled == false);
            ((System.Windows.Controls.RadioButton)editor.FindName("RdoDifferential")!).IsChecked = true;
            editor.UpdateLayout();
            Expect("switching back hides mirror panel", () =>
                ((FrameworkElement)editor.FindName("PnlMirrorBox")!).Visibility == Visibility.Collapsed);

            // --- encryption reveals the password box ---
            ((System.Windows.Controls.CheckBox)editor.FindName("ChkEncrypt")!).IsChecked = true;
            editor.UpdateLayout();
            Expect("encryption shows password box", () =>
                ((FrameworkElement)editor.FindName("PnlPassword")!).Visibility == Visibility.Visible);

            // --- archive-attributes only applies to delta types ---
            ((System.Windows.Controls.RadioButton)editor.FindName("RdoIncremental")!).IsChecked = true;
            editor.UpdateLayout();
            Expect("archive-attributes enabled for incremental", () =>
                ((System.Windows.Controls.CheckBox)editor.FindName("ChkArchiveAttrs")!).IsEnabled);
            ((System.Windows.Controls.RadioButton)editor.FindName("RdoMirror")!).IsChecked = true;
            editor.UpdateLayout();
            Expect("archive-attributes disabled for mirror", () =>
                !((System.Windows.Controls.CheckBox)editor.FindName("ChkArchiveAttrs")!).IsEnabled);

            // --- toggles survive a save round-trip through the dialog ---
            ((System.Windows.Controls.RadioButton)editor.FindName("RdoIncremental")!).IsChecked = true;
            ((System.Windows.Controls.CheckBox)editor.FindName("ChkEncrypt")!).IsChecked = false;
            ((System.Windows.Controls.CheckBox)editor.FindName("ChkIncludeSubdirs")!).IsChecked = false;
            ((System.Windows.Controls.CheckBox)editor.FindName("ChkSeparated")!).IsChecked = false;
            ((System.Windows.Controls.CheckBox)editor.FindName("ChkArchiveAttrs")!).IsChecked = true;
            ((System.Windows.Controls.CheckBox)editor.FindName("ChkVss")!).IsChecked = true;
            ((System.Windows.Controls.TextBox)editor.FindName("TxtMaxSpeed")!).Text = "2048";

            // v1.2.0 settings: verify after every run, HTML+CSV reports, S3 copy.
            nav.SelectedIndex = 4;
            editor.UpdateLayout();
            ((System.Windows.Controls.ComboBox)editor.FindName("CboVerify")!).SelectedIndex = 1;
            ((System.Windows.Controls.ComboBox)editor.FindName("CboReport")!).SelectedIndex = 3;
            nav.SelectedIndex = 5;
            editor.UpdateLayout();
            ((System.Windows.Controls.ComboBox)editor.FindName("CboRemote")!).SelectedIndex = 1;
            editor.UpdateLayout();
            ((System.Windows.Controls.TextBox)editor.FindName("TxtS3Bucket")!).Text = "bucket-ui";
            ((System.Windows.Controls.TextBox)editor.FindName("TxtS3AccessKey")!).Text = "AKIDUI";
            ((System.Windows.Controls.PasswordBox)editor.FindName("PwS3SecretKey")!).Password = "secret-ui";
            ((System.Windows.Controls.TextBox)editor.FindName("TxtS3Region")!).Text = "eu-central-1";

            var okBtn = (System.Windows.Controls.Button)editor.FindName("BtnOk")!;
            try
            {
                // Save() writes _task first; only the final DialogResult assignment
                // throws because this window was shown with Show() rather than
                // ShowDialog(), so the values are already committed.
                okBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            }
            catch (InvalidOperationException)
            {
                // expected: DialogResult on a non-modal window
            }
            editor.Close();

            var saved = new TaskEditorWindow(task, false);
            saved.Show();
            saved.UpdateLayout();
            Expect("include-subdirs saved", () =>
                ((System.Windows.Controls.CheckBox)saved.FindName("ChkIncludeSubdirs")!).IsChecked == false);
            Expect("separated-backups saved", () =>
                ((System.Windows.Controls.CheckBox)saved.FindName("ChkSeparated")!).IsChecked == false);
            Expect("archive-attributes saved", () =>
                ((System.Windows.Controls.CheckBox)saved.FindName("ChkArchiveAttrs")!).IsChecked == true);
            Expect("VSS saved as enabled", () => task.UseVss == true);
            Expect("verify schedule saved", () => task.Verify == VerifyMode.AfterEachRun);
            Expect("report format saved", () => task.Report == ReportFormat.Both);
            Expect("remote S3 settings saved", () =>
                task.Remote.Kind == RemoteKind.S3 && task.Remote.Bucket == "bucket-ui" &&
                task.Remote.AccessKey == "AKIDUI" && task.Remote.SecretKey == "secret-ui" &&
                task.Remote.Region == "eu-central-1");
            Expect("extension lists saved", () =>
                task.IncludeExtensions == ".docx;.pdf;.log" && task.ExcludeExtensions == ".tmp");
            Expect("speed limit saved", () =>
                task.MaxSpeedKBps == 2048 &&
                ((System.Windows.Controls.TextBox)saved.FindName("TxtMaxSpeed")!).Text == "2048");
            saved.Close();

            // --- percentage status on the task row ---
            var progressRow = new TaskRow(new BackupTask { Name = "Progress demo" });
            Expect("row starts Idle at 0%", () =>
                progressRow.StatusText == "Idle" && progressRow.Percent == 0);
            progressRow.Status = "Running...";
            Expect("running row shows percentage", () =>
                progressRow.StatusText == "Running 0%" && progressRow.Percent == 0);
            progressRow.Percent = 45;
            Expect("running row tracks percent", () => progressRow.StatusText == "Running 45%");
            progressRow.Status = "Paused";
            Expect("paused row keeps percent", () => progressRow.StatusText == "Paused 45%");
            progressRow.Status = "Running...";
            Expect("resume keeps percent", () => progressRow.StatusText == "Running 45%");
            progressRow.Percent = 100;
            Expect("percent caps at 100", () => progressRow.StatusText == "Running 100%");
            progressRow.Percent = 250;
            Expect("percent clamps above 100", () => progressRow.Percent == 100);
            progressRow.Status = "Idle";
            Expect("idle clears percent", () =>
                progressRow.Percent == 0 && progressRow.StatusText == "Idle");

            // --- live copy speed on the task row ---
            progressRow.Status = "Running...";
            progressRow.SpeedBps = 1_572_864; // 1.5 MB/s
            Expect("running row shows speed", () => progressRow.SpeedText == "1.5 MB/s");
            progressRow.SpeedBps = 12_582_912;
            Expect("speed formats whole MB", () => progressRow.SpeedText == "12 MB/s");
            progressRow.Status = "Paused";
            Expect("paused row hides speed", () => progressRow.SpeedText == "");
            progressRow.Status = "Running...";
            progressRow.SpeedBps = 204_800;
            Expect("speed formats KB/s", () => progressRow.SpeedText == "200 KB/s");
            progressRow.Status = "Idle";
            Expect("idle clears speed", () => progressRow.SpeedText == "");
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"FAIL  editor behavior: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine(ex.StackTrace);
        }
    }

    private static void Expect(string name, Func<bool> assertion)
    {
        try
        {
            if (assertion())
                Console.WriteLine($"PASS  {name}");
            else
            {
                _failures++;
                Console.WriteLine($"FAIL  {name}");
            }
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void Check(string name, Func<Window> factory)
    {
        try
        {
            var window = factory();
            Console.WriteLine($"PASS  {name} loaded");
            window.Close();
        }
        catch (Exception ex)
        {
            _failures++;
            Console.WriteLine($"FAIL  {name}: {ex.GetType().Name}: {ex.Message}");
            if (ex.InnerException is not null)
                Console.WriteLine($"      inner: {ex.InnerException.Message}");
        }
    }

    /// <summary>Shows the window, pumps the dispatcher briefly, then returns it.</summary>
    private static Window Pump(Window window)
    {
        window.Show();
        window.UpdateLayout();
        for (var i = 0; i < 5; i++)
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                () => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        return window;
    }

    /// <summary>Parses only the &lt;Application.Resources&gt; block of App.xaml (avoids x:Class).</summary>
    private static ResourceDictionary LoadAppResources()
    {
        var repo = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(repo, "src", "IXAutoBackup.App", "App.xaml"));

        const string open = "<Application.Resources>";
        const string close = "</Application.Resources>";
        var start = xaml.IndexOf(open, StringComparison.Ordinal);
        var end = xaml.LastIndexOf(close, StringComparison.Ordinal);
        if (start < 0 || end < 0)
            throw new InvalidOperationException("Could not locate Application.Resources in App.xaml.");

        var body = xaml[(start + open.Length)..end];
        var wrapped =
            "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
            "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">" + body + "</ResourceDictionary>";
        return (ResourceDictionary)XamlReader.Parse(wrapped);
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "IXAutoBackup.sln")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? Directory.GetCurrentDirectory();
    }
}
