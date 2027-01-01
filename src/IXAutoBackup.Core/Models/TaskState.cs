namespace IXAutoBackup.Core.Models;

public sealed class FileMeta
{
    public long Size { get; set; }
    public long MTimeUtcTicks { get; set; }

    /// <summary>FILE_ATTRIBUTE_ARCHIVE at scan time (used by "Use archive attributes").</summary>
    public bool ArchiveSet { get; set; }

    public bool Matches(FileMeta other) =>
        Size == other.Size && MTimeUtcTicks == other.MTimeUtcTicks;
}

public sealed class TaskState
{
    public Dictionary<string, FileMeta> FullSnapshot { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, FileMeta> LastRunSnapshot { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime? LastRunUtc { get; set; }
    public string LastResult { get; set; } = "";

    /// <summary>When automatic verification last ran (drives Daily/Weekly schedules).</summary>
    public DateTime? LastVerifyUtc { get; set; }

    /// <summary>
    /// JSON deserialization creates dictionaries with the default (case-sensitive)
    /// comparer; rebuild them case-insensitive so Windows paths match reliably.
    /// </summary>
    public void Normalize()
    {
        var full = FullSnapshot ?? new Dictionary<string, FileMeta>();
        FullSnapshot = new Dictionary<string, FileMeta>(full, StringComparer.OrdinalIgnoreCase);
        var last = LastRunSnapshot ?? new Dictionary<string, FileMeta>();
        LastRunSnapshot = new Dictionary<string, FileMeta>(last, StringComparer.OrdinalIgnoreCase);
        LastResult ??= "";
    }
}
