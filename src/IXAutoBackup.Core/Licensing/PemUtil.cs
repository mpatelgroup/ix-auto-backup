using System.Text;

namespace IXAutoBackup.Core.Licensing;

/// <summary>Minimal PEM writer (DER → base64 blocks). Shared with the license tool.</summary>
public static class PemUtil
{
    public static string ToPem(byte[] der, string label)
    {
        var base64 = Convert.ToBase64String(der);
        var sb = new StringBuilder();
        sb.Append("-----BEGIN ").Append(label).Append("-----\n");
        for (var i = 0; i < base64.Length; i += 64)
            sb.AppendLine(base64.Substring(i, Math.Min(64, base64.Length - i)));
        sb.Append("-----END ").Append(label).Append("-----");
        return sb.ToString();
    }
}
