using System.Diagnostics;
using IXAutoBackup.Core.Compression;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.State;
using IXAutoBackup.Core.Util;

namespace IXAutoBackup.Core.Restore;

/// <summary>Progress of a restore (copy phase, or the extract phase of an archive).</summary>
/// <param name="Phase">"Extracting" or "Restoring".</param>
/// <param name="FilesDone">Files extracted or restored so far.</param>
/// <param name="BytesDone">Bytes restored so far (copy phase).</param>
/// <param name="Detail">Current file name.</param>
public sealed record RestoreProgress(string Phase, int FilesDone, long BytesDone, string Detail);

/// <summary>Outcome of a restore operation.</summary>
public sealed class RestoreResult
{
    public bool Success { get; set; }
    public int FilesRestored { get; set; }
    public int FilesSkipped { get; set; }

    /// <summary>Files with no known original location (mapping miss).</summary>
    public int Unmapped { get; set; }
    public long BytesRestored { get; set; }
    public string Message { get; set; } = "";
    public List<string> Problems { get; } = new();
}

/// <summary>
/// Restores backup data — a dated/fixed/mirror run folder or an extracted
/// ZIP / .ixb archive — either to the original source locations (mapped back
/// through the task's recorded snapshots) or into any chosen folder with the
/// backup's folder structure preserved. Never overwrites unless asked to.
/// </summary>
public static class Restorer
{
    private const int MaxProblems = 50;

