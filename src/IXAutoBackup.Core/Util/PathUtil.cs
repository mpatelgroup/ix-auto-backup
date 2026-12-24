using System.Text;

namespace IXAutoBackup.Core.Util;

public static class PathUtil
{
    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        var trimmed = sb.ToString().Trim().TrimEnd('.');
        return string.IsNullOrEmpty(trimmed) ? "backup" : trimmed;
    }

    public static IEnumerable<string> EnumerateFiles(string root, bool includeSubdirs = true)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = includeSubdirs,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false
        };
        return Directory.EnumerateFiles(root, "*", options);
    }

    /// <summary>
    /// Path of a file relative to its source root. When multiple source roots
    /// are used, the root folder name is prefixed to avoid collisions.
    /// </summary>
    public static string EntryPath(string root, string file, bool includeRootName)
    {
        var relative = Path.GetRelativePath(root, file);
        if (!includeRootName)
            return relative;
        var leaf = SanitizeFileName(Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        if (string.IsNullOrEmpty(leaf))
            leaf = "root";
        return Path.Combine(leaf, relative);
    }

    public static string UniqueName(string dir, string name)
    {
        if (!File.Exists(Path.Combine(dir, name)) && !Directory.Exists(Path.Combine(dir, name)))
            return name;
        for (var i = 1; ; i++)
        {
            var candidate = $"{name}_{i}";
            if (!File.Exists(Path.Combine(dir, candidate)) && !Directory.Exists(Path.Combine(dir, candidate)))
                return candidate;
        }
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} {units[unit]}" : $"{value:0.##} {units[unit]}";
    }
}
