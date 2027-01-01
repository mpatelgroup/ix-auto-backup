using System.IO.Compression;
using System.Security.Cryptography;
using IXAutoBackup.Core.Encryption;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.State;
using IXAutoBackup.Core.Util;
using IXAutoBackup.Core.Vss;

namespace IXAutoBackup.Core.Engine;

public sealed class BackupResult
{
    public bool Success { get; set; }
    public int FilesCopied { get; set; }
    public int FilesSkipped { get; set; }
    public int Errors { get; set; }
    public long BytesCopied { get; set; }
    public string OutputPath { get; set; } = "";
    public string Message { get; set; } = "";
    public TimeSpan Duration { get; set; }

    /// <summary>UTC timestamp the run started at (used by run reports).</summary>
    public DateTime StartedUtc { get; set; }

    /// <summary>Source paths that failed to copy this run (used by run reports).</summary>
    public List<string> FailedFiles { get; } = new();
}

/// <summary>
/// Progress of a running backup. <see cref="Percent"/> goes from 0 to 100
/// over the copy phase and is based on bytes when the selection has any
/// size, otherwise on file count. <see cref="BytesPerSecond"/> is the copy
/// speed measured over the last reporting window.
/// </summary>
public sealed record BackupProgress(int Percent, int FilesDone, int FilesTotal,
    long BytesDone, long BytesTotal, long BytesPerSecond = 0);

public sealed class BackupEngine
{
    /// <summary>
    /// One source file. <see cref="FullPath"/> is always the original path
    /// (what the snapshot records and a restore writes back); <see cref="Read"/>
    /// is the path to read the bytes from — the Volume Shadow Copy device path
    /// when VSS is active, otherwise the same as FullPath.
    /// </summary>
    private sealed record SourceFile(string Root, string FullPath, FileMeta Meta, string? ReadPath = null)
    {
        public string Read => ReadPath ?? FullPath;
    }

