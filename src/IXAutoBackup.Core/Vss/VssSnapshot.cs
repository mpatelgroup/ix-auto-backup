using System.Diagnostics;
using System.Text;

namespace IXAutoBackup.Core.Vss;

/// <summary>
/// Point-in-time Volume Shadow Copy of the volumes holding a task's source
/// folders, so open/locked files (Outlook OST, databases, virtual machines)
/// can be read consistently.
///
/// The snapshot is created through WMI/CIM (<c>Win32_ShadowCopy.Create</c>)
/// which requires administrator rights; the elevation check happens inside
/// the PowerShell helper, and <see cref="TryCreate"/> returns null with a
/// clear warning when it is missing — the caller then falls back to reading
/// live files, so a non-elevated run never fails because of VSS.
///
/// Files are read through the snapshot device path
/// (<c>\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\...</c>) while every
/// path the engine records, compares or restores stays the original one:
/// <see cref="Map"/> translates original → snapshot for reading,
/// <see cref="Unmap"/> translates back.
/// </summary>
public sealed class VssSnapshot : IDisposable
{
    private readonly Dictionary<string, string> _rootToDevice = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _deviceToRoot = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _shadowIds = new();
    private readonly Action<string>? _log;
    private bool _disposed;

    private VssSnapshot(Action<string>? log) => _log = log;

    /// <summary>Number of volumes actually snapshotted.</summary>
    public int VolumeCount => _rootToDevice.Count;

    /// <summary>
    /// Creates one shadow copy per distinct local volume that holds a source
    /// folder. Returns null (with <paramref name="warning"/> set) when nothing
    /// could be snapshotted — not elevated, PowerShell missing, or only UNC
    /// sources. Partial success returns a snapshot whose Map() falls back to
    /// the original path for volumes that failed.
    /// </summary>
    public static VssSnapshot? TryCreate(IReadOnlyCollection<string> sourceRoots,
        Action<string>? log, out string? warning)
    {
        warning = null;
        if (!OperatingSystem.IsWindows())
        {
            warning = "VSS is only available on Windows — reading live files instead.";
            return null;
        }

        // One shadow per distinct volume root (C:\, D:\ ...); UNC sources
        // (\\server\share) cannot be shadow copied and stay on live files.
        var volumes = new List<string>();
        foreach (var root in sourceRoots)
        {
            try
            {
                var vol = Path.GetPathRoot(Path.GetFullPath(root));
                if (string.IsNullOrEmpty(vol) || !vol.EndsWith(Path.DirectorySeparatorChar))
                    continue;
                if (vol.StartsWith(Path.DirectorySeparatorChar)) // UNC
                {
                    log?.Invoke($"VSS: {root} is on a network share — that source is read live.");
                    continue;
                }
                if (!volumes.Contains(vol, StringComparer.OrdinalIgnoreCase))
                    volumes.Add(vol);
            }
            catch { /* unusable path */ }
        }

        if (volumes.Count == 0)
        {
            warning = "VSS: no local volume to snapshot (network sources only) — reading live files instead.";
            return null;
        }

        var script = BuildCreateScript(volumes);
        var lines = RunPowerShell(script, 60_000, out var psError);
        if (lines is null)
        {
            warning = $"VSS unavailable ({psError}) — reading live files instead.";
            return null;
        }
        if (lines.Any(l => l == "DENIED"))
        {
            warning = "VSS requires running IX Auto Backup as administrator — reading live files instead.";
            return null;
        }

        var snap = new VssSnapshot(log);
        foreach (var line in lines)
        {
            var parts = line.Split('|');
            if (parts.Length == 3 && parts[0] == "OK")
            {
                var vol = parts[1];
                var device = parts[2].TrimEnd(Path.DirectorySeparatorChar);
                snap._rootToDevice[vol] = device;
                snap._deviceToRoot[device] = vol;
            }
            else if (parts.Length == 3 && parts[0] == "ID")
            {
                snap._shadowIds.Add(parts[2]);
            }
            else if (parts.Length == 3 && parts[0] == "ERR")
            {
                log?.Invoke($"VSS: could not snapshot {parts[1]} — {parts[2]}. That volume is read live.");
            }
        }

        if (snap._rootToDevice.Count == 0)
        {
            warning = "VSS: shadow copy creation failed on every volume — reading live files instead.";
            return null;
        }

        log?.Invoke($"Volume Shadow Copy active on {snap._rootToDevice.Count} volume(s) — " +
                    "open and locked files are read from the snapshot.");
        return snap;
    }

