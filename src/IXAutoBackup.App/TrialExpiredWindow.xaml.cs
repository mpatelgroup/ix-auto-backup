using System.Windows;
using IXAutoBackup.App.Services;

namespace IXAutoBackup.App;

/// <summary>
/// Pop-up shown when the 30-day trial has ended — at application start-up
/// (also when started hidden to the tray) and on the day it expires while
/// the app is running. Explains the lock, offers one-click key entry and the
/// website. Shown at most once per app session; re-armed when a key is
/// activated so a later deactivation warns again.
/// </summary>
public partial class TrialExpiredWindow : Window
{
    private static bool _shownThisSession;

    public TrialExpiredWindow()
    {
        InitializeComponent();
        TitleBar.Apply(this);
        TxtEnded.Text = $"Trial ended on {LicenseGate.TrialEndDate:yyyy-MM-dd} " +
                        $"after {LicenseGate.TrialDays} days.";
    }

    /// <summary>
    /// Shows the popup when the trial is locked and it has not been shown yet
    /// in this session. Safe to call from anywhere, any number of times.
    /// </summary>
    public static void ShowOnce(Window? owner)
    {
        if (!LicenseGate.Status.IsLocked)
        {
            _shownThisSession = false; // re-armed after a successful activation
            return;
        }
        if (_shownThisSession)
            return;
        _shownThisSession = true;

        var popup = new TrialExpiredWindow
        {
            Owner = owner is { IsVisible: true } ? owner : null
        };
        popup.WindowStartupLocation = popup.Owner is null
            ? WindowStartupLocation.CenterScreen
            : WindowStartupLocation.CenterOwner;
        popup.ShowDialog();
    }

    private void BtnEnterKey_Click(object sender, RoutedEventArgs e)
    {
        // Hand over to the license dialog; show the main window first when
        // the app is sitting in the tray with no visible owner.
        Close();
        if (Owner is MainWindow main)
        {
            main.ShowLicenseDialog();
            return;
        }
        App.ShowMainWindow();
        if (Application.Current?.MainWindow is MainWindow window)
            window.ShowLicenseDialog();
    }

    private void BtnGetLicense_Click(object sender, RoutedEventArgs e) => App.OpenWebsite();

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e) =>
        _shownThisSession = true; // dismissed — do not nag again this session
}
