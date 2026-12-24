using System.IO.Compression;
using IXAutoBackup.Core.Encryption;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.State;
using IXAutoBackup.Core.Util;

namespace IXAutoBackup.Core.Verification;

/// <summary>Result of a destination integrity check ("Check Data").</summary>
public sealed class DataCheckResult
{
    public bool Success { get; set; }

    /// <summary>Files the state records as backed up — what should be found.</summary>
    public int Expected { get; set; }

    /// <summary>Recorded files found in the destination with a matching size.</summary>
    public int Present { get; set; }

    public int Missing { get; set; }
    public int SizeMismatch { get; set; }

    /// <summary>Archives that could not be read at all (wrong password, corruption).</summary>
    public int Errors { get; set; }

    /// <summary>Destination files the state does not record (informational).</summary>
    public int Extra { get; set; }

    /// <summary>Source files new or changed since the last run — what the next run would copy.</summary>
    public int PendingChanges { get; set; }

    public long BytesPresent { get; set; }
    public string Location { get; set; } = "";
    public string Message { get; set; } = "";
    public List<string> Problems { get; } = new();
}

/// <summary>
/// Verifies that the destination still holds every file the task's state
/// says was backed up, at the recorded size. Works against plain run folders
/// (dated folders, the fixed "backup" folder or the "mirror" folder) and
/// against ZIP / encrypted .ixb archives — encrypted archives are decrypted
/// to a temporary file first, exactly like the extractor, so the check never
/// needs the destination to be seekable. Also reports how many source files
/// changed since the last run, so the user can see what the next run would copy.
/// </summary>
public static class DataChecker
{
    private const int MaxProblems = 50;

    public static DataCheckResult Check(BackupTask task, Action<string>? log = null)
    {
        var result = new DataCheckResult();
        var taskDir = StateStore.GetTaskDir(task);
        if (!Directory.Exists(taskDir))
        {
            result.Message = "No backup data found — this task has never run.";
            return result;
        }

        var state = StateStore.Load(taskDir);

        // ---- expected: every file any snapshot records, with its recorded sizes ----
        // A file can legitimately exist at two sizes (an older full copy plus the
        // latest run), so each destination path accepts the union of both.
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

        var expected = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
        var unmapped = 0;
        void AddExpected(Dictionary<string, FileMeta> snapshot)
        {
            foreach (var kv in snapshot)
            {
                var root = roots.FirstOrDefault(r => IsUnder(r, kv.Key));
                if (root is null)
                {
                    unmapped++; // source folder no longer part of the task
                    continue;
                }
                var rel = PathUtil.EntryPath(root, kv.Key, multiple);
                if (!expected.TryGetValue(rel, out var sizes))
                    expected[rel] = sizes = new HashSet<long>();
                sizes.Add(kv.Value.Size);
            }
        }
        AddExpected(state.FullSnapshot);
        AddExpected(state.LastRunSnapshot);

        if (expected.Count == 0)
        {
            result.Message = unmapped > 0
                ? $"Cannot check: none of the {unmapped} recorded file(s) map to the task's current source folders."
                : "No backup data recorded yet — run the task first.";
            return result;
        }
        if (unmapped > 0)
            AddProblem(result, $"{unmapped} recorded file(s) skipped — their source folder is no longer part of the task.");

        result.Expected = expected.Count;
        log?.Invoke($"Checking {expected.Count} recorded file(s) against the destination...");

        // ---- gather what the destination actually holds ----
        var found = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);

        if (task.Type != BackupType.Mirror && (task.Compress || task.Encrypt))
            CheckArchives(task, taskDir, expected, found, result, log);
        else
            CheckFolders(taskDir, expected, found, result, log);

