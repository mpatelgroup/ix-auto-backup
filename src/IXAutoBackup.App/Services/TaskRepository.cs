using System.Text.Json;
using System.Text.Json.Serialization;
using IXAutoBackup.Core.Models;

namespace IXAutoBackup.App.Services;

public sealed class TaskRepository
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _file = Path.Combine(AppServices.DataDir, "tasks.json");

    public List<BackupTask> Tasks { get; } = new();

    public void Load()
    {
        Tasks.Clear();
        if (!File.Exists(_file))
            return;
        try
        {
            var loaded = JsonSerializer.Deserialize<List<BackupTask>>(File.ReadAllText(_file), Options);
            if (loaded is null)
                return;
            foreach (var task in loaded)
            {
                task.Schedule ??= new ScheduleConfig();
                task.Sources ??= new List<string>();
                Tasks.Add(task);
            }
        }
        catch (Exception ex)
        {
            AppServices.Run.EmitLog($"Could not load tasks.json: {ex.Message}");
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(AppServices.DataDir);
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Tasks, Options));
        File.Move(tmp, _file, overwrite: true);
    }
}
