using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace IXAutoBackup.Core.Updating;

/// <summary>Details of a newer release found on GitHub.</summary>
public sealed class UpdateInfo
{
    public Version Version { get; init; } = new(0, 0, 0);
    public string Tag { get; init; } = "";
    public string Notes { get; init; } = "";
    public string AssetName { get; init; } = "";
    public string DownloadUrl { get; init; } = "";
    public long AssetSize { get; init; }

    /// <summary>Lowercase hex SHA-256 from the release asset's digest, when GitHub provides one.</summary>
    public string? Sha256 { get; init; }
    public DateTime PublishedUtc { get; init; }
}

/// <summary>
/// Checks the project's GitHub Releases for a newer version of the app.
/// Release assets are named IXAutoBackup-x64.exe / IXAutoBackup-x86.exe so
/// every installed machine downloads the build matching its architecture.
/// </summary>
public static class GitHubUpdater
{
    public const string RepoOwner = "mpatelgroup";
    public const string RepoName = "ix-auto-backup";

    public static string ReleasesPageUrl => $"https://github.com/{RepoOwner}/{RepoName}/releases";
    public static string LatestReleaseApiUrl =>
        $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    /// <summary>Version of the running app (0.0.0 when not hosted by the app).</summary>
    public static Version CurrentVersion =>
        Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>"x64" or "x86" for this process — arm64 runs the x64 build.</summary>
    public static string CurrentArch() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X86 => "x86",
        _ => "x64"
    };

    /// <summary>True when a release tag ("v1.2.0") is strictly newer than the installed version.</summary>
    public static bool IsNewer(string? tag, Version current) =>
        TryParseVersion(tag, out var v) && v > current;

    /// <summary>
    /// Parses "v1.2.0" / "1.2.0" / "1.2.0-beta" into a <see cref="Version"/>.
    /// Prerelease and build-metadata suffixes are ignored.
    /// </summary>
    public static bool TryParseVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag))
            return false;
        var t = tag.Trim();
        if (t.StartsWith('v') || t.StartsWith('V'))
            t = t[1..];
        var cut = t.IndexOfAny(new[] { '-', '+' });
        if (cut >= 0)
            t = t[..cut];
        return Version.TryParse(t, out version!);
    }

    /// <summary>
    /// Parses a GitHub "latest release" payload. Returns null when the release
    /// is not newer than <paramref name="current"/>; a newer release without a
    /// matching asset still returns an <see cref="UpdateInfo"/> whose
    /// <see cref="UpdateInfo.DownloadUrl"/> is empty (callers then fall back to
    /// the releases page).
    /// </summary>
    public static UpdateInfo? ParseRelease(string json, string arch, Version? current = null)
    {
        current ??= CurrentVersion;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("tag_name", out var tagEl))
            return null;
        var tag = tagEl.GetString();
        if (!TryParseVersion(tag, out var version) || version <= current)
            return null;

        var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
        var published = root.TryGetProperty("published_at", out var pub) &&
                        DateTime.TryParse(pub.GetString(), null,
                            System.Globalization.DateTimeStyles.AdjustToUniversal, out var publishedUtc)
            ? publishedUtc
            : DateTime.MinValue;

        // Pick the asset for this architecture; missing asset is not fatal.
        var want = $"IXAutoBackup-{arch}.exe";
        var assetName = want;
        var url = "";
        long size = 0;
        string? digest = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (!string.Equals(name, want, StringComparison.OrdinalIgnoreCase))
                    continue;
                url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";
                if (asset.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number)
                    size = s.GetInt64();
                if (asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String)
                {
                    var ds = d.GetString() ?? "";
                    var idx = ds.IndexOf(':');
                    if (idx > 0 && ds[..idx].Equals("sha256", StringComparison.OrdinalIgnoreCase))
                        digest = ds[(idx + 1)..].ToLowerInvariant();
                }
                break;
            }
        }

        return new UpdateInfo
        {
            Version = version,
            Tag = tag ?? "",
            Notes = notes,
            AssetName = assetName,
            DownloadUrl = url,
            AssetSize = size,
            Sha256 = digest,
            PublishedUtc = published
        };
    }

    /// <summary>
    /// Queries the GitHub API for the latest release. Returns null when there
    /// is no release or it is not newer; network/HTTP errors propagate so the
    /// caller can tell "up to date" apart from "could not check".
    /// </summary>
    public static async Task<UpdateInfo?> CheckAsync(
        string? arch = null, Version? current = null, HttpClient? http = null,
        CancellationToken ct = default)
    {
        arch ??= CurrentArch();
        current ??= CurrentVersion;
        var ownsClient = http is null;
        http ??= CreateClient();
        try
        {
            using var response = await http.GetAsync(LatestReleaseApiUrl, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return null; // repository has no releases yet
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(ct);
            return ParseRelease(json, arch, current);
        }
        finally
        {
            if (ownsClient)
                http.Dispose();
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        // The GitHub API rejects requests without a User-Agent.
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("IXAutoBackup", CurrentVersion.ToString()));
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }
}