    public BackupResult Run(BackupTask task, Action<string>? log = null, RunHandle? handle = null,
        CancellationToken cancellationToken = default, Action<BackupProgress>? progress = null)
    {
        var result = new BackupResult();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        result.StartedUtc = DateTime.UtcNow;
        int copied = 0, skipped = 0, errors = 0;
        long bytes = 0;
        var failedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        VssSnapshot? vss = null;

        try
        {
            if (string.IsNullOrWhiteSpace(task.Destination))
                return Fail(result, log, "Destination folder is not set.");
            if (task.Encrypt && string.IsNullOrWhiteSpace(task.Password))
                return Fail(result, log, "Encryption is enabled but no password is set.");

            var sources = new List<string>();
            foreach (var s in task.Sources)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(s) && Directory.Exists(s))
                    {
                        var full = Path.GetFullPath(s);
                        if (!sources.Contains(full, StringComparer.OrdinalIgnoreCase))
                            sources.Add(full);
                    }
                }
                catch { /* unusable path */ }
            }
            if (sources.Count == 0)
                return Fail(result, log, "No valid source folders found.");

            // VSS: freeze the source volumes before scanning so locked/open
            // files can be read and the recorded metadata matches the bytes
            // that are copied. Without elevation TryCreate explains itself
            // through the log and the run proceeds on live files.
            if (task.UseVss)
            {
                vss = VssSnapshot.TryCreate(sources, log, out var vssWarning);
                if (vss is null && vssWarning is not null)
                    log?.Invoke(vssWarning);
            }

            var taskDir = Path.Combine(Path.GetFullPath(task.Destination), PathUtil.SanitizeFileName(task.Name));
            Directory.CreateDirectory(taskDir);
            var state = StateStore.Load(taskDir);

            log?.Invoke("Scanning source folders...");
            // Extension include/exclude lists apply at scan time, so filtered-out
            // files never enter the snapshot and stay out of delta comparisons.
            var filter = new ExtensionFilter(task.IncludeExtensions, task.ExcludeExtensions);
            var filteredOut = 0;
            var current = new Dictionary<string, SourceFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in sources)
            {
                // With VSS active the enumeration walks the snapshot (frozen
                // metadata, deleted-after-snapshot files still visible) while
                // every recorded key stays the original path.
                var scanRoot = vss?.Map(root) ?? root;
                foreach (var file in PathUtil.EnumerateFiles(scanRoot, task.IncludeSubdirs))
                {
                    var original = vss?.Unmap(file) ?? file;
                    if (!filter.Matches(original))
                    {
                        filteredOut++;
                        continue;
                    }
                    try
                    {
                        var info = new FileInfo(file);
                        current[original] = new SourceFile(root, original, new FileMeta
                        {
                            Size = info.Length,
                            MTimeUtcTicks = info.LastWriteTimeUtc.Ticks,
                            ArchiveSet = (info.Attributes & FileAttributes.Archive) != 0
                        }, vss is null ? null : file);
                    }
                    catch { /* file vanished or locked during scan */ }
                }
            }
            log?.Invoke($"Found {current.Count} file(s) in {sources.Count} source folder(s)." +
                        (filteredOut > 0 ? $" {filteredOut} skipped by extension filter." : ""));

            Dictionary<string, FileMeta>? baseline = task.Type switch
            {
                BackupType.Incremental => state.LastRunSnapshot,
                // A differential into a single fixed folder advances its
                // baseline (see below), so it compares against the last run.
                // Dated folders are cumulative against the full baseline.
                BackupType.Differential => task.SeparatedBackups
                    ? state.FullSnapshot
                    : state.LastRunSnapshot,
                _ => null // Full and Mirror back up everything
            };

            // A differential task that has never had a full run has no baseline:
            // without help it would re-copy every file on every run, forever
            // (the baseline is only ever written by a Full run). The first run
            // backs up the whole selection anyway, so it also becomes the full
            // baseline for all future differentials.
            var establishBaseline = task.Type == BackupType.Differential && state.FullSnapshot.Count == 0;
            if (establishBaseline)
                log?.Invoke("No full backup baseline yet — this run backs up everything and becomes the baseline for future differentials.");

            // "Use archive attributes" replaces size/mtime snapshot comparison for
            // the two delta types: a file is due when its archive bit is set.
            var archiveMode = task.UseArchiveAttributes &&
                              task.Type is BackupType.Incremental or BackupType.Differential;

            // The snapshot alone can lie: the destination may have lost files
            // since the last run (cloud-sync cleanup, manual delete, drive
            // swap). Before skipping an unchanged file, confirm a copy really
            // exists in the task's run folders at the recorded size — otherwise
            // an emptied destination would never heal and every run would just
            // report "unchanged". Folder runs only: archives are delta files
            // by design and get verified with "Check Data" instead.
            Dictionary<string, HashSet<long>>? present = null;
            if (baseline is not null && !task.Compress && !task.Encrypt)
            {
                present = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
                var walk = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    ReturnSpecialDirectories = false,
                    AttributesToSkip = 0 // OneDrive placeholders still count as present
                };
                foreach (var priorRun in Directory.GetDirectories(taskDir))
                {
                    foreach (var file in Directory.EnumerateFiles(priorRun, "*", walk))
                    {
                        try
                        {
                            var rel = Path.GetRelativePath(priorRun, file);
                            if (!present.TryGetValue(rel, out var sizes))
                                present[rel] = sizes = new HashSet<long>();
                            sizes.Add(new FileInfo(file).Length);
                        }
                        catch { /* vanished or locked mid-walk */ }
                    }
                }
            }

            var restored = 0;
            var selected = new List<SourceFile>();
            foreach (var kv in current)
            {
                var changed = archiveMode
                    ? kv.Value.Meta.ArchiveSet
                    : baseline is null || !baseline.TryGetValue(kv.Key, out var old) ||
                      !old.Matches(kv.Value.Meta);

                if (!changed && present is not null)
                {
                    var entry = PathUtil.EntryPath(kv.Value.Root, kv.Key, sources.Count > 1);
                    if (!(present.TryGetValue(entry, out var sizes) && sizes.Contains(kv.Value.Meta.Size)))
                    {
                        changed = true; // destination copy missing or wrong size
                        restored++;
                    }
                }

                if (changed)
                    selected.Add(kv.Value);
                else
                    skipped++;
            }
            if (restored > 0)
                log?.Invoke($"{restored} file(s) missing or damaged in the destination will be copied again.");
            log?.Invoke($"{selected.Count} file(s) to back up, {skipped} unchanged.");

            // Progress over the copy phase: bytes when the selection has any
            // size, file count otherwise. currentBytes tracks the file that is
            // being copied right now so a single huge file still moves the bar.
            var totalFiles = selected.Count;
            var totalBytes = selected.Sum(s => s.Meta.Size);
            long currentBytes = 0;
            var lastPercent = -1;

            // Speed is measured between reports. Reports fire when the percent
            // changes or at least every 300 ms, so the readout stays live even
            // while one huge file is copying and the percent barely moves.
            var copyClock = System.Diagnostics.Stopwatch.StartNew();
            long lastEmitBytes = 0;
            long lastEmitMs = 0;
            long speed = 0;
            var lastLoggedTenth = -1;

            void ReportProgress(bool force = false)
            {
                if (progress is null) return;
                var doneBytes = bytes + currentBytes;
                var raw = totalBytes > 0
                    ? doneBytes * 100L / totalBytes
                    : totalFiles > 0 ? copied * 100L / totalFiles : 100L;
                var pct = (int)Math.Clamp(raw, 0L, 100L);
                var nowMs = copyClock.ElapsedMilliseconds;
                if (!force && pct == lastPercent && nowMs - lastEmitMs < 300)
                    return;

                var deltaMs = nowMs - lastEmitMs;
                if (deltaMs >= 100 && doneBytes >= lastEmitBytes)
                    speed = (doneBytes - lastEmitBytes) * 1000 / deltaMs;
                lastPercent = pct;
                lastEmitBytes = doneBytes;
                lastEmitMs = nowMs;
                progress(new BackupProgress(pct, copied, totalFiles, doneBytes, totalBytes, speed));

                // The log pane gets a line every 10% so a finished run has a
                // readable speed trace even though the UI only shows the live one.
                var tenth = pct / 10;
                if (tenth > lastLoggedTenth && tenth > 0)
                {
                    lastLoggedTenth = tenth;
                    log?.Invoke($"Progress {pct}% — {PathUtil.FormatBytes(speed)}/s");
                }
            }

            void OnChunk(long n) { currentBytes += n; ReportProgress(); }
            void OnFileDone() { currentBytes = 0; ReportProgress(); }
            void OnFileFailed() { currentBytes = 0; }

            ReportProgress(force: true);

            // Optional per-task speed cap, enforced between chunks below.
            var throttle = task.MaxSpeedKBps > 0 ? new Throttle(task.MaxSpeedKBps) : null;
            if (throttle is not null)
                log?.Invoke($"Speed limit: {task.MaxSpeedKBps} KB/s");

            var multiple = sources.Count > 1;
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var baseName = $"{stamp}_{task.Type.ToString().ToLowerInvariant()}";
            // "Create new separated backups" off = every run overwrites one fixed
            // folder instead of creating a new dated one.
            var separated = task.SeparatedBackups;
            string outputPath;

            if (task.Type == BackupType.Mirror)
            {
                log?.Invoke("Mirroring files...");
                var mirrorDir = Path.Combine(taskDir, "mirror");
                Directory.CreateDirectory(mirrorDir);
                var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var sf in selected)
                {
                    CheckControl(handle, cancellationToken);
                    var dest = Path.Combine(mirrorDir, PathUtil.EntryPath(sf.Root, sf.FullPath, multiple));
                    targets.Add(Path.GetFullPath(dest));
                    try
                    {
                        CopyOne(sf, dest, handle, cancellationToken, OnChunk, throttle);
                        copied++;
                        bytes += sf.Meta.Size;
                        OnFileDone();
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        OnFileFailed();
                        errors++;
                        failedFiles.Add(sf.FullPath);
                        log?.Invoke($"  ERROR {sf.FullPath}: {ex.Message}");
                    }
                }

                if (task.MirrorDelete)
                {
                    foreach (var existing in PathUtil.EnumerateFiles(mirrorDir))
                    {
                        if (targets.Contains(existing)) continue;
                        try
                        {
                            File.Delete(existing);
                            log?.Invoke($"  Deleted {existing}");
                        }
                        catch (Exception ex)
                        {
                            errors++;
                            log?.Invoke($"  ERROR deleting {existing}: {ex.Message}");
                        }
                    }
                    foreach (var dir in Directory.GetDirectories(mirrorDir, "*", SearchOption.AllDirectories)
                                 .OrderByDescending(d => d.Length))
                    {
                        try { Directory.Delete(dir, false); } catch { /* not empty or in use */ }
                    }
                }
                outputPath = mirrorDir;
            }
            else if (task.Compress || task.Encrypt)
            {
                var fileName = (separated ? baseName : "backup") + (task.Encrypt ? ".ixb" : ".zip");
                var zipPath = Path.Combine(taskDir, separated
                    ? PathUtil.UniqueName(taskDir, fileName)
                    : fileName);
                if (!separated)
                {
                    try { File.Delete(zipPath); } catch { /* File.Create truncates anyway */ }
                }
                log?.Invoke(task.Encrypt
                    ? "Creating encrypted archive (AES-256)..."
                    : "Creating ZIP archive...");

                try
                {
                    using (var outStream = File.Create(zipPath))
                    {
                        Stream target = outStream;
                        CryptoStream? crypto = null;
                        if (task.Encrypt)
                        {
                            crypto = EncryptedArchive.CreateEncryptionStream(outStream, task.Password);
                            target = crypto;
                        }

                        using (var zip = new ZipArchive(target, ZipArchiveMode.Create, leaveOpen: false))
                        {
                            foreach (var sf in selected)
                            {
                                CheckControl(handle, cancellationToken);
                                try
                                {
                                    using var source = File.OpenRead(sf.Read);
                                    var entryName = PathUtil.EntryPath(sf.Root, sf.FullPath, multiple).Replace('\\', '/');
                                    var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                                    using var entryStream = entry.Open();
                                    CopyWithControl(source, entryStream, handle, cancellationToken, OnChunk, throttle);
                                    copied++;
                                    bytes += sf.Meta.Size;
                                    OnFileDone();
                                }
                                catch (OperationCanceledException) { throw; }
                                catch (Exception ex)
                                {
                                    OnFileFailed();
                                    errors++;
                                    failedFiles.Add(sf.FullPath);
                                    log?.Invoke($"  ERROR {sf.FullPath}: {ex.Message}");
                                }
                            }
                        }
                    }
                }
                catch
                {
                    try { File.Delete(zipPath); } catch { /* best effort */ }
                    throw;
                }
                outputPath = zipPath;
            }
            else
            {
                string runDir;
                if (separated)
                {
                    runDir = Path.Combine(taskDir, PathUtil.UniqueName(taskDir, baseName));
                }
                else
                {
                    // Fixed folder, overwritten in place. Never wiped on cancel:
                    // it may hold the previous good copy.
                    runDir = Path.Combine(taskDir, "backup");
                }
                Directory.CreateDirectory(runDir);
                log?.Invoke("Copying files...");

                try
                {
                    foreach (var sf in selected)
                    {
                        CheckControl(handle, cancellationToken);
                        var dest = Path.Combine(runDir, PathUtil.EntryPath(sf.Root, sf.FullPath, multiple));
                        try
                        {
                            CopyOne(sf, dest, handle, cancellationToken, OnChunk, throttle);
                            copied++;
                            bytes += sf.Meta.Size;
                            OnFileDone();
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            OnFileFailed();
                            errors++;
                            failedFiles.Add(sf.FullPath);
                            log?.Invoke($"  ERROR {sf.FullPath}: {ex.Message}");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // A stopped run leaves no half-written dated folder behind;
                    // the snapshot was not updated, so the next run re-copies.
                    // Only a freshly created dated folder is safe to delete.
                    if (separated)
                    {
                        try { Directory.Delete(runDir, recursive: true); } catch { /* best effort */ }
                    }
                    throw;
                }
                outputPath = runDir;
            }

            // Copy phase over: always land on 100% even if some files failed.
            ReportProgress(force: true);

            // With "Use archive attributes" on, a successful copy clears the
            // archive bit so the next delta run treats the file as unchanged.
            if (task.UseArchiveAttributes && task.Type != BackupType.Mirror)
            {
                foreach (var sf in selected)
                {
                    if (failedFiles.Contains(sf.FullPath)) continue;
                    try
                    {
                        var attrs = File.GetAttributes(sf.FullPath);
                        if ((attrs & FileAttributes.Archive) != 0)
                            File.SetAttributes(sf.FullPath, attrs & ~FileAttributes.Archive);
                    }
                    catch { /* read-only source: leave the bit set, file is retried */ }
                }
            }

            // Update snapshots. Files that failed to copy are left out of the
            // snapshot so the next incremental run retries them.
            var snapshot = new Dictionary<string, FileMeta>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in current)
                if (!failedFiles.Contains(kv.Key))
                    snapshot[kv.Key] = kv.Value.Meta;

            if (task.Type == BackupType.Full)
            {
                state.FullSnapshot = snapshot;
                state.LastRunSnapshot = snapshot;
            }
            else if (task.Type == BackupType.Differential)
            {
                // Single fixed folder: it already contains every earlier copy,
                // so the baseline advances with each successful run — the next
                // run then copies only what changed since this one, plus
                // brand-new files. Dated (separated) folders keep the classic
                // cumulative "since the last full" set instead, so the latest
                // differential together with the full restores everything.
                // "Complete" guards the first run: only claim files are backed
                // up if this run copied the whole selection (or an earlier
                // baseline already did).
                var complete = state.FullSnapshot.Count > 0 || selected.Count == current.Count;
                if (complete && (!task.SeparatedBackups || state.FullSnapshot.Count == 0))
                    state.FullSnapshot = snapshot;
                state.LastRunSnapshot = snapshot;
            }
            else
            {
                state.LastRunSnapshot = snapshot;
            }

            state.LastRunUtc = DateTime.UtcNow;
            stopwatch.Stop();

            result.Success = errors == 0;
            result.FilesCopied = copied;
            result.FilesSkipped = skipped;
            result.Errors = errors;
            result.BytesCopied = bytes;
            result.OutputPath = outputPath;
            result.Duration = stopwatch.Elapsed;
            var secs = stopwatch.Elapsed.TotalSeconds;
            var avgSpeed = secs > 0 ? PathUtil.FormatBytes((long)(bytes / secs)) + "/s" : "n/a";
            // Only worth showing when the run lasted long enough to average.
            var speedNote = secs >= 0.5 ? $" (avg {avgSpeed})" : "";
            result.Message = errors == 0
                ? $"Completed: {copied} file(s) backed up, {skipped} unchanged, {PathUtil.FormatBytes(bytes)} in {secs:0.0}s{speedNote}"
                : $"Completed with {errors} error(s): {copied} file(s), {PathUtil.FormatBytes(bytes)}{speedNote}";
            state.LastResult = result.Message;
            StateStore.Save(taskDir, state);
            foreach (var f in failedFiles)
                result.FailedFiles.Add(f);
            log?.Invoke(result.Message);
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Success = false;
            result.Message = "Backup cancelled.";
            log?.Invoke(result.Message);
            return result;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Message = "Backup failed: " + ex.Message;
            log?.Invoke(result.Message);
            return result;
        }
        finally
        {
            // Shadow copies live only for the duration of the run.
            vss?.Dispose();
        }
    }

    private static void CopyOne(SourceFile sf, string dest, RunHandle? handle, CancellationToken ct,
        Action<long>? onChunk = null, Throttle? throttle = null)
    {
        var dir = Path.GetDirectoryName(dest);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        try
        {
            using var source = File.OpenRead(sf.Read);
            using var output = File.Create(dest);
            CopyWithControl(source, output, handle, ct, onChunk, throttle);
            if (output.Length != sf.Meta.Size)
                throw new IOException($"Size mismatch after copy (expected {sf.Meta.Size}, got {output.Length}).");
        }
        catch
        {
            // Never leave a truncated file behind (stopped or failed copy).
            try { File.Delete(dest); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>
    /// Copies in 1 MB chunks, honouring pause and cancellation between chunks
    /// so Stop/Pause stay responsive even on very large files. A throttled
    /// chunk is paid for first and only then reported through
    /// <paramref name="onChunk"/>, so progress and speed reflect what has
    /// actually been delivered rather than what was written ahead of the cap.
    /// </summary>
    private static void CopyWithControl(Stream source, Stream destination,
        RunHandle? handle, CancellationToken ct, Action<long>? onChunk = null,
        Throttle? throttle = null)
    {
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            CheckControl(handle, ct);
            destination.Write(buffer, 0, read);
            throttle?.Wait(read, handle, ct);
            onChunk?.Invoke(read);
        }
    }

    /// <summary>
    /// Caps copy throughput at a fixed KB/s using a running byte budget: after
    /// every chunk it sleeps only the time still owed, so the average rate
    /// stays at the limit instead of bursting. Sleeps are sliced into 100 ms
    /// pieces with a control check between them so Pause/Stop remain instant.
    /// </summary>
    private sealed class Throttle
    {
        private readonly long _bytesPerSecond;
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private long _owed;

        public Throttle(int kilobytesPerSecond)
            => _bytesPerSecond = Math.Max(1, kilobytesPerSecond) * 1024L;

        public void Wait(long bytes, RunHandle? handle, CancellationToken ct)
        {
            _owed += bytes;
            var dueMs = _owed * 1000.0 / _bytesPerSecond;
            while (true)
            {
                CheckControl(handle, ct);
                var remaining = dueMs - _clock.Elapsed.TotalMilliseconds;
                if (remaining <= 1)
                    return;
                Thread.Sleep((int)Math.Min(remaining, 100));
            }
        }
    }

    private static void CheckControl(RunHandle? handle, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        handle?.WaitIfPaused();
    }

    private static BackupResult Fail(BackupResult result, Action<string>? log, string message)
    {
        result.Success = false;
        result.Message = message;
        log?.Invoke(message);
        return result;
    }
}
