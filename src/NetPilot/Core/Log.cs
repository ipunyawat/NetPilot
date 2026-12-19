using System.IO;

namespace NetPilot.Core;

/// <summary>Two rolling files of at most 500 KB each, so the log folder stays under 1 MB.</summary>
public static class Log
{
    private const long MaxBytes = 500_000;
    private static readonly object Gate = new();
    public static string Folder => Path.Combine(Settings.Folder, "logs");

    public static void Info(string message) => Write("INFO ", message);
    public static void Error(string message, Exception? e = null) =>
        Write("ERROR", e is null ? message : $"{message}: {e.GetType().Name}: {e.Message}");

    private static void Write(string level, string message)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                var file = Path.Combine(Folder, "netpilot.log");
                var info = new FileInfo(file);
                if (info.Exists && info.Length > MaxBytes) File.Move(file, Path.Combine(Folder, "netpilot.1.log"), true);
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* logging must never break the app */ }
        }
    }
}
