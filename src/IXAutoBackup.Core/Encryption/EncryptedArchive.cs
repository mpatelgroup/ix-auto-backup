using System.Security.Cryptography;

namespace IXAutoBackup.Core.Encryption;

/// <summary>
/// Whole-archive AES-256-CBC container used for encrypted backups.
/// Layout: "IXBK" magic | version byte | 16-byte salt | 16-byte IV | ciphertext.
/// Key is derived with PBKDF2-SHA256 (200k iterations).
/// </summary>
public static class EncryptedArchive
{
    private static readonly byte[] Magic = { (byte)'I', (byte)'X', (byte)'B', (byte)'K' };
    private const byte Version = 1;
    private const int HeaderLength = 4 + 1 + 16 + 16;
    private const int Iterations = 200_000;

    public static CryptoStream CreateEncryptionStream(Stream output, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var iv = RandomNumberGenerator.GetBytes(16);

        output.Write(Magic, 0, Magic.Length);
        output.WriteByte(Version);
        output.Write(salt, 0, salt.Length);
        output.Write(iv, 0, iv.Length);

        using var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = DeriveKey(password, salt);
        aes.IV = iv;
        var encryptor = aes.CreateEncryptor();
        return new CryptoStream(output, encryptor, CryptoStreamMode.Write, leaveOpen: true);
    }

    public static CryptoStream CreateDecryptionStream(Stream input, string password)
    {
        var header = new byte[HeaderLength];
        ReadExactly(input, header);

        for (var i = 0; i < Magic.Length; i++)
            if (header[i] != Magic[i])
                throw new InvalidDataException("Not an IX Auto Backup encrypted archive.");
        if (header[4] != Version)
            throw new InvalidDataException($"Unsupported archive version {header[4]}.");

        var salt = header[5..21];
        var iv = header[21..37];

        using var aes = Aes.Create();
        aes.KeySize = 256;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.Key = DeriveKey(password, salt);
        aes.IV = iv;
        var decryptor = aes.CreateDecryptor();
        return new CryptoStream(input, decryptor, CryptoStreamMode.Read, leaveOpen: true);
    }

    public static bool IsEncryptedStream(Stream stream)
    {
        if (!stream.CanSeek || stream.Length - stream.Position < Magic.Length)
            return false;
        var pos = stream.Position;
        try
        {
            var buf = new byte[Magic.Length];
            var read = 0;
            while (read < buf.Length)
            {
                var n = stream.Read(buf, read, buf.Length - read);
                if (n == 0) break;
                read += n;
            }
            if (read < buf.Length) return false;
            for (var i = 0; i < Magic.Length; i++)
                if (buf[i] != Magic[i])
                    return false;
            return true;
        }
        finally
        {
            stream.Position = pos;
        }
    }

    private static byte[] DeriveKey(string password, byte[] salt)
    {
        using var derive = new Rfc2898DeriveBytes(password, salt, Iterations, HashAlgorithmName.SHA256);
        return derive.GetBytes(32);
    }

    private static void ReadExactly(Stream stream, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer, read, buffer.Length - read);
            if (n == 0)
                throw new EndOfStreamException("Truncated encrypted archive.");
            read += n;
        }
    }
}
