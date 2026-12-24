using System.Security.Cryptography;
using IXAutoBackup.Core.Util;

namespace IXAutoBackup.Core.Updating;

/// <summary>
/// Downloads a release asset, verifies it and swaps it in for the running
/// executable. Works without administrator rights because the app installs
/// per-user (%LOCALAPPDATA%\Programs); the swap renames the running exe to
/// ".old" (Windows allows renaming a file that is in use) and copies the new
/// binary into its place, so it takes effect on the next start.
/// </summary>
public static class UpdateInstaller
{
    /// <summary>
    /// Folder installs ship loose DLLs (Core etc.) — replacing only the exe
    /// would mix versions, so those are pointed at the releases page instead.
    /// </summary>
    public static bool IsPortableInstall =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "IXAutoBackup.Core.dll"));

    public static string TempDir => Path.Combine(Path.GetTempPath(), "IXAutoBackup-update");

    /// <summary>
    /// Downloads the asset to the temp folder and verifies size, SHA-256
    /// (when the release publishes a digest) and the PE header.
    /// </summary>
    public static async Task<string> DownloadAsync(
        UpdateInfo info, Action<string>? log = null, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(info.DownloadUrl))
            throw new InvalidOperationException(
                "This release has no download for this PC architecture — " +
                "take the manual download from " + GitHubUpdater.ReleasesPageUrl);

        Directory.CreateDirectory(TempDir);
        var dest = Path.Combine(TempDir, $"IXAutoBackup-{info.Version}.exe");
        log?.Invoke($"Downloading update {info.Version}...");

        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("IXAutoBackup-updater");
        using var response = await client.GetAsync(
            info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using (var source = await response.Content.ReadAsStreamAsync(ct))
        await using (var target = File.Create(dest))
            await source.CopyToAsync(target, 1 << 20, ct);

        Verify(dest, info);
        log?.Invoke($"Update {info.Version} downloaded and verified " +
                    $"({PathUtil.FormatBytes(new FileInfo(dest).Length)}).");
        return dest;
    }

    /// <summary>Validates a downloaded file against the release metadata.</summary>
    public static void Verify(string path, UpdateInfo info)
    {
        var length = new FileInfo(path).Length;
        if (length == 0)
            throw new InvalidDataException("The downloaded file is empty.");
        if (info.AssetSize > 0 && length != info.AssetSize)
            throw new InvalidDataException(
                $"The downloaded file has the wrong size ({length} bytes, expected {info.AssetSize}).");

        if (!string.IsNullOrEmpty(info.Sha256))
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            var hex = Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
            if (!string.Equals(hex, info.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("The downloaded file failed its SHA-256 check.");
        }

        // Never install something that is not a Windows executable.
        using var head = File.OpenRead(path);
        if (head.ReadByte() != 'M' || head.ReadByte() != 'Z')
            throw new InvalidDataException("The downloaded file is not a Windows executable.");
    }

    /// <summary>
    /// Replaces the running exe with the downloaded one. Returns false (and
    /// leaves the install intact) when the folder is not writable.
    /// </summary>
    public static bool SwapIn(string downloadedPath, string? runningExe = null, Action<string>? log = null)
    {
        var exe = runningExe ?? Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
            return false;
        var old = exe + ".old";
        try
        {
            if (File.Exists(old))
                File.Delete(old); // leftover from an earlier update, not in use
            File.Move(exe, old); // renaming a running exe is allowed
            File.Copy(downloadedPath, exe, overwrite: true);
            log?.Invoke("Update staged — it becomes active on the next start.");
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"Could not replace {Path.GetFileName(exe)}: {ex.Message}");
            try // put the original back so the install never ends up half-swapped
            {
                if (!File.Exists(exe) && File.Exists(old))
                    File.Move(old, exe);
            }
            catch { /* best effort */ }
            return false;
        }
    }

    /// <summary>Deletes the ".old" file left behind by the previous update.</summary>
    public static void CleanupPreviousUpdate(string? runningExe = null)
    {
        var exe = runningExe ?? Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
            return;
        try
        {
            if (File.Exists(exe + ".old"))
                File.Delete(exe + ".old");
        }
        catch { /* still in use — retried on the next start */ }
    }
}
