namespace IXAutoBackup.App.Services;

public static class LogFile
{
    private static readonly object Gate = new();

    public static void Append(string message)
    {
        try
        {
            var dir = Path.Combine(AppServices.DataDir, "logs");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"{DateTime.Now:yyyy-MM-dd}.log");
            lock (Gate)
            {
                File.AppendAllText(path,
                    $"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // logging must never break a backup
        }
    }
}
