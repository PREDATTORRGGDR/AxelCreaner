using System.IO;

namespace AxelCleaner.Core.Infrastructure;

/// <summary>Well-known locations the cleaner works with, resolved once.</summary>
public static class Paths
{
    public static string AppData { get; } = Init(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AxelCleaner"));

    public static string Backups { get; } = Init(Path.Combine(AppData, "backups"));
    public static string Quarantine { get; } = Init(Path.Combine(AppData, "quarantine"));
    public static string Reports { get; } = Init(Path.Combine(AppData, "reports"));

    public static string LocalAppData { get; } =
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string RoamingAppData { get; } =
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    public static string UserProfile { get; } =
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string WinDir { get; } =
        Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public static string ProgramData { get; } =
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    public static string SystemDrive { get; } =
        Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";

    public static string UserTemp { get; } = Path.GetTempPath();
    public static string WindowsTemp => Path.Combine(WinDir, "Temp");

    private static string Init(string p)
    {
        try { Directory.CreateDirectory(p); } catch { /* best effort */ }
        return p;
    }

    /// <summary>Expands %VARS% and returns null when the path does not exist.</summary>
    public static string? Resolve(string raw)
    {
        try
        {
            var p = Environment.ExpandEnvironmentVariables(raw);
            return Directory.Exists(p) || File.Exists(p) ? p : null;
        }
        catch { return null; }
    }
}
