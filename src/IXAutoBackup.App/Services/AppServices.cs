namespace IXAutoBackup.App.Services;

public static class AppServices
{
    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "IXAutoBackup");

    public static TaskRepository Tasks { get; } = new();

    public static RunService Run { get; } = new();
}
