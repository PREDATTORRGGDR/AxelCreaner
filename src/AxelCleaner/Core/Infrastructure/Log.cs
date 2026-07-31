using System.Collections.ObjectModel;
using System.IO;
using System.Windows;

namespace AxelCleaner.Core.Infrastructure;

public enum LogLevel { Trace, Info, Good, Warn, Error }

public sealed class LogEntry
{
    public DateTime Time { get; init; } = DateTime.Now;
    public LogLevel Level { get; init; }
    public string Message { get; init; } = "";
    public string Stamp => Time.ToString("HH:mm:ss.fff");
}

/// <summary>
/// Real-time log sink. Entries are pushed to the UI collection on the dispatcher
/// and mirrored to a rolling file under %LOCALAPPDATA%\AxelCleaner\logs.
/// </summary>
public static class Log
{
    private const int MaxUiEntries = 4000;

    public static ObservableCollection<LogEntry> Entries { get; } = new();

    private static readonly object FileLock = new();
    private static readonly string LogFile;
    private static readonly System.Text.UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);

    public static event Action<LogEntry>? Written;

    static Log()
    {
        try
        {
            var dir = Path.Combine(Paths.AppData, "logs");
            Directory.CreateDirectory(dir);
            LogFile = Path.Combine(dir, $"axel-{DateTime.Now:yyyyMMdd}.log");
        }
        catch
        {
            LogFile = Path.Combine(Path.GetTempPath(), "axel-cleaner.log");
        }
    }

    public static void Trace(string m) => Write(LogLevel.Trace, m);
    public static void Info(string m) => Write(LogLevel.Info, m);
    public static void Good(string m) => Write(LogLevel.Good, m);
    public static void Warn(string m) => Write(LogLevel.Warn, m);
    public static void Error(string m) => Write(LogLevel.Error, m);

    public static void Write(LogLevel level, string message)
    {
        var entry = new LogEntry { Level = level, Message = message };

        lock (FileLock)
        {
            try
            {
                // UTF-8 with BOM so Notepad and PowerShell read Cyrillic correctly.
                File.AppendAllText(LogFile,
                    $"{entry.Time:yyyy-MM-dd HH:mm:ss.fff} [{level.ToString().ToUpperInvariant(),-5}] {message}{Environment.NewLine}",
                    Utf8Bom);
            }
            catch { /* logging must never throw */ }
        }

        var app = Application.Current;
        if (app is null) return;

        if (app.Dispatcher.CheckAccess()) Push(entry);
        else app.Dispatcher.BeginInvoke(new Action(() => Push(entry)));
    }

    private static void Push(LogEntry entry)
    {
        Entries.Add(entry);
        if (Entries.Count > MaxUiEntries) Entries.RemoveAt(0);
        Written?.Invoke(entry);
    }

    public static void Clear()
    {
        var app = Application.Current;
        if (app is null) return;
        app.Dispatcher.Invoke(Entries.Clear);
    }

    public static string CurrentFile => LogFile;
}
