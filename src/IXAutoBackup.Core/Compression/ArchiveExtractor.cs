using System.IO.Compression;
using IXAutoBackup.Core.Encryption;

namespace IXAutoBackup.Core.Compression;

/// <summary>Progress report from <see cref="ArchiveExtractor"/>.</summary>
/// <param name="Phase">"Decrypting" or "Extracting".</param>
/// <param name="Done">Bytes decrypted or files extracted so far.</param>
/// <param name="Total">Total bytes or total file count for the phase.</param>
/// <param name="Detail">Current file name (extract phase only).</param>
public sealed record ExtractProgress(string Phase, long Done, long Total, string Detail);

/// <summary>Outcome of a successful extraction.</summary>
public sealed record ExtractResult(int FileCount, long OutputBytes, string Destination, string? KeptZipPath);

/// <summary>
/// Memory-safe extraction for ZIP and encrypted .ixb archives.
/// Encrypted archives are decrypted to a temporary file in streaming 1 MB chunks first,
/// because ZipArchive buffers a non-seekable stream entirely in RAM — unacceptable for
/// multi-gigabyte backups. Cancellation and progress are supported on both phases;
/// a failed or cancelled run never leaves partial output behind.
/// </summary>
public static class ArchiveExtractor
{
    private const int BufferSize = 1 << 20; // 1 MB
    private const int EncryptedHeaderLength = 4 + 1 + 16 + 16; // magic + version + salt + IV

    /// <summary>True when the file starts with the IXBK encrypted-archive header.</summary>
    public static bool IsEncrypted(string archivePath)
    {
        using var fs = File.OpenRead(archivePath);
        return EncryptedArchive.IsEncryptedStream(fs);
    }

    /// <summary>
    /// Extracts <paramref name="archivePath"/> into <paramref name="destinationDir"/>.
    /// The destination must not exist or must be empty; on failure or cancellation all
    /// partial output is removed. When <paramref name="keepDecryptedZip"/> is set, the
    /// decrypted ZIP is kept next to the archive instead of being deleted.
    /// </summary>
    public static ExtractResult Extract(
        string archivePath,
        string destinationDir,
        string? password = null,
        IProgress<ExtractProgress>? progress = null,
        CancellationToken cancellationToken = default,
        bool keepDecryptedZip = false)
    {
        if (!File.Exists(archivePath))
            throw new FileNotFoundException("Backup archive not found.", archivePath);

        var destRoot = Path.GetFullPath(destinationDir);
        if (Directory.Exists(destRoot) && Directory.EnumerateFileSystemEntries(destRoot).Any())
            throw new InvalidDataException("The destination folder must be empty.");

        var encrypted = IsEncrypted(archivePath);
        if (encrypted && string.IsNullOrEmpty(password))
            throw new ArgumentException("This archive is encrypted; a password is required.");

        var createdDest = !Directory.Exists(destRoot);
        Directory.CreateDirectory(destRoot);

        // Temp decrypted ZIP lives next to the destination so it shares the destination drive.
        var tempZip = destRoot.TrimEnd(Path.DirectorySeparatorChar) + ".ixab-decrypt.tmp";
        string? keptZipPath = null;
        var fileCount = 0;
        var outputBytes = 0L;

        try
        {
            var zipSource = archivePath;
            if (encrypted)
            {
                DecryptToFile(archivePath, tempZip, password!, progress, cancellationToken);
                zipSource = tempZip;
            }

            (fileCount, outputBytes) = ExtractZip(zipSource, destRoot, progress, cancellationToken);

            if (encrypted && keepDecryptedZip)
            {
                keptZipPath = NextFreePath(Path.Combine(
                    Path.GetDirectoryName(Path.GetFullPath(archivePath))!,
                    Path.GetFileNameWithoutExtension(archivePath) + ".decrypted.zip"));
                File.Move(tempZip, keptZipPath);
            }

            return new ExtractResult(fileCount, outputBytes, destRoot, keptZipPath);
        }
        catch
        {
            // Never leave partial output behind: the destination was empty when we started.
            try
            {
                if (Directory.Exists(destRoot))
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(destRoot))
                    {
                        if (Directory.Exists(entry)) Directory.Delete(entry, true);
                        else File.Delete(entry);
                    }
                    if (createdDest) Directory.Delete(destRoot);
                }
            }
            catch
            {
                // best effort — the archive itself is untouched
            }
            throw;
        }
        finally
        {
            try
            {
                if (File.Exists(tempZip)) File.Delete(tempZip);
            }
            catch
            {
                // best effort
            }
        }
    }

    /// <summary>Streams an encrypted .ixb container to a plain ZIP file in 1 MB chunks.</summary>
    private static void DecryptToFile(
        string archivePath,
        string zipPath,
        string password,
        IProgress<ExtractProgress>? progress,
        CancellationToken ct)
    {
        using var input = File.OpenRead(archivePath);
        using var crypto = EncryptedArchive.CreateDecryptionStream(input, password);
        using var output = File.Create(zipPath);

        var total = Math.Max(0, input.Length - EncryptedHeaderLength);
        var buffer = new byte[BufferSize];
        long done = 0;

        progress?.Report(new ExtractProgress("Decrypting", 0, total, Path.GetFileName(archivePath)));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = crypto.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            output.Write(buffer, 0, read);
            done += read;
            progress?.Report(new ExtractProgress("Decrypting", done, total, Path.GetFileName(archivePath)));
        }
    }

    /// <summary>Extracts every file from a plain ZIP with per-file progress and zip-slip protection.</summary>
    private static (int Files, long Bytes) ExtractZip(
        string zipPath,
        string destRoot,
        IProgress<ExtractProgress>? progress,
        CancellationToken ct)
    {
        using var zipStream = File.OpenRead(zipPath);
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read);

        var entries = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
        progress?.Report(new ExtractProgress("Extracting", 0, entries.Count, string.Empty));

        var files = 0;
        var bytes = 0L;
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();

            var relative = entry.FullName
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);
            var target = Path.GetFullPath(Path.Combine(destRoot, relative));
            if (!target.StartsWith(destRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Archive entry escapes destination: {entry.FullName}");

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (var entryStream = entry.Open())
            using (var output = File.Create(target))
            {
                entryStream.CopyTo(output);
            }

            bytes += entry.Length;
            files++;
            progress?.Report(new ExtractProgress("Extracting", files, entries.Count, entry.FullName));
        }

        return (files, bytes);
    }

    private static string NextFreePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }
}
