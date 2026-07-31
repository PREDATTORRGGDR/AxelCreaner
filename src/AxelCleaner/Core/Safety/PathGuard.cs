using System.IO;
using AxelCleaner.Core.Infrastructure;

namespace AxelCleaner.Core.Safety;

/// <summary>
/// Last line of defence. Every delete goes through <see cref="IsDeletable"/>, no exceptions —
/// a bad rule or a rogue environment variable can then only fail closed.
/// </summary>
public static class PathGuard
{
    private static readonly string[] ForbiddenExact =
    {
        Paths.SystemDrive,
        Paths.WinDir,
        Path.Combine(Paths.WinDir, "System32"),
        Path.Combine(Paths.WinDir, "SysWOW64"),
        Path.Combine(Paths.WinDir, "WinSxS"),
        Path.Combine(Paths.WinDir, "Fonts"),
        Path.Combine(Paths.WinDir, "assembly"),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Paths.UserProfile,
        Paths.LocalAppData,
        Paths.RoamingAppData,
        Paths.ProgramData,
    };

    /// <summary>Directory trees the sweeper must never descend into.</summary>
    private static readonly string[] ForbiddenTrees =
    {
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        Environment.GetFolderPath(Environment.SpecialFolder.Favorites),
        Path.Combine(Paths.UserProfile, "Downloads"),
        Path.Combine(Paths.UserProfile, "OneDrive"),
        Path.Combine(Paths.WinDir, "System32", "config"),
        Path.Combine(Paths.WinDir, "System32", "drivers"),
        Path.Combine(Paths.WinDir, "WinSxS"),
        Path.Combine(Paths.SystemDrive, "$Recycle.Bin"),
        Path.Combine(Paths.SystemDrive, "System Volume Information"),
        Paths.AppData, // our own backups and quarantine
    };

    /// <summary>Files that must never be removed regardless of where they live.</summary>
    private static readonly string[] ForbiddenNames =
    {
        "ntuser.dat", "ntuser.dat.log1", "ntuser.dat.log2", "usrclass.dat",
        "pagefile.sys", "hiberfil.sys", "swapfile.sys", "bootmgr", "desktop.ini",
        "sam", "system", "software", "security", "default",
    };

    private static readonly string[] ForbiddenExtensions =
    {
        ".sys", ".efi", ".msc", ".mui",
    };

    /// <summary>Roots under which deletion is permitted at all.</summary>
    private static readonly string[] AllowedRoots = BuildAllowedRoots();

    /// <summary>
    /// Additional roots opened up at catalogue-build time for apps found outside the
    /// standard profile folders (Steam shader caches, for example). Registration happens
    /// once at start-up, long before any scan runs.
    /// </summary>
    private static readonly List<string> ExtraRoots = new();
    private static readonly object ExtraLock = new();

    /// <summary>
    /// Expert mode drops the root whitelist and the protected-tree list, so anything the
    /// account can reach may be deleted. The only survivors are the volume roots themselves
    /// and this program's own backup store — without those, nothing could be undone.
    /// Off by default; switching it on is logged.
    /// </summary>
    public static bool ExpertMode
    {
        get => _expertMode;
        set
        {
            if (_expertMode == value) return;
            _expertMode = value;
            Log.Warn(value
                ? "РЕЖИМ ЭКСПЕРТА ВКЛЮЧЁН: защита путей снята, удалить можно что угодно."
                : "Режим эксперта выключен, защита путей восстановлена.");
        }
    }

    private static bool _expertMode;

