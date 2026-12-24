using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IXAutoBackup.Core.Licensing;

/// <summary>
/// Issues signed license keys (vendor side — the private key never ships
/// inside the application). Key format:
/// IXAB1.&lt;base64(JSON payload)&gt;.&lt;base64(RSA-SHA256 signature)&gt;
/// </summary>
public static class LicenseIssuer
{
    public const string KeyPrefix = "IXAB1.";
    private const int KeySizeBits = 2048;

    /// <summary>Creates a new RSA key pair (PEM). Run once by the vendor.</summary>
    public static (string PrivatePem, string PublicPem) CreateKeyPair()
    {
        using var rsa = RSA.Create(KeySizeBits);
        return (
            PemUtil.ToPem(rsa.ExportPkcs8PrivateKey(), "PRIVATE KEY"),
            PemUtil.ToPem(rsa.ExportSubjectPublicKeyInfo(), "PUBLIC KEY"));
    }

    /// <summary>Signs the license and returns the pasteable key string.</summary>
    public static string Issue(string privateKeyPem, LicenseData data)
    {
        if (string.IsNullOrWhiteSpace(data.Id))
            data.Id = Guid.NewGuid().ToString("N");
        if (data.ExpiresUtc <= DateTime.MinValue)
            throw new ArgumentException("ExpiresUtc must be set.");
        if (string.IsNullOrWhiteSpace(data.Licensee))
            throw new ArgumentException("Licensee must be set.");

        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var signature = rsa.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        return KeyPrefix
               + Convert.ToBase64String(payload)
               + "."
               + Convert.ToBase64String(signature);
    }

    /// <summary>Convenience: issues a key valid for the given number of days from now.</summary>
    public static string Issue(string privateKeyPem, string licensee, string email, int validDays = 365)
    {
        var now = DateTime.UtcNow;
        return Issue(privateKeyPem, new LicenseData
        {
            Licensee = licensee,
            Email = email,
            IssuedUtc = now,
            ExpiresUtc = now.AddDays(validDays)
        });
    }
}
