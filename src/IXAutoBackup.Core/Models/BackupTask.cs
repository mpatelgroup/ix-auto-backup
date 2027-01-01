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

/// <summary>When "Check Data" verification runs automatically for a task.</summary>
public enum VerifyMode
{
    Never = 0,
    AfterEachRun = 1,
    Daily = 2,
    Weekly = 3
}

/// <summary>Report file format written after each run.</summary>
public enum ReportFormat
{
    None = 0,
    Html = 1,
    Csv = 2,
    Both = 3
}

/// <summary>Kind of remote destination a successful run is uploaded to.</summary>
public enum RemoteKind
{
    None = 0,
    S3 = 1,
    Ftp = 2
}

/// <summary>
/// Optional remote copy target: after a successful local run the backup is
/// also uploaded here. The local destination stays authoritative — Check Data
/// and self-healing always work against the local copy.
/// </summary>
public sealed class RemoteConfig
{
    public RemoteKind Kind { get; set; } = RemoteKind.None;

    /// <summary>S3 endpoint (empty = https://s3.{Region}.amazonaws.com) or FTP host[:port].</summary>
    public string Endpoint { get; set; } = "";

    /// <summary>S3 bucket name, or the remote root folder for FTP.</summary>
    public string Bucket { get; set; } = "";

    /// <summary>Optional key/folder prefix inside the bucket or FTP root.</summary>
    public string Prefix { get; set; } = "";

    /// <summary>S3 access key id, or FTP user name.</summary>
    public string AccessKey { get; set; } = "";

    /// <summary>S3 secret access key, or FTP password. Stored in tasks.json like the archive password.</summary>
    public string SecretKey { get; set; } = "";

    public string Region { get; set; } = "us-east-1";

    /// <summary>FTP only: use explicit TLS (FTPS).</summary>
    public bool UseSsl { get; set; } = true;

    public RemoteConfig Clone() => new()
    {
        Kind = Kind,
        Endpoint = Endpoint,
        Bucket = Bucket,
        Prefix = Prefix,
        AccessKey = AccessKey,
        SecretKey = SecretKey,
        Region = Region,
        UseSsl = UseSsl
    };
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

    /// <summary>Automatic "Check Data" verification (see <see cref="VerifyMode"/>).</summary>
    public VerifyMode Verify { get; set; } = VerifyMode.Never;

    /// <summary>Report file format written after each run.</summary>
    public ReportFormat Report { get; set; } = ReportFormat.Html;

    /// <summary>Optional remote copy target; <see cref="RemoteKind.None"/> = local only.</summary>
    public RemoteConfig Remote { get; set; } = new();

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
        MaxSpeedKBps = MaxSpeedKBps,
        Verify = Verify,
        Report = Report,
        Remote = (Remote ?? new RemoteConfig()).Clone()
    };
}