        // ---- compare recorded state against what was found ----
        foreach (var kv in expected)
        {
            if (!found.TryGetValue(kv.Key, out var sizes))
            {
                result.Missing++;
                AddProblem(result, $"MISSING  {kv.Key}");
            }
            else if (sizes.Overlaps(kv.Value))
            {
                result.Present++;
                result.BytesPresent += kv.Value.First(sizes.Contains);
            }
            else
            {
                result.SizeMismatch++;
                var want = string.Join(" or ", kv.Value.Select(PathUtil.FormatBytes));
                var got = string.Join(", ", sizes.Select(PathUtil.FormatBytes));
                AddProblem(result, $"SIZE     {kv.Key} (expected {want}, found {got})");
            }
        }
        result.Extra = found.Keys.Count(k => !expected.ContainsKey(k));

        // ---- what would the next run copy? ----
        result.PendingChanges = CountPending(task, state);

        result.Success = result.Errors == 0
                         && result.Missing == 0
                         && result.SizeMismatch == 0
                         && result.Present == result.Expected;

        var pendingNote = state.LastRunUtc is null
            ? ""
            : result.PendingChanges > 0
                ? $" {result.PendingChanges} source file(s) changed since the last run."
                : " Source matches the last run.";
        var extraNote = result.Extra > 0
            ? $" {result.Extra} extra file(s) in the destination (not a problem)."
            : "";

