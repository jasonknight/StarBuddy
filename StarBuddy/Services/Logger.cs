using System.IO;
using System.Runtime.CompilerServices;

namespace StarBuddy.Services;

/// <summary>
/// Simple append-only file logger. Thread-safe via lock.
/// Log file: %LocalAppData%\StarBuddy\starbuddy.log
/// </summary>
public static class Logger
{
    public static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StarBuddy", "starbuddy.log");

    private static readonly object _lock = new();

    static Logger()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);

        // Start each run with a fresh log — we only keep the current session,
        // which also stops the file from growing unbounded across runs.
        try { File.Delete(LogPath); }
        catch (IOException) { /* a previous instance may still hold it; just append */ }

        Write("────────────────────────────────────────────────────────");
        Write($"StarBuddy session started — PID {Environment.ProcessId}");
        Write($"OS: {Environment.OSVersion}");
        Write($"Log: {LogPath}");
        Write("────────────────────────────────────────────────────────");
    }

    public static void Info(string message,
        [CallerMemberName] string member = "",
        [CallerFilePath]   string file   = "",
        [CallerLineNumber] int    line   = 0)
        => Write("INFO ", message, member, file, line);

    public static void Warn(string message,
        [CallerMemberName] string member = "",
        [CallerFilePath]   string file   = "",
        [CallerLineNumber] int    line   = 0)
        => Write("WARN ", message, member, file, line);

    public static void Error(string message,
        [CallerMemberName] string member = "",
        [CallerFilePath]   string file   = "",
        [CallerLineNumber] int    line   = 0)
        => Write("ERROR", message, member, file, line);

    public static void Error(Exception ex,
        [CallerMemberName] string member = "",
        [CallerFilePath]   string file   = "",
        [CallerLineNumber] int    line   = 0)
        => Write("ERROR", $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}", member, file, line);

    private static void Write(string level, string message, string member, string file, int line)
    {
        var shortFile = Path.GetFileNameWithoutExtension(file);
        Write($"[{level}] [{shortFile}.{member}:{line}] {message}");
    }

    private static void Write(string line)
    {
        var entry = $"{DateTime.Now:HH:mm:ss.fff}  {line}";
        lock (_lock)
        {
            File.AppendAllText(LogPath, entry + Environment.NewLine);
        }
        // Also write to debug output so it shows in VS Output window
        System.Diagnostics.Debug.WriteLine(entry);
    }
}