    /// <summary>Original path → path to read from (snapshot device path, or the input unchanged).</summary>
    public string Map(string originalPath)
    {
        if (_disposed || string.IsNullOrEmpty(originalPath))
            return originalPath;
        foreach (var kv in _rootToDevice)
        {
            if (IsUnder(kv.Key, originalPath))
                return kv.Value + originalPath.Substring(kv.Key.Length);
        }
        return originalPath;
    }

    /// <summary>Snapshot read path → original path (inverse of <see cref="Map"/>).</summary>
    public string Unmap(string snapshotPath)
    {
        if (_disposed || string.IsNullOrEmpty(snapshotPath))
            return snapshotPath;
        foreach (var kv in _deviceToRoot)
        {
            if (IsUnder(kv.Key, snapshotPath))
                return kv.Value + snapshotPath.Substring(kv.Key.Length);
        }
        return snapshotPath;
    }

    private static bool IsUnder(string root, string path) =>
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == root.Length ||
         path[root.Length] == Path.DirectorySeparatorChar ||
         path[root.Length] == Path.AltDirectorySeparatorChar ||
         root.EndsWith(Path.DirectorySeparatorChar));

    /// <summary>Removes every shadow copy this instance created. Best effort.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_shadowIds.Count == 0 || !OperatingSystem.IsWindows())
            return;
        try
        {
            var ids = string.Join(",", _shadowIds.Select(id => $"'{id}'"));
            var script =
                "$ErrorActionPreference='SilentlyContinue';" +
                $"Invoke-CimMethod -ClassName Win32_ShadowCopy -MethodName Delete -Arguments @{{Id=@({ids})}} | Out-Null";
            RunPowerShell(script, 30_000, out _);
        }
        catch { /* best effort — Windows reaps orphaned shadows */ }
    }

    /// <summary>
    /// PowerShell helper: checks elevation, creates one shadow per volume and
    /// prints one line per result —
    /// <c>DENIED</c>, <c>OK|C:\|\\?\GLOBALROOT\...</c>, <c>ID|C:\|{guid}</c>
    /// or <c>ERR|C:\|reason</c>. Single quotes only: the script is passed as
    /// one -Command argument.
    /// </summary>
    private static string BuildCreateScript(IReadOnlyList<string> volumes)
    {
        var sb = new StringBuilder();
        sb.Append("$ErrorActionPreference='Stop';");
        sb.Append("$id=[Security.Principal.WindowsIdentity]::GetCurrent();");
        sb.Append("$p=New-Object Security.Principal.WindowsPrincipal($id);");
        sb.Append("if(-not $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))");
        sb.Append("{ Write-Output 'DENIED'; exit 0 }");
        sb.Append("foreach($v in @(");
        sb.Append(string.Join(",", volumes.Select(v => $"'{v}'")));
        sb.Append(")){");
        sb.Append("try{");
        sb.Append("$r=Invoke-CimMethod -ClassName Win32_ShadowCopy -MethodName Create -Arguments @{Volume=$v;Context='ClientAccessible'};");
        sb.Append("if($r.ReturnValue -ne 0){ Write-Output ('ERR|'+$v+'|ReturnValue '+$r.ReturnValue); continue }");
        sb.Append("$dev=$null;");
        sb.Append("for($i=0;$i -lt 60;$i++){");
        sb.Append("$s=Get-CimInstance -ClassName Win32_ShadowCopy -Filter (\"ID='\"+$r.ShadowID+\"'\");");
        sb.Append("if($s -and $s.DeviceObject){ $dev=$s.DeviceObject; break };");
        sb.Append("Start-Sleep -Milliseconds 500 };");
        sb.Append("if($dev){ Write-Output ('OK|'+$v+'|'+$dev); Write-Output ('ID|'+$v+'|'+$r.ShadowID) }");
        sb.Append("else { Write-Output ('ERR|'+$v+'|timeout waiting for the shadow device') }");
        sb.Append("}catch{ Write-Output ('ERR|'+$v+'|'+$_.Exception.Message) }");
        sb.Append("}");
        return sb.ToString();
    }

    /// <summary>Runs a PowerShell helper and returns its stdout lines, or null on failure.</summary>
    private static List<string>? RunPowerShell(string script, int timeoutMs, out string? error)
    {
        error = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(script);

            using var process = Process.Start(psi);
            if (process is null)
            {
                error = "could not start powershell.exe";
                return null;
            }

            // Read both streams before waiting so a full pipe buffer can never deadlock.
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                error = "timed out";
                return null;
            }
            if (process.ExitCode != 0)
            {
                error = string.IsNullOrWhiteSpace(stderr)
                    ? $"powershell exited with code {process.ExitCode}"
                    : stderr.Trim().Split('\n')[0].Trim();
                return null;
            }
            return stdout
                .Split('\n')
                .Select(l => l.TrimEnd('\r'))
                .Where(l => l.Length > 0)
                .ToList();
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }
}
