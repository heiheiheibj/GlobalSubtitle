namespace GlobalSubtitle.Core.Logging;

/// <summary>
/// Lightweight file logger: only errors, state and performance summaries by default.
/// Full transcript text is allowed only when the debug switch is on.
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GlobalSubtitle", "v1", "logs");

    private const long MaxFileBytes = 2 * 1024 * 1024;

    public static bool VerboseTranscriptLogging { get; set; }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message} :: {ex.GetType().Name}: {ex.Message}");

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(LogDirectory);
                var path = Path.Combine(LogDirectory, "app.log");
                if (File.Exists(path) && new FileInfo(path).Length > MaxFileBytes)
                {
                    var roll = Path.Combine(LogDirectory, "app.1.log");
                    File.Delete(roll);
                    File.Move(path, roll);
                }

                File.AppendAllText(path,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never crash the app.
        }
    }
}
