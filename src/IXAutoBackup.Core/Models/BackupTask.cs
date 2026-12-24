namespace IXAutoBackup.Core.Models;

public enum BackupType
{
    Full = 0,
    Incremental = 1,
    Differential = 2,
    Mirror = 3
}

public enum ScheduleMode
{
    Manual = 0,
    EveryMinutes = 1,
    EveryHours = 2,
    Daily = 3,
    OnStartup = 4
}

public sealed class ScheduleConfig
{
    public ScheduleMode Mode { get; set; } = ScheduleMode.Manual;
    public int IntervalMinutes { get; set; } = 60;
    public int IntervalHours { get; set; } = 6;
    public string DailyTime { get; set; } = "02:00";
}

public sealed class BackupTask
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "New backup task";
    public List<string> Sources { get; set; } = new();
    public string Destination { get; set; } = "";
    public BackupType Type { get; set; } = BackupType.Full;
    public ScheduleConfig Schedule { get; set; } = new();
    public bool Compress { get; set; }
    public bool Encrypt { get; set; }
    public string Password { get; set; } = "";
    public bool MirrorDelete { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public string Group { get; set; } = "";

    /// <summary>Recurse into source subfolders (Cobian's "Include subdirectories").</summary>
    public bool IncludeSubdirs { get; set; } = true;

    /// <summary>Write each run to a new dated folder instead of overwriting one folder.</summary>
    public bool SeparatedBackups { get; set; } = true;

    /// <summary>
    /// Detect changes with the FILE_ATTRIBUTE_ARCHIVE bit instead of the
    /// size/mtime snapshot (Cobian's "Use archive attributes").
    /// </summary>
    public bool UseArchiveAttributes { get; set; }

    /// <summary>
    /// Read files through a Volume Shadow Copy. Requires administrator rights;
    /// the checkbox is disabled in the UI until that is implemented.
    /// </summary>
    public bool UseVss { get; set; }

    /// <summary>
    /// Comma/semicolon separated extensions to back up (e.g. ".docx;.pdf").
    /// Empty means every file. See <see cref="Util.ExtensionFilter"/>.
    /// </summary>
    public string IncludeExtensions { get; set; } = "";

    /// <summary>
    /// Comma/semicolon separated extensions to skip (e.g. ".tmp;*.bak").
    /// Empty means none. Always wins over <see cref="IncludeExtensions"/>.
    /// </summary>
    public string ExcludeExtensions { get; set; } = "";

    /// <summary>
    /// Optional copy speed cap in KB/s (0 = unlimited). The engine sleeps
    /// between 1 MB chunks to stay under it, so a scheduled backup does not
    /// saturate the disk or the network.
    /// </summary>
    public int MaxSpeedKBps { get; set; }

    /// <summary>
    /// Independent copy with a fresh <see cref="Id"/> — lists and the schedule
    /// are deep-copied so editing the clone never touches the original.
    /// </summary>
    public BackupTask Clone() => new()
    {
        Id = Guid.NewGuid(),
        Name = Name,
        Sources = new List<string>(Sources),
        Destination = Destination,
        Type = Type,
        Schedule = new ScheduleConfig
        {
            Mode = Schedule.Mode,
            IntervalMinutes = Schedule.IntervalMinutes,
            IntervalHours = Schedule.IntervalHours,
            DailyTime = Schedule.DailyTime
        },
        Compress = Compress,
        Encrypt = Encrypt,
        Password = Password,
        MirrorDelete = MirrorDelete,
        Enabled = Enabled,
        Group = Group,
        IncludeSubdirs = IncludeSubdirs,
        SeparatedBackups = SeparatedBackups,
        UseArchiveAttributes = UseArchiveAttributes,
        UseVss = UseVss,
        IncludeExtensions = IncludeExtensions,
        ExcludeExtensions = ExcludeExtensions,
        MaxSpeedKBps = MaxSpeedKBps
    };
}