        result.Message = result.Success
            ? $"OK — all {result.Present} recorded file(s) verified ({PathUtil.FormatBytes(result.BytesPresent)}) in {result.Location}.{extraNote}{pendingNote}"
            : $"PROBLEM — {result.Present} of {result.Expected} verified: " +
              $"{result.Missing} missing, {result.SizeMismatch} wrong size, {result.Errors} unreadable archive(s).{pendingNote}";
        if (!result.Success && result.Expected > 0 && result.Missing == result.Expected)
            result.Message += " The destination holds NONE of the recorded files — they were removed outside the app " +
                              "(cloud-sync cleanup, manual delete or drive change). Check the recycle bin / OneDrive " +
                              "online recycle bin, then run the task to copy everything back.";
        log?.Invoke(result.Message);
        return result;
    }

    /// <summary>Every direct subfolder of the task dir: dated runs, "backup", "mirror".</summary>
    private static void CheckFolders(
        string taskDir,
        Dictionary<string, HashSet<long>> expected,
        Dictionary<string, HashSet<long>> found,
        DataCheckResult result,
        Action<string>? log)
    {
        result.Location = taskDir;
        var dirs = Directory.GetDirectories(taskDir);
        var files = 0;

        // Do NOT skip reparse points here: OneDrive "free up space" turns backed-up
        // files into cloud placeholders, which still count as present data.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = 0
        };

        foreach (var dir in dirs)
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", options))
            {
                try
                {
                    var rel = Path.GetRelativePath(dir, file);
                    if (!found.TryGetValue(rel, out var sizes))
                        found[rel] = sizes = new HashSet<long>();
                    sizes.Add(new FileInfo(file).Length);
                    files++;
                }
                catch { /* vanished or locked mid-check */ }
            }
        }
        log?.Invoke($"Found {files} file(s) in {dirs.Length} destination folder(s).");
    }

    private static void CheckArchives(
        BackupTask task,
        string taskDir,
        Dictionary<string, HashSet<long>> expected,
        Dictionary<string, HashSet<long>> found,
        DataCheckResult result,
        Action<string>? log)
    {
        var pattern = task.Encrypt ? "*.ixb" : "*.zip";
        var archives = Directory.GetFiles(taskDir, pattern)
            .OrderBy(f => File.GetLastWriteTimeUtc(f)) // newest first: early exit below
            .ToList();
        result.Location = archives.Count > 0
            ? string.Join(", ", archives.Select(Path.GetFileName))
            : taskDir;

        if (archives.Count == 0)
        {
            result.Errors++;
            AddProblem(result, $"No {pattern} archive found in {taskDir}");
            log?.Invoke($"No {pattern} archive found in {taskDir}.");
            return;
        }

        foreach (var archive in archives)
        {
            try
            {
                foreach (var (name, size) in ReadArchiveEntries(archive, task.Password, log))
                {
                    var rel = name.Replace('/', Path.DirectorySeparatorChar);
                    if (!found.TryGetValue(rel, out var sizes))
                        found[rel] = sizes = new HashSet<long>();
                    sizes.Add(size);
                }
                // Dated histories can hold many archives; once every recorded file
                // is accounted for, older ones cannot change the verdict.
                if (found.Count > 0 && expected.All(kv =>
                        found.TryGetValue(kv.Key, out var s) && s.Overlaps(kv.Value)))
                    break;
            }
            catch (Exception ex)
            {
                result.Errors++;
                AddProblem(result, $"ERROR    {Path.GetFileName(archive)}: {ex.Message}");
                log?.Invoke($"  ERROR {Path.GetFileName(archive)}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Reads the entry list (name + uncompressed size) of a ZIP or .ixb archive.
    /// Encrypted archives are decrypted to a temporary file first because
    /// ZipArchive needs a seekable stream to read the central directory.
    /// </summary>
    private static List<(string Name, long Size)> ReadArchiveEntries(
        string archivePath, string password, Action<string>? log)
    {
        string? temp = null;
        try
        {
            using (var file = File.OpenRead(archivePath))
            {
                if (EncryptedArchive.IsEncryptedStream(file))
                {
                    if (string.IsNullOrEmpty(password))
                        throw new InvalidOperationException("archive is encrypted but no password is set");
                    log?.Invoke($"  Decrypting {Path.GetFileName(archivePath)} for verification...");
                    temp = Path.Combine(Path.GetTempPath(), $"ixab-check-{Guid.NewGuid():N}.tmp");
                    using (var crypto = EncryptedArchive.CreateDecryptionStream(file, password))
                    using (var output = File.Create(temp))
                        crypto.CopyTo(output, 1 << 20);
                }
            }

            var entries = new List<(string, long)>();
            using (var stream = File.OpenRead(temp ?? archivePath))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false))
            {
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                        continue; // directory entry
                    entries.Add((entry.FullName, entry.Length));
                }
            }
            return entries;
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); } catch { /* best effort */ }
            }
        }
    }

    /// <summary>Source files the next run would copy (new or changed since the last run).</summary>
    private static int CountPending(BackupTask task, TaskState state)
    {
        var filter = new ExtensionFilter(task.IncludeExtensions, task.ExcludeExtensions);
        var archiveMode = task.UseArchiveAttributes &&
                          task.Type is BackupType.Incremental or BackupType.Differential;
        var pending = 0;

        foreach (var s in task.Sources)
        {
            string root;
            try
            {
                if (string.IsNullOrWhiteSpace(s) || !Directory.Exists(s)) continue;
                root = Path.GetFullPath(s);
            }
            catch { continue; }

            foreach (var file in PathUtil.EnumerateFiles(root, task.IncludeSubdirs))
            {
                if (!filter.Matches(file)) continue;
                try
                {
                    var info = new FileInfo(file);
                    var meta = new FileMeta
                    {
                        Size = info.Length,
                        MTimeUtcTicks = info.LastWriteTimeUtc.Ticks,
                        ArchiveSet = (info.Attributes & FileAttributes.Archive) != 0
                    };
                    if (!state.LastRunSnapshot.TryGetValue(file, out var old))
                        pending++; // brand-new file
                    else if (archiveMode ? meta.ArchiveSet : !old.Matches(meta))
                        pending++; // changed since the last run
                }
                catch { /* vanished or locked mid-scan */ }
            }
        }
        return pending;
    }

    private static bool IsUnder(string root, string path) =>
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == root.Length ||
         path[root.Length] == Path.DirectorySeparatorChar ||
         path[root.Length] == Path.AltDirectorySeparatorChar ||
         root.EndsWith(Path.DirectorySeparatorChar));

    private static void AddProblem(DataCheckResult result, string line)
    {
        if (result.Problems.Count < MaxProblems)
            result.Problems.Add(line);
    }
}
