using System.IO.Compression;
using IXAutoBackup.Core.Encryption;

namespace IXAutoBackup.Core.Compression;

/// <summary>Extracts ZIP and encrypted .ixb archives produced by the backup engine.</summary>
public static class ArchiveReader
{
    public static void ExtractAll(string archivePath, string destinationDir, string? password = null)
    {
        using var file = File.OpenRead(archivePath);
        System.Security.Cryptography.CryptoStream? crypto = null;
        try
        {
            Stream zipStream = file;
            if (EncryptedArchive.IsEncryptedStream(file))
            {
                if (string.IsNullOrEmpty(password))
                    throw new ArgumentException("This archive is encrypted; a password is required.");
                crypto = EncryptedArchive.CreateDecryptionStream(file, password);
                zipStream = crypto;
            }

            using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            var destRoot = Path.GetFullPath(destinationDir);
            Directory.CreateDirectory(destRoot);

            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                    continue; // directory entry

                var relative = entry.FullName
                    .Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar);
                var target = Path.GetFullPath(Path.Combine(destRoot, relative));
                if (!target.StartsWith(destRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Archive entry escapes destination: {entry.FullName}");

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var entryStream = entry.Open();
                using var output = File.Create(target);
                entryStream.CopyTo(output);
            }
        }
        finally
        {
            crypto?.Dispose();
        }
    }
}
