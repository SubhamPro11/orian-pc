namespace OrionStore.Services;

public interface ILogService
{
    void LogInfo(string message);
    void LogError(string message, Exception? ex = null);
}

public sealed class FileLogService : ILogService
{
    private readonly string _logPath;
    private readonly Lock _lock = new();

    public FileLogService(string? logDir = null)
    {
        var dir = logDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "Logs");
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, "orion.log");
    }

    public void LogInfo(string message) => Write("INFO", message);

    public void LogError(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    private void Write(string level, string text)
    {
        try
        {
            lock (_lock)
            {
                File.AppendAllText(_logPath, $"{DateTimeOffset.UtcNow:O} [{level}] {text}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never crash the app
        }
    }
}
