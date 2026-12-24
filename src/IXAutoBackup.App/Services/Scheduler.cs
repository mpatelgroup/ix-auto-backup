using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.Scheduling;
using IXAutoBackup.Core.State;

namespace IXAutoBackup.App.Services;

public static class Scheduler
{
    /// <summary>Called once at application start for "When app starts" tasks.</summary>
    public static void RunStartupTasks()
    {
        LicenseGate.Refresh();
        if (LicenseGate.Status.IsLocked)
            return;
        foreach (var task in AppServices.Tasks.Tasks.Where(t =>
                     t.Enabled && t.Schedule.Mode == ScheduleMode.OnStartup))
        {
            _ = AppServices.Run.RunAsync(task);
        }
    }

    /// <summary>Called periodically (every 30 s) from the UI thread.</summary>
    public static void Tick()
    {
        LicenseGate.Refresh();
        if (LicenseGate.Status.IsLocked)
            return;
        var now = DateTime.Now;
        foreach (var task in AppServices.Tasks.Tasks)
        {
            if (!task.Enabled)
                continue;
            if (AppServices.Run.IsRunning(task.Id))
                continue;
            if (!ScheduleEvaluator.IsDue(task.Schedule, LastRunLocal(task), now))
                continue;
            _ = AppServices.Run.RunAsync(task);
        }
    }

    private static DateTime? LastRunLocal(BackupTask task)
    {
        try
        {
            var state = StateStore.Load(StateStore.GetTaskDir(task));
            return state.LastRunUtc?.ToLocalTime();
        }
        catch
        {
            return null;
        }
    }
}
