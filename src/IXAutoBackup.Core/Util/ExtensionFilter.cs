using System.IO;

namespace IXAutoBackup.Core.Util;

/// <summary>
/// Matches file paths against a task's include/exclude extension lists.
///
/// Entries are separated by commas, semicolons or whitespace and may be
/// written as <c>txt</c>, <c>.txt</c> or <c>*.txt</c> — all normalize to the
/// same pattern. Matching is case-insensitive, supports multi-part extensions
/// (<c>.tar.gz</c>), and an exclusion always wins over an inclusion.
/// </summary>
public sealed class ExtensionFilter
{
    private static readonly char[] Separators = { ',', ';', ' ', '\t', '\r', '\n' };

    private readonly HashSet<string> _include;
    private readonly HashSet<string> _exclude;

    public ExtensionFilter(string? include, string? exclude)
    {
        _include = Parse(include);
        _exclude = Parse(exclude);
    }

    public bool HasInclude => _include.Count > 0;
    public bool HasExclude => _exclude.Count > 0;

    /// <summary>
    /// Canonical form of a single entry ("txt", "*.txt" and ".txt" all become
    /// ".txt"), or null when the token is not a usable extension pattern.
    /// Used by the task editor so the lists store normalized values.
    /// </summary>
    public static string? Normalize(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        var t = token.Trim();
        if (t.Contains('/') || t.Contains('\\') || t.Contains('?'))
            return null;

        t = t.TrimStart('*');          // "*.txt" -> ".txt"
        if (t.Length == 0 || t == "." || t == ".*")
            return null;               // "*", "*.*"
        if (t[0] != '.')
            t = "." + t;               // "txt"  -> ".txt"
        return t;
    }

    /// <summary>
    /// Normalized, de-duplicated entries of a raw list string — what the task
    /// editor uses to populate its include/exclude lists.
    /// </summary>
    public static IReadOnlyList<string> ParseEntries(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        foreach (var chunk in raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            var pattern = Normalize(chunk);
            if (pattern is not null && !result.Contains(pattern, StringComparer.OrdinalIgnoreCase))
                result.Add(pattern);
        }
        return result;
    }

    /// <summary>True when the file should be part of the backup.</summary>
    public bool Matches(string path)
    {
        if (_exclude.Count > 0 && MatchesAny(path, _exclude))
            return false;
        if (_include.Count > 0 && !MatchesAny(path, _include))
            return false;
        return true;
    }

    private static bool MatchesAny(string path, HashSet<string> patterns)
    {
        var name = Path.GetFileName(path);
        foreach (var pattern in patterns)
        {
            // Patterns always start with '.', so a plain suffix test cannot
            // match mid-name (".txt" never matches "a.xtxt").
            if (name.EndsWith(pattern, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static HashSet<string> Parse(string? raw)
    {
        var patterns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(raw))
            return patterns;

        foreach (var chunk in raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            var pattern = Normalize(chunk);
            if (pattern is not null)
                patterns.Add(pattern);
        }
        return patterns;
    }
}