    public static void RegisterRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var norm = Normalize(path);
        if (norm.Length <= 3) return;
        lock (ExtraLock)
        {
            if (!ExtraRoots.Contains(norm, StringComparer.OrdinalIgnoreCase))
                ExtraRoots.Add(norm);
        }
    }

    private static bool UnderAnyAllowedRoot(string norm)
    {
        if (AllowedRoots.Any(r => IsUnder(norm, r))) return true;
        lock (ExtraLock)
        {
            return ExtraRoots.Any(r => IsUnder(norm, r));
        }
    }

    private static string[] BuildAllowedRoots()
    {
        var roots = new List<string>
        {
            Paths.LocalAppData,
            Paths.RoamingAppData,
            Paths.ProgramData,
            Path.Combine(Paths.WinDir, "Temp"),
            Path.Combine(Paths.WinDir, "Prefetch"),
            Path.Combine(Paths.WinDir, "Logs"),
            Path.Combine(Paths.WinDir, "SoftwareDistribution"),
            Path.Combine(Paths.WinDir, "Downloaded Program Files"),
            Path.Combine(Paths.WinDir, "Minidump"),
            Path.Combine(Paths.WinDir, "LiveKernelReports"),
            Path.Combine(Paths.WinDir, "System32", "LogFiles"),
            Path.Combine(Paths.WinDir, "System32", "winevt", "Logs"),
            Path.Combine(Paths.WinDir, "System32", "SleepStudy"),
            Path.Combine(Paths.WinDir, "System32", "catroot2"),
            Path.Combine(Paths.WinDir, "ServiceProfiles"),
            Path.Combine(Paths.WinDir, "Panther"),
            Path.Combine(Paths.SystemDrive, "Windows.old"),
            Path.Combine(Paths.SystemDrive, "$WINDOWS.~BT"),
            Path.Combine(Paths.SystemDrive, "$WINDOWS.~WS"),
            Path.Combine(Paths.SystemDrive, "$SysReset"),
            Path.Combine(Paths.SystemDrive, "swsetup"),
            Paths.UserTemp.TrimEnd('\\'),
        };

        // Per-user caches that live directly under the profile.
        roots.Add(Path.Combine(Paths.UserProfile, "AppData"));

        return roots
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string Normalize(string p)
    {
        try { p = Path.GetFullPath(p); } catch { /* keep raw */ }
        return p.TrimEnd('\\', '/');
    }

    private static bool IsUnder(string path, string root)
    {
        var a = Normalize(path);
        var b = Normalize(root);
        if (b.Length == 0) return false;
        return a.Equals(b, StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the sweeper is allowed to enumerate inside this directory.</summary>
    public static bool CanTraverse(string directory)
    {
        var norm = Normalize(directory);
        if (norm.Length <= 3) return false; // bare drive root
        if (ExpertMode) return !IsUnder(norm, Paths.AppData);
        return !ForbiddenTrees.Any(t => !string.IsNullOrEmpty(t) && IsUnder(norm, t));
    }

    /// <summary>True when this exact path may be deleted.</summary>
    public static bool IsDeletable(string path, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(path)) { reason = "пустой путь"; return false; }

        string norm;
        try { norm = Normalize(path); }
        catch { reason = "некорректный путь"; return false; }

        if (norm.Length <= 3) { reason = "корень диска"; return false; }

        // Our own backups and quarantine must survive in every mode, or nothing is reversible.
        if (IsUnder(norm, Paths.AppData)) { reason = "резервные копии программы"; return false; }

        if (ExpertMode)
        {
            // Everything else is the operator's call.
            return true;
        }

        if (ForbiddenExact.Any(f => !string.IsNullOrEmpty(f) && Normalize(f).Equals(norm, StringComparison.OrdinalIgnoreCase)))
        { reason = "защищённая системная папка"; return false; }

        if (ForbiddenTrees.Any(t => !string.IsNullOrEmpty(t) && IsUnder(norm, t)))
        { reason = "личные или системные данные"; return false; }

        if (!UnderAnyAllowedRoot(norm))
        { reason = "вне разрешённых корней очистки"; return false; }

        var name = Path.GetFileName(norm).ToLowerInvariant();
        if (ForbiddenNames.Contains(name)) { reason = "критичный системный файл"; return false; }

        var ext = Path.GetExtension(norm).ToLowerInvariant();
        if (ForbiddenExtensions.Contains(ext)) { reason = "защищённый тип файла"; return false; }

        return true;
    }

    public static bool IsDeletable(string path) => IsDeletable(path, out _);
}
