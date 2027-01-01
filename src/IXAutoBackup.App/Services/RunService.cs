using IXAutoBackup.Core.Engine;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.Remote;
using IXAutoBackup.Core.Reporting;
using IXAutoBackup.Core.State;
using IXAutoBackup.Core.Util;
using IXAutoBackup.Core.Verification;

namespace IXAutoBackup.App.Services;

/// <summary>
/// Runs backups sequentially and raises log/status events.
/// All public methods must be called from the UI thread; events are then
/// raised on the UI thread as well (the engine work itself runs on a
/// background thread via Task.Run).
///
/// After every finished run the post-run pipeline runs: scheduled
/// verification ("Check Data"), remote upload and the run report — then any
/// problem is surfaced through <see cref="Failed"/> as a tray notification.
/// </summary>
public sealed class RunService
{
    private readonly BackupEngine _engine = new();
    private readonly HashSet<Guid> _running = new();
    private readonly Dictionary<Guid, RunHandle> _handles = new();
    private readonly HashSet<Guid> _verifying = new();

    public event Action<string>? Log;
    public event Action<BackupTask>? StatusChanged;

    /// <summary>
    /// Raised from the worker thread while a backup runs, roughly once per
    /// completed percent. Handlers must marshal to the UI thread themselves.
    /// </summary>
    public event Action<BackupTask, BackupProgress>? Progress;

    /// <summary>
    /// Something went wrong for a task — failed run, failed verification or
    /// failed remote upload. Raised on the UI thread; used for the tray
    /// notification.
    /// </summary>
    public event Action<BackupTask, string>? Failed;

    public bool IsRunning(Guid taskId) => _running.Contains(taskId);

    /// <summary>True while any task is executing — gates update restarts.</summary>
    public bool AnyRunning => _running.Count > 0;

    /// <summary>True while a task's automatic verification is running.</summary>
    public bool IsVerifying(Guid taskId) => _verifying.Contains(taskId);

    public bool IsPaused(Guid taskId) =>
        _handles.TryGetValue(taskId, out var handle) && handle.IsPaused;

    /// <summary>Emit a log line from outside the run loop (e.g. repository errors).</summary>
    public void EmitLog(string message) => Log?.Invoke(message);

    public void Pause(BackupTask task)
    {
        if (!_handles.TryGetValue(task.Id, out var handle) || handle.IsPaused)
            return;
        handle.Pause();
        Log?.Invoke($"[{task.Name}] Paused (current file finishes first).");
        StatusChanged?.Invoke(task);
    }

    public void Resume(BackupTask task)
    {
        if (!_handles.TryGetValue(task.Id, out var handle) || !handle.IsPaused)
            return;
        handle.Resume();
        Log?.Invoke($"[{task.Name}] Resumed.");
        StatusChanged?.Invoke(task);
    }

    public void Cancel(BackupTask task)
    {
        if (!_handles.TryGetValue(task.Id, out var handle))
            return;
        Log?.Invoke($"[{task.Name}] Stop requested — aborting after the current chunk...");
        handle.Cancel();
        StatusChanged?.Invoke(task);
    }

    public async Task<BackupResult?> RunAsync(BackupTask task)
    {
        if (!_running.Add(task.Id))
            return null;
        var handle = new RunHandle();
        _handles[task.Id] = handle;
        StatusChanged?.Invoke(task);
        BackupResult? result;
        try
        {
            Log?.Invoke($"[{task.Name}] Starting {task.Type.ToString().ToLowerInvariant()} backup...");
            result = await Task.Run(() => _engine.Run(
                task,
                m => Log?.Invoke($"[{task.Name}] {m}"),
                handle,
                progress: p => Progress?.Invoke(task, p)));
            Log?.Invoke($"[{task.Name}] {result.Message}");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"[{task.Name}] Unexpected error: {ex.Message}");
            Failed?.Invoke(task, "Unexpected error: " + ex.Message);
            return null;
        }
        finally
        {
            _handles.Remove(task.Id);
            _running.Remove(task.Id);
            handle.Dispose();
            StatusChanged?.Invoke(task);
        }

