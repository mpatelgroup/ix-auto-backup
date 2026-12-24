using IXAutoBackup.Core.Models;

namespace IXAutoBackup.Core.Scheduling;

public static class ScheduleEvaluator
{
    /// <summary>
    /// Returns true when a scheduled task should run at <paramref name="now"/>.
    /// <paramref name="lastRunLocal"/> is the last run time converted to local time.
    /// OnStartup tasks are handled once at application start, not by the periodic tick.
    /// </summary>
    public static bool IsDue(ScheduleConfig schedule, DateTime? lastRunLocal, DateTime now)
    {
        switch (schedule.Mode)
        {
            case ScheduleMode.EveryMinutes:
                if (lastRunLocal is null) return true;
                return now - lastRunLocal.Value >= TimeSpan.FromMinutes(Math.Max(1, schedule.IntervalMinutes));

            case ScheduleMode.EveryHours:
                if (lastRunLocal is null) return true;
                return now - lastRunLocal.Value >= TimeSpan.FromHours(Math.Max(1, schedule.IntervalHours));

            case ScheduleMode.Daily:
                if (!TryParseTime(schedule.DailyTime, out var time))
                    return false;
                if (lastRunLocal is null)
                    return now.TimeOfDay >= time;
                return lastRunLocal.Value.Date < now.Date && now.TimeOfDay >= time;

            default:
                return false;
        }
    }

    public static bool TryParseTime(string? text, out TimeSpan time)
    {
        time = default;
        if (!TimeSpan.TryParse(text, out var parsed))
            return false;
        if (parsed < TimeSpan.Zero || parsed >= TimeSpan.FromDays(1))
            return false;
        time = parsed;
        return true;
    }
}
