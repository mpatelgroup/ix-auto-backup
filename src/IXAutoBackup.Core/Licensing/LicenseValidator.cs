using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IXAutoBackup.Core.Licensing;

/// <summary>
/// Verifies license keys against an embedded public key (verification side —
/// ships inside the application).
/// </summary>
public sealed class LicenseValidator
{
    private readonly RSA _rsa;

    public LicenseValidator(string publicKeyPem)
    {
        _rsa = RSA.Create();
        _rsa.ImportFromPem(publicKeyPem);
    }

    public bool TryValidate(string? keyText, out LicenseData? data, out string error)
    {
        data = null;
        error = "";

        if (string.IsNullOrWhiteSpace(keyText))
        {
            error = "The license key is empty.";
            return false;
        }

        var normalized = keyText.Trim().Replace("\r", "").Replace("\n", "").Replace(" ", "");
        var parts = normalized.Split('.');
        if (parts.Length != 3 || parts[0] != LicenseIssuer.KeyPrefix.TrimEnd('.'))
        {
            error = "The license key has an invalid format.";
            return false;
        }

        byte[] payload;
        byte[] signature;
        try
        {
            payload = Convert.FromBase64String(parts[1]);
            signature = Convert.FromBase64String(parts[2]);
        }
        catch (FormatException)
        {
            error = "The license key contains invalid characters.";
            return false;
        }

        if (!_rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
        {
            error = "The license key signature is not valid.";
            return false;
        }

        try
        {
            data = JsonSerializer.Deserialize<LicenseData>(Encoding.UTF8.GetString(payload));
        }
        catch (JsonException)
        {
            error = "The license key payload could not be read.";
            return false;
        }

        if (data is null || string.IsNullOrWhiteSpace(data.Licensee))
        {
            error = "The license key payload is incomplete.";
            return false;
        }

        var now = DateTime.UtcNow;
        if (data.IssuedUtc > now.AddDays(1))
        {
            error = "The license key is not valid yet (issued in the future).";
            return false;
        }
        if (data.IsExpired(now))
        {
            error = $"The license key expired on {data.ExpiresUtc.ToLocalTime():yyyy-MM-dd}.";
            data = null;
            return false;
        }

        error = "";
        return true;
    }
}
