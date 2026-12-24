using System.ComponentModel;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.Scheduling;
using IXAutoBackup.Core.State;
using IXAutoBackup.Core.Util;

namespace IXAutoBackup.App.ViewModels;

public sealed class TaskRow : INotifyPropertyChanged
{
    public BackupTask Task { get; }

    public TaskRow(BackupTask task)
    {
        Task = task;
        Refresh();
    }

    public string Name => Task.Name;

    public string Group => string.IsNullOrWhiteSpace(Task.Group) ? "-" : Task.Group;

    public string Type => Task.Type.ToString();

    public string ScheduleText => Task.Schedule.Mode switch
    {
        ScheduleMode.Manual => "Manual",
        ScheduleMode.EveryMinutes => $"Every {Math.Max(1, Task.Schedule.IntervalMinutes)} min",
        ScheduleMode.EveryHours => $"Every {Math.Max(1, Task.Schedule.IntervalHours)} h",
        ScheduleMode.Daily => $"Daily at {Task.Schedule.DailyTime}",
        ScheduleMode.OnStartup => "At startup",
        _ => "Manual"
    };

    public string SourcesText => Task.Sources.Count switch
    {
        0 => "-",
        1 => Shorten(Task.Sources[0]),
        _ => $"{Task.Sources.Count} folders"
    };

    public string DestinationText => string.IsNullOrWhiteSpace(Task.Destination)
        ? "-"
        : Shorten(Task.Destination);

    private string _status = "Idle";
    public string Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            // A finished run clears its progress; a resume must keep it. A
            // paused run shows no speed because nothing is moving.
            if (value == "Idle")
                Percent = 0;
            if (value is "Idle" or "Paused")
                SpeedBps = 0;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        }
    }

    private int _percent;
    /// <summary>Completion of the current run, 0-100.</summary>
    public int Percent
    {
        get => _percent;
        set
        {
            var clamped = Math.Clamp(value, 0, 100);
            if (_percent == clamped) return;
            _percent = clamped;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Percent)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        }
    }

    /// <summary>Status as shown in the grid, e.g. "Running 45%".</summary>
    public string StatusText => Status switch
    {
        "Running..." => $"Running {Percent}%",
        "Paused" => $"Paused {Percent}%",
        _ => Status
    };

    private long _speedBps;
    /// <summary>Live copy speed of the current run in bytes per second, 0 when idle.</summary>
    public long SpeedBps
    {
        get => _speedBps;
        set
        {
            if (_speedBps == value) return;
            _speedBps = Math.Max(0, value);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SpeedBps)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SpeedText)));
        }
    }

    /// <summary>Speed for display, e.g. "12.4 MB/s"; empty when there is none.</summary>
    public string SpeedText => SpeedBps > 0 ? $"{PathUtil.FormatBytes(SpeedBps)}/s" : "";

    private string _lastRun = "-";
    public string LastRun
    {
        get => _lastRun;
        set
        {
            if (_lastRun == value) return;
            _lastRun = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LastRun)));
        }
    }

    public void Refresh()
    {
        try
        {
            var state = StateStore.Load(StateStore.GetTaskDir(Task));
            LastRun = state.LastRunUtc is { } utc
                ? utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                : "-";
        }
        catch
        {
            LastRun = "-";
        }

        foreach (var prop in new[]
                 {
                     nameof(Name), nameof(Group), nameof(Type), nameof(ScheduleText),
                     nameof(SourcesText), nameof(DestinationText)
                 })
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
        }
    }

    private static string Shorten(string path)
    {
        const int max = 42;
        if (path.Length <= max)
            return path;
        return "..." + path[^(max - 3)..];
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
