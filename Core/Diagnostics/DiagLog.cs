using System.Collections.Concurrent;
using System.Text;

namespace GoingDark.Core.Diagnostics;

public enum LogLevel
{
    Debug,
    Info,
    Warn,
    Error
}

public sealed record LogEntry(DateTime Timestamp, LogLevel Level, string Source, string Message)
{
    public string Format() => $"[{Timestamp:HH:mm:ss}] {Message}";

    public string FormatFull() =>
        $"[{Timestamp:yyyy-MM-dd HH:mm:ss.fff}] {Level.ToString().ToUpperInvariant(),-5} {Source,-14} {Message}";
}

/// <summary>
/// Local, in-memory + on-disk diagnostic log. Never records credentials or user data -
/// only device names, backend names and operation outcomes.
/// </summary>
public static class DiagLog
{
    private const int MaxInMemory = 2000;
    private const long MaxFileBytes = 1024 * 1024; // 1 MB, then rolled once

    private static readonly ConcurrentQueue<LogEntry> _entries = new();
    private static readonly object _fileLock = new();
    private static bool _fileEnabled = true;
    private static bool _headerWritten;

    public static event Action<LogEntry>? EntryAdded;

    public static LogLevel MinimumLevel { get; set; } = LogLevel.Debug;

    public static IReadOnlyList<LogEntry> Snapshot() => _entries.ToArray();

    public static void Debug(string source, string message) => Write(LogLevel.Debug, source, message);
    public static void Info(string source, string message) => Write(LogLevel.Info, source, message);
    public static void Warn(string source, string message) => Write(LogLevel.Warn, source, message);
    public static void Error(string source, string message) => Write(LogLevel.Error, source, message);

    public static void Error(string source, string message, Exception ex) =>
        Write(LogLevel.Error, source, $"{message}: {ex.GetType().Name}: {ex.Message}");

    public static void Write(LogLevel level, string source, string message)
    {
        if (level < MinimumLevel) return;

        var entry = new LogEntry(DateTime.Now, level, source, Sanitize(message));
        _entries.Enqueue(entry);
        while (_entries.Count > MaxInMemory && _entries.TryDequeue(out _)) { }

        AppendToFile(entry);

        try { EntryAdded?.Invoke(entry); } catch { /* a UI subscriber must never break logging */ }
    }

    /// <summary>
    /// Defensive scrub. Nothing in this application should ever route a secret through the log,
    /// but strip anything that looks like one just in case a device string carries it.
    /// </summary>
    private static string Sanitize(string message)
    {
        if (string.IsNullOrEmpty(message)) return string.Empty;

        ReadOnlySpan<string> markers = ["password", "passwd", "token", "apikey", "api_key", "secret", "bearer "];
        foreach (var marker in markers)
        {
            var idx = message.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            return message[..idx] + "[redacted]";
        }
        return message.Replace('\r', ' ').Replace('\n', ' ');
    }

    private static void AppendToFile(LogEntry entry)
    {
        if (!_fileEnabled) return;

        lock (_fileLock)
        {
            try
            {
                var path = AppPaths.LogFile;
                if (!_headerWritten)
                {
                    _headerWritten = true;
                    RollIfLarge(path);
                    var header = new StringBuilder()
                        .AppendLine()
                        .AppendLine("============================================================")
                        .Append("GOING DARK ").Append(BuildInfo.Version)
                        .Append("  session start ").AppendLine(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"))
                        .Append("Executable : ").AppendLine(AppPaths.ExecutablePath)
                        .Append("Data dir   : ").Append(AppPaths.DataDirectory)
                        .Append(AppPaths.IsPortableData ? "  (portable)" : "  (per-user)").AppendLine()
                        .Append("OS         : ").AppendLine(Environment.OSVersion.VersionString)
                        .Append("Elevated   : ").AppendLine(Elevation.IsElevated ? "yes" : "no")
                        .AppendLine("============================================================")
                        .ToString();
                    File.AppendAllText(path, header);
                }

                File.AppendAllText(path, entry.FormatFull() + Environment.NewLine);
            }
            catch
            {
                // Read-only medium, locked file, whatever - keep running with the in-memory log only.
                _fileEnabled = false;
            }
        }
    }

    private static void RollIfLarge(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MaxFileBytes) return;
            var old = path + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(path, old);
        }
        catch { /* ignored */ }
    }
}
