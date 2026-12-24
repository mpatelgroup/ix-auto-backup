namespace IXAutoBackup.Core.Licensing;

/// <summary>Signed payload carried inside a license key.</summary>
public sealed class LicenseData
{
    public string Id { get; set; } = "";
    public string Licensee { get; set; } = "";
    public string Email { get; set; } = "";
    public DateTime IssuedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }
    public string Plan { get; set; } = "Pro";

    public bool IsExpired(DateTime nowUtc) => nowUtc >= ExpiresUtc;
}
