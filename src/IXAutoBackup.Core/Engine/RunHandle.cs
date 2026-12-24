namespace IXAutoBackup.Core.Engine;

/// <summary>
/// Per-run control handle: lets the caller cancel a running backup and
/// pause/resume it. The engine polls the handle between file chunks, so
/// Stop is responsive even on large files and Pause takes effect mid-file.
/// </summary>
public sealed class RunHandle : IDisposable
{
    private readonly ManualResetEventSlim _gate = new(initialState: true);
    private readonly CancellationTokenSource _cts = new();

    public bool IsPaused { get; private set; }

    public bool IsCancelRequested => _cts.IsCancellationRequested;

    public void Pause()
    {
        if (IsPaused) return;
        IsPaused = true;
        _gate.Reset();
    }

    public void Resume()
    {
        if (!IsPaused) return;
        IsPaused = false;
        _gate.Set();
    }

    public void Cancel() => _cts.Cancel();

    /// <summary>Blocks while paused; throws <see cref="OperationCanceledException"/> if cancelled.</summary>
    public void WaitIfPaused()
    {
        _cts.Token.ThrowIfCancellationRequested();
        if (_gate.IsSet) return;
        _gate.Wait(_cts.Token);
    }

    public void Dispose()
    {
        _gate.Dispose();
        _cts.Dispose();
    }
}
