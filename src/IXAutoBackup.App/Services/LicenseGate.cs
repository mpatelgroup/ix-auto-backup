using IXAutoBackup.Core.Licensing;

namespace IXAutoBackup.App.Services;

public enum LicenseState
{
    Trial,
    Licensed,
    Expired
}

public sealed class LicenseStatus
{
    public LicenseState State { get; init; }
    public string? Licensee { get; init; }
    public string? Email { get; init; }
    public DateTime? ExpiresLocal { get; init; }
    public int TrialDaysLeft { get; init; }

    public bool IsLocked => State == LicenseState.Expired;
}

/// <summary>
/// Tracks trial/licensed state. Trial = 30 days from first launch; a signed
/// key extends usage for the validity period embedded in the key (365 days
/// for standard keys). The public key is embedded; the private key stays in
/// license\private-key.pem and is never shipped.
/// </summary>
public static class LicenseGate
{
    public const int TrialDays = 30;

    public const string PublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA4FC3TRnYKgvgUJ0jvek0
        hOpjRONMZU5wLo6KMuyjzD5/NdpFj8tp4QZHMmrAUFNwy0Eyv+EPsuUATC5nFuKV
        sQR5n07pFCcBGhbYC2HvisrQoU5psl9JUINJXWaemEN7Z6VDRweoni5h1OP43gG7
        tC5bD7lAuEwiyXPffpYVA4eDxDxMR6x9pAknXIEc83DH9XemcbRMqiiqjm34VeOz
        fD6yqRPKq7vCUhNubXnsF7Y3F3bL73ju2JvvIhBeSG+6gcdPQy/jKSh36YWkvNYx
        5piDbZu379g7v25FuYWYFgnRVM63TFRHRDdMyNVMjDfL9rlNWaUbZfxDPyOF1/w5
        hQIDAQAB
        -----END PUBLIC KEY-----
        """;

    public static event Action? StatusChanged;

    public static LicenseStatus Status { get; private set; } = new() { State = LicenseState.Trial, TrialDaysLeft = TrialDays };

    private static string FirstRunFile => Path.Combine(AppServices.DataDir, "first-run.txt");
    private static string LicenseFile => Path.Combine(AppServices.DataDir, "license.key");

    /// <summary>Date the trial ends: first run + <see cref="TrialDays"/>.</summary>
    public static DateTime TrialEndDate => ReadFirstRunDate().AddDays(TrialDays);

    private static readonly LicenseValidator Validator = new(PublicKeyPem);

    /// <summary>Recomputes the status; raises <see cref="StatusChanged"/> when it changed.</summary>
    public static void Refresh()
    {
        var next = ComputeStatus();
        if (next.State == Status.State
            && next.TrialDaysLeft == Status.TrialDaysLeft
            && next.Licensee == Status.Licensee
            && next.ExpiresLocal == Status.ExpiresLocal)
            return;
        Status = next;
        StatusChanged?.Invoke();
    }

    public static bool TryActivate(string keyText, out string error)
    {
        if (!Validator.TryValidate(keyText, out var data, out error))
            return false;
        Directory.CreateDirectory(AppServices.DataDir);
        File.WriteAllText(LicenseFile, keyText!.Trim());
        Refresh();
        return true;
    }

    public static void Deactivate()
    {
        try { File.Delete(LicenseFile); } catch { /* not present */ }
        Refresh();
    }

    private static LicenseStatus ComputeStatus()
    {
        // A valid, unexpired key wins over the trial.
        try
        {
            if (File.Exists(LicenseFile))
            {
                var key = File.ReadAllText(LicenseFile);
                if (Validator.TryValidate(key, out var data, out _))
                {
                    return new LicenseStatus
                    {
                        State = LicenseState.Licensed,
                        Licensee = data!.Licensee,
                        Email = data.Email,
                        ExpiresLocal = data.ExpiresUtc.ToLocalTime()
                    };
                }
            }
        }
        catch
        {
            // fall through to trial evaluation
        }

        var firstRun = ReadFirstRunDate();
        var elapsedDays = (DateTime.Today - firstRun.Date).Days;
        var daysLeft = TrialDays - elapsedDays;
        return daysLeft > 0
            ? new LicenseStatus { State = LicenseState.Trial, TrialDaysLeft = daysLeft }
            : new LicenseStatus { State = LicenseState.Expired };
    }

    private static DateTime ReadFirstRunDate()
    {
        try
        {
            if (File.Exists(FirstRunFile) &&
                DateTime.TryParse(File.ReadAllText(FirstRunFile), null,
                    System.Globalization.DateTimeStyles.None, out var date))
                return date.Date;
        }
        catch
        {
            // corrupt file → start a fresh trial below
        }

        var today = DateTime.Today;
        try
        {
            Directory.CreateDirectory(AppServices.DataDir);
            File.WriteAllText(FirstRunFile, today.ToString("yyyy-MM-dd"));
        }
        catch
        {
            // trial file is best-effort
        }
        return today;
    }
}
