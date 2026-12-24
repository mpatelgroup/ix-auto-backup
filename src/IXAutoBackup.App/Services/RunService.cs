using IXAutoBackup.Core.Engine;
using IXAutoBackup.Core.Models;

namespace IXAutoBackup.App.Services;

/// <summary>
/// Runs backups sequentially and raises log/status events.
/// All public methods must be called from the UI thread; events are then
/// raised on the UI thread as well (the engine work itself runs on a
/// background thread via Task.Run).
/// </summary>
public sealed class RunService
{
    private readonly BackupEngine _engine = new();
    private readonly HashSet<Guid> _running = new();
    private readonly Dictionary<Guid, RunHandle> _handles = new();

    public event Action<string>? Log;
    public event Action<BackupTask>? StatusChanged;

    /// <summary>
    /// Raised from the worker thread while a backup runs, roughly once per
    /// completed percent. Handlers must marshal to the UI thread themselves.
    /// </summary>
    public event Action<BackupTask, BackupProgress>? Progress;

    public bool IsRunning(Guid taskId) => _running.Contains(taskId);

    /// <summary>True while any task is executing — gates update restarts.</summary>
    public bool AnyRunning => _running.Count > 0;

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
        try
        {
            Log?.Invoke($"[{task.Name}] Starting {task.Type.ToString().ToLowerInvariant()} backup...");
            var result = await Task.Run(() => _engine.Run(
                task,
                m => Log?.Invoke($"[{task.Name}] {m}"),
                handle,
                progress: p => Progress?.Invoke(task, p)));
            Log?.Invoke($"[{task.Name}] {result.Message}");
            return result;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"[{task.Name}] Unexpected error: {ex.Message}");
            return null;
        }
        finally
        {
            _handles.Remove(task.Id);
            _running.Remove(task.Id);
            handle.Dispose();
            StatusChanged?.Invoke(task);
        }
    }

    public async Task RunAllAsync(IEnumerable<BackupTask> tasks)
    {
        foreach (var task in tasks)
            await RunAsync(task);
    }
}
