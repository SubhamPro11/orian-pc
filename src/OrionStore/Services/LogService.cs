using System.Text.RegularExpressions;

namespace OrionStore.Services;

public interface ILogService
{
    void LogInfo(string message);
    void LogError(string message, Exception? ex = null);
}

public sealed partial class FileLogService : ILogService
{
    private readonly string _logPath;
    private readonly Lock _lock = new();

    [GeneratedRegex(@"(ghp_[A-Za-z0-9_]+|github_pat_[A-Za-z0-9_]+|sk-[A-Za-z0-9_-]{8,}|AIza[A-Za-z0-9_-]{10,}|(?<=Bearer\s+)[A-Za-z0-9._-]+|(?<=x-apikey[:=]\s*)[A-Za-z0-9._-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretPattern();

    public FileLogService(string? logDir = null)
    {
        var dir = logDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrionStore",
            "Logs");
        Directory.CreateDirectory(dir);
        _logPath = Path.Combine(dir, "orion.log");
    }

    public static string RedactSecrets(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var stripped = DownloadProgressHelper.StripQueryString(text);
        return SecretPattern().Replace(stripped, "[REDACTED]");
    }

    public void LogInfo(string message) => Write("INFO", message);

    public void LogError(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}");

    private void Write(string level, string text)
    {
        try
        {
            var safeText = RedactSecrets(text);
            lock (_lock)
            {
                File.AppendAllText(_logPath, $"{DateTimeOffset.UtcNow:O} [{level}] {safeText}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never crash the app
        }
    }
}
