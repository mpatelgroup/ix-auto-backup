using System.Reflection;
using System.Windows;
using System.Windows.Media;
using IXAutoBackup.App.Services;

namespace IXAutoBackup.App;

public partial class LicenseDialog : Window
{
    public LicenseDialog()
    {
        InitializeComponent();
        TitleBar.Apply(this);

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        TxtVersion.Text = $"Version {version?.ToString(3) ?? "1.0.0"}  ·  © IX Systems";
        RunTrial.Text = $"{LicenseGate.TrialDays} days";

        LicenseGate.Refresh();
        RefreshStatus();
        TxtKey.Focus();
    }

    private void RefreshStatus()
    {
        var status = LicenseGate.Status;
        TxtKeyError.Visibility = Visibility.Collapsed;

        switch (status.State)
        {
            case LicenseState.Licensed:
                SetPill("#16A34A", "LICENSED");
                TxtStatusHeadline.Text = $"Licensed to {status.Licensee}";
                TxtStatusDetail.Text =
                    (string.IsNullOrWhiteSpace(status.Email) ? "" : status.Email + "\n") +
                    $"Valid until {status.ExpiresLocal:yyyy-MM-dd} " +
                    $"({DaysRemaining(status.ExpiresLocal)} day(s) remaining)";
                BtnDeactivate.Visibility = Visibility.Visible;
                break;

            case LicenseState.Trial:
                SetPill("#B45309", "TRIAL");
                TxtStatusHeadline.Text = "Free trial";
                TxtStatusDetail.Text =
                    $"{status.TrialDaysLeft} of {LicenseGate.TrialDays} days remaining — " +
                    "every feature is unlocked during the trial.";
                BtnDeactivate.Visibility = Visibility.Collapsed;
                break;

            default:
                SetPill("#B91C1C", "EXPIRED");
                TxtStatusHeadline.Text = "Trial expired";
                TxtStatusDetail.Text =
                    "Enter a license key to continue using IX Auto Backup. " +
                    "Your tasks and existing backups are kept.";
                BtnDeactivate.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private static int DaysRemaining(DateTime? expiresLocal) => expiresLocal is null
        ? 0
        : Math.Max(0, (int)Math.Ceiling((expiresLocal.Value.Date - DateTime.Today).TotalDays));

    private void SetPill(string colorHex, string text)
    {
        PillBorder.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colorHex));
        PillText.Text = text;
    }

    private void BtnActivate_Click(object sender, RoutedEventArgs e)
    {
        if (!LicenseGate.TryActivate(TxtKey.Text, out var error))
        {
            TxtKeyError.Foreground = new SolidColorBrush(Color.FromRgb(0xD3, 0x2F, 0x2F));
            TxtKeyError.Text = error;
            TxtKeyError.Visibility = Visibility.Visible;
            return;
        }

        TxtKey.Clear();
        TxtKeyError.Foreground = new SolidColorBrush(Color.FromRgb(0x1B, 0x7A, 0x3E));
        TxtKeyError.Text = "License activated — thank you!";
        TxtKeyError.Visibility = Visibility.Visible;
        RefreshStatus();
    }

    private void BtnDeactivate_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(this,
            "Deactivate this license on this computer?", "IX Auto Backup",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;
        LicenseGate.Deactivate();
        RefreshStatus();
    }

    private void BtnGetKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo("https://ixsystems.in") { UseShellExecute = true });
        }
        catch
        {
            // browser must open; failure is non-fatal
        }
    }
}