        // ---- post-run pipeline: verify → upload → report → notify ----
        // A user-cancelled run has no report, no upload and no notification.
        if (result.Message == "Backup cancelled.")
            return result;

        DataCheckResult? check = null;
        UploadResult? upload = null;
        try
        {
            if (task.Verify == VerifyMode.AfterEachRun && result.Success)
                check = await VerifyCoreAsync(task);

            if (task.Remote.Kind != RemoteKind.None && result.Success && !string.IsNullOrWhiteSpace(result.OutputPath))
            {
                Log?.Invoke($"[{task.Name}] Uploading to remote destination...");
                upload = await RemoteUploader.UploadAsync(task.Remote, result.OutputPath,
                    UploadKey(task, result), m => Log?.Invoke($"[{task.Name}] {m}"));
            }

            // Reports cover failed runs too — that is when they are read.
            if (task.Report != ReportFormat.None)
                RunReport.Write(task, result, check, upload, ReportDir(task),
                    m => Log?.Invoke($"[{task.Name}] {m}"));

            if (!result.Success)
                Failed?.Invoke(task, result.Message);
            else if (check is { Success: false })
                Failed?.Invoke(task, "Verification failed — " + check.Message);
            else if (upload is { Success: false })
                Failed?.Invoke(task, "Remote upload failed — " + upload.Message);
        }
        catch (Exception ex)
        {
            // Post-run work must never lose the run result itself.
            Log?.Invoke($"[{task.Name}] Post-run step failed: {ex.Message}");
            Failed?.Invoke(task, "Post-run step failed: " + ex.Message);
        }
        return result;
    }

    /// <summary>
    /// Runs "Check Data" for a task on demand (scheduler for Daily/Weekly,
    /// tray/menu later). Notifies through <see cref="Failed"/> on problems.
    /// </summary>
    public async Task<DataCheckResult?> VerifyAsync(BackupTask task)
    {
        if (!_verifying.Add(task.Id))
            return null;
        try
        {
            var check = await VerifyCoreAsync(task);
            if (!check.Success)
                Failed?.Invoke(task, "Verification failed — " + check.Message);
            return check;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"[{task.Name}] Verification failed: {ex.Message}");
            Failed?.Invoke(task, "Verification failed: " + ex.Message);
            return null;
        }
        finally
        {
            _verifying.Remove(task.Id);
        }
    }

    /// <summary>The actual scan; records LastVerifyUtc so Daily/Weekly stay due once.</summary>
    private async Task<DataCheckResult> VerifyCoreAsync(BackupTask task)
    {
        Log?.Invoke($"[{task.Name}] Verifying backup data (Check Data)...");
        var check = await Task.Run(() =>
            DataChecker.Check(task, m => Log?.Invoke($"[{task.Name}] {m}")));
        try
        {
            var taskDir = StateStore.GetTaskDir(task);
            var state = StateStore.Load(taskDir);
            state.LastVerifyUtc = DateTime.UtcNow;
            StateStore.Save(taskDir, state);
        }
        catch { /* the check result itself is more important */ }
        return check;
    }

    public async Task RunAllAsync(IEnumerable<BackupTask> tasks)
    {
        foreach (var task in tasks)
            await RunAsync(task);
    }

    /// <summary>Reports live in &lt;task folder&gt;\reports\, next to the backup data.</summary>
    public static string ReportDir(BackupTask task) =>
        Path.Combine(StateStore.GetTaskDir(task), "reports");

    /// <summary>Remote key: task folder / run folder or archive name.</summary>
    private static string UploadKey(BackupTask task, BackupResult result)
    {
        var output = result.OutputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(output);
        if (string.IsNullOrEmpty(name))
            name = "backup";
        return $"{PathUtil.SanitizeFileName(task.Name)}/{name}";
    }
}