    /// <summary>
    /// entry path (as written into the backup) → original absolute source
    /// path, built from the task's snapshots. Empty when the state has no
    /// data to map from.
    /// </summary>
    public static Dictionary<string, string> BuildOriginalMap(BackupTask task, TaskState state)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var roots = new List<string>();
        foreach (var s in task.Sources)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(s) && Directory.Exists(s))
                {
                    var full = Path.GetFullPath(s);
                    if (!roots.Contains(full, StringComparer.OrdinalIgnoreCase))
                        roots.Add(full);
                }
            }
            catch { /* unusable path */ }
        }
        roots.Sort((a, b) => b.Length.CompareTo(a.Length)); // longest root wins the prefix match
        var multiple = roots.Count > 1;

        void Add(Dictionary<string, FileMeta> snapshot)
        {
            foreach (var key in snapshot.Keys)
            {
                var root = roots.FirstOrDefault(r => IsUnder(r, key));
                if (root is null)
                    continue;
                var rel = PathUtil.EntryPath(root, key, multiple);
                if (!map.ContainsKey(rel))
                    map[rel] = key;
            }
        }
        Add(state.FullSnapshot);
        Add(state.LastRunSnapshot);
        return map;
    }

    /// <summary>Restores a run folder (or an extracted archive root).</summary>
    /// <param name="sourceDir">Folder holding the backup files (entry structure).</param>
    /// <param name="targetRoot">
    /// Null = restore to the original source locations (mapped); otherwise the
    /// chosen folder, keeping the backup's structure.
    /// </param>
    public static RestoreResult RestoreFolder(string sourceDir, BackupTask task, TaskState state,
        string? targetRoot, bool overwrite, Action<string>? log = null,
        IProgress<RestoreProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var result = new RestoreResult();
        try
        {
            if (!Directory.Exists(sourceDir))
            {
                result.Message = $"Backup data not found: {sourceDir}";
                result.Problems.Add(result.Message);
                return result;
            }

            Dictionary<string, string>? map = null;
            if (targetRoot is null)
            {
                map = BuildOriginalMap(task, state);
                if (map.Count == 0)
                {
                    result.Message = "Cannot restore to the original locations — this task has no recorded " +
                                     "snapshot to map the files back with. Choose a restore folder instead.";
                    result.Problems.Add(result.Message);
                    return result;
                }
            }
            else
            {
                Directory.CreateDirectory(targetRoot);
            }

            var files = Directory.EnumerateFiles(sourceDir, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false,
                AttributesToSkip = 0 // OneDrive placeholders count as data
            }).ToList();

            log?.Invoke(targetRoot is null
                ? $"Restoring {files.Count} file(s) to their original locations..."
                : $"Restoring {files.Count} file(s) to {targetRoot}...");

            var clock = Stopwatch.StartNew();
            int done = 0;
            long bytes = 0;

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(sourceDir, file);

                string dest;
                if (targetRoot is null)
                {
                    if (!map!.TryGetValue(rel, out var original))
                    {
                        result.Unmapped++;
                        AddProblem(result, $"NOT RESTORED (no original location): {rel}");
                        continue;
                    }
                    dest = original;
                }
                else
                {
                    dest = Path.Combine(targetRoot, rel);
                }

                try
                {
                    if (File.Exists(dest))
                    {
                        if (!overwrite)
                        {
                            result.FilesSkipped++;
                            continue;
                        }
                        // A read-only or in-use previous copy would abort the copy.
                        var attrs = File.GetAttributes(dest);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(dest, FileAttributes.Normal);
                    }

                    var dir = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    File.Copy(file, dest, overwrite: true);
                    done++;
                    bytes += new FileInfo(file).Length;
                    progress?.Report(new RestoreProgress("Restoring", done, bytes, rel));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    AddProblem(result, $"FAILED {rel}: {ex.Message}");
                }
            }

            result.FilesRestored = done;
            result.BytesRestored = bytes;
            result.Success = result.Problems.Count == 0;
            var where = targetRoot ?? "the original locations";
            var skippedNote = result.FilesSkipped > 0
                ? $", {result.FilesSkipped} existing file(s) kept" +
                  (overwrite ? "" : " (overwrite off)")
                : "";
            var unmappedNote = result.Unmapped > 0
                ? $", {result.Unmapped} file(s) had no recorded original location"
                : "";
            result.Message = result.Success
                ? $"Restored {done} file(s) ({PathUtil.FormatBytes(bytes)}) to {where} in " +
                  $"{clock.Elapsed.TotalSeconds:0.0}s{skippedNote}."
                : $"Restored {done} of {files.Count} file(s) to {where}: " +
                  $"{result.Problems.Count} problem(s){skippedNote}{unmappedNote}.";
            log?.Invoke(result.Message);
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Success = false;
            result.Message = "Restore cancelled.";
            log?.Invoke(result.Message);
            return result;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Message = "Restore failed: " + ex.Message;
            result.Problems.Add(ex.Message);
            log?.Invoke(result.Message);
            return result;
        }
    }

    /// <summary>
    /// Restores an archive (.zip or encrypted .ixb): decrypts/extracts to a
    /// temporary folder first, then places the files exactly like a folder
    /// restore. The temporary data is always removed.
    /// </summary>
    public static RestoreResult RestoreArchive(string archivePath, string password,
        BackupTask task, TaskState state, string? targetRoot, bool overwrite,
        Action<string>? log = null, IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var temp = Path.Combine(Path.GetTempPath(), $"ixab-restore-{Guid.NewGuid():N}");
        try
        {
            log?.Invoke($"Preparing archive {Path.GetFileName(archivePath)}...");
            var extractProgress = progress is null
                ? null
                : new Progress<ExtractProgress>(p =>
                    progress.Report(new RestoreProgress(p.Phase, (int)Math.Min(p.Done, int.MaxValue),
                        p.Phase == "Extracting" ? 0 : p.Done, p.Detail)));
            ArchiveExtractor.Extract(archivePath, temp, password, extractProgress, cancellationToken);
            return RestoreFolder(temp, task, state, targetRoot, overwrite, log, progress, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Wrong password, truncated/corrupt archive, unreadable file —
            // report it as a restore problem instead of crashing the wizard.
            var failed = new RestoreResult();
            failed.Message = $"Could not open the archive: {ex.Message}";
            failed.Problems.Add(failed.Message);
            log?.Invoke(failed.Message);
            return failed;
        }
        finally
        {
            try
            {
                if (Directory.Exists(temp))
                    Directory.Delete(temp, recursive: true);
            }
            catch { /* best effort */ }
        }
    }

    private static void AddProblem(RestoreResult result, string line)
    {
        if (result.Problems.Count < MaxProblems)
            result.Problems.Add(line);
    }

    private static bool IsUnder(string root, string path) =>
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == root.Length ||
         path[root.Length] == Path.DirectorySeparatorChar ||
         path[root.Length] == Path.AltDirectorySeparatorChar ||
         root.EndsWith(Path.DirectorySeparatorChar));
}
