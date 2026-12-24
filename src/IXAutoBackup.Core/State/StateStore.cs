using System.Text.Json;
using System.Text.Json.Serialization;
using IXAutoBackup.Core.Models;
using IXAutoBackup.Core.Util;

namespace IXAutoBackup.Core.State;

public static class StateStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Folder under the task's destination that holds state and backups.</summary>
    public static string GetTaskDir(BackupTask task)
    {
        var dest = string.IsNullOrWhiteSpace(task.Destination) ? "." : task.Destination;
        return Path.Combine(Path.GetFullPath(dest), PathUtil.SanitizeFileName(task.Name));
    }

    public static TaskState Load(string taskDir)
    {
        var path = Path.Combine(taskDir, "state.json");
        if (!File.Exists(path))
            return new TaskState();
        try
        {
            var state = JsonSerializer.Deserialize<TaskState>(File.ReadAllText(path), Options) ?? new TaskState();
            state.Normalize();
            return state;
        }
        catch
        {
            return new TaskState();
        }
    }

    public static void Save(string taskDir, TaskState state)
    {
        Directory.CreateDirectory(taskDir);
        var path = Path.Combine(taskDir, "state.json");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, Options));
        File.Move(tmp, path, overwrite: true);
    }
}
