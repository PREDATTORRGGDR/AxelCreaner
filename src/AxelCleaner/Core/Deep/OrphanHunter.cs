using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AxelCleaner.Core.Infrastructure;
using Microsoft.Win32;

namespace AxelCleaner.Core.Deep;

public enum OrphanConfidence { Low, Medium, High }

/// <summary>A directory that looks like it belongs to software no longer installed.</summary>
public sealed class OrphanCandidate : ObservableObject
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required string Area { get; init; }
    public long Size { get; init; }
    public DateTime LastWrite { get; init; }
    public OrphanConfidence Confidence { get; init; }
    public required string Reason { get; init; }

    private bool _selected;
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }

    public string SizeText => Humanize.Bytes(Size);

    public string AgeText
    {
        get
        {
            var days = (int)(DateTime.Now - LastWrite).TotalDays;
            if (days < 0 || LastWrite.Year < 1990) return "дата неизвестна";
            if (days < 31) return $"изменялась {days} дн. назад";
            if (days < 365) return $"не менялась {days / 30} мес.";
            return $"не менялась {days / 365} г.";
        }
    }

    public string ConfidenceText => Confidence switch
    {
        OrphanConfidence.High => "ТОЧНО СИРОТА",
        OrphanConfidence.Medium => "СКОРЕЕ ВСЕГО",
        _ => "ВОЗМОЖНО"
    };
}

/// <summary>
/// Cross-references the folders under AppData, ProgramData and Program Files against
/// everything Windows still considers installed. What is left over is, with reasonable
/// confidence, the remains of software that was uninstalled badly.
/// </summary>
public static class OrphanHunter
{
    /// <summary>Folders owned by Windows itself or by the shell; never reported.</summary>
    private static readonly HashSet<string> SystemFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        // %LOCALAPPDATA%
        "microsoft","windows","packages","temp","tempstate","programs","comms","connecteddevicesplatform",
        "crashdumps","d3dscache","elevateddiagnostics","fontcache","iconcache.db","publishersinglefolder",
        "virtualstore","history","inetcache","webcache","placeholdertiles","powershell","diagnostics",
        "application data","local settings","assembly","cef","clipsvc","fusioncache","gsr","mfnetworksrcsnk",
        "onedrive","serviceprofiles","axelcleaner",
        // %APPDATA%
        "roaming","start menu","templates","network","printhood","recent","sendto","themes",
        // %PROGRAMDATA%
        "package cache","softwaredistribution","ssh","usoprivate","usoshared","windowsholographicdevices",
        "regid.1991-06.com.microsoft","desktop","documents","favorites","start menu\\programs",
        // Program Files
        "common files","windowsapps","windows defender","windows nt","windows photo viewer",
        "windows portable devices","windows security","windowspowershell","internet explorer",
        "modifiableWindowsApps","microsoft office","microsoft sql server","dotnet","reference assemblies",
        "msbuild","uninstall information","windows mail","windows media player","windows sidebar",
    };

    /// <summary>Publishers whose folders are effectively system infrastructure.</summary>
    private static readonly string[] SystemPublishers =
    {
        "microsoft", "windows", "nvidia", "amd", "intel", "realtek", "logitech", "asus", "msi",
    };

    public static async Task<List<OrphanCandidate>> ScanAsync(
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        progress?.Report("читаю список установленных программ…");
        var installed = await Task.Run(BuildInventory, ct).ConfigureAwait(false);
        Log.Info($"Установленных программ найдено: {installed.Names.Count}.");

        var areas = new (string Label, string Path)[]
        {
            ("Локальные данные", Paths.LocalAppData),
            ("Данные пользователя", Paths.RoamingAppData),
            ("Общие данные", Paths.ProgramData),
            ("Программы", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)),
            ("Программы (32-бит)", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)),
        };

        var results = new ConcurrentBag<OrphanCandidate>();

        foreach (var (label, root) in areas)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;

            progress?.Report($"проверяю {label}…");

            string[] dirs;
            try { dirs = Directory.GetDirectories(root); } catch { continue; }

            await Parallel.ForEachAsync(dirs,
                new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
                async (dir, token) =>
                {
                    var candidate = await Task.Run(() => Evaluate(dir, label, installed, token), token)
                                              .ConfigureAwait(false);
                    if (candidate is not null) results.Add(candidate);
                }).ConfigureAwait(false);
        }

        var list = results
            .OrderByDescending(c => c.Confidence)
            .ThenByDescending(c => c.Size)
            .ToList();

        Log.Info($"Каталогов без установленной программы: {list.Count}, " +
                 $"суммарно {Humanize.Bytes(list.Sum(c => c.Size))}.");
        return list;
    }

    // ── evaluation ────────────────────────────────────────────────

    private static OrphanCandidate? Evaluate(string dir, string area, Inventory installed, CancellationToken ct)
    {
        var name = Path.GetFileName(dir);
        if (name.Length == 0) return null;
        if (SystemFolders.Contains(name)) return null;
        if (name.StartsWith(".", StringComparison.Ordinal)) return null;

        var norm = Normalize(name);
        if (norm.Length < 3) return null;
        if (SystemPublishers.Any(p => norm.StartsWith(p, StringComparison.Ordinal))) return null;

        // Still installed under this exact name, or a name that contains it.
        if (installed.Matches(norm)) return null;

        // An install location pointing at or into this folder means it is live.
        if (installed.Locations.Any(loc =>
                loc.StartsWith(dir, StringComparison.OrdinalIgnoreCase) ||
                dir.StartsWith(loc, StringComparison.OrdinalIgnoreCase)))
            return null;

        long size;
        DateTime lastWrite;
        int fileCount;
        try
        {
            (size, lastWrite, fileCount) = Measure(dir, ct);
        }
        catch { return null; }

        if (fileCount == 0 || size < 1024 * 1024) return null; // under a megabyte is not worth a row

        // Executables inside that still match installed software mean it is alive.
        if (installed.MatchesAnyExecutable(dir)) return null;

        var idleDays = (int)(DateTime.Now - lastWrite).TotalDays;

        var confidence = idleDays switch
        {
            > 365 => OrphanConfidence.High,
            > 120 => OrphanConfidence.Medium,
            _ => OrphanConfidence.Low
        };

        // A large stale folder is a stronger signal than a small one.
        if (confidence == OrphanConfidence.Medium && size > 512L * 1024 * 1024)
            confidence = OrphanConfidence.High;

        var reason = confidence switch
        {
            OrphanConfidence.High =>
                $"программы с таким именем нет среди установленных, каталог не менялся {idleDays} дн.",
            OrphanConfidence.Medium =>
                $"совпадений с установленным софтом нет, последнее изменение {idleDays} дн. назад",
            _ =>
                "совпадений с установленным софтом нет, но каталог менялся недавно — возможно, портативная программа"
        };

        return new OrphanCandidate
        {
            Path = dir,
            Name = name,
            Area = area,
            Size = size,
            LastWrite = lastWrite,
            Confidence = confidence,
            Reason = reason,
            IsSelected = confidence == OrphanConfidence.High
        };
    }

    private static (long Size, DateTime LastWrite, int Files) Measure(string dir, CancellationToken ct)
    {
        long size = 0;
        var files = 0;
        var newest = DateTime.MinValue;

        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    var fi = new FileInfo(f);
                    size += fi.Length;
                    files++;
                    if (fi.LastWriteTime > newest) newest = fi.LastWriteTime;
                }
                catch { }
                if (files > 200_000) break;
            }
        }
        catch { }

        if (newest == DateTime.MinValue)
        {
            try { newest = Directory.GetLastWriteTime(dir); } catch { newest = DateTime.Now; }
        }

        return (size, newest, files);
    }

    // ── installed-software inventory ──────────────────────────────

    private sealed class Inventory
    {
        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);
        public List<string> Locations { get; } = new();
        public HashSet<string> Executables { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool Matches(string normalizedFolder)
        {
            if (Names.Contains(normalizedFolder)) return true;

            // "discord" folder vs "Discord Inc." entry, or the other way round.
            foreach (var n in Names)
            {
                if (n.Length < 4 || normalizedFolder.Length < 4) continue;
                if (n.Contains(normalizedFolder, StringComparison.Ordinal)) return true;
                if (normalizedFolder.Contains(n, StringComparison.Ordinal)) return true;
            }

            return false;
        }

        public bool MatchesAnyExecutable(string dir)
        {
            try
            {
                foreach (var exe in Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly))
                    if (Executables.Contains(Path.GetFileName(exe))) return true;
            }
            catch { }
            return false;
        }
    }

    private static Inventory BuildInventory()
    {
        var inv = new Inventory();

        void ReadUninstall(RegistryKey hive, string path)
        {
            using var parent = hive.OpenSubKey(path);
            if (parent is null) return;

            foreach (var sub in parent.GetSubKeyNames())
            {
                using var k = parent.OpenSubKey(sub);
                if (k is null) continue;

                foreach (var value in new[] { "DisplayName", "Publisher" })
                {
                    if (k.GetValue(value) is string s && s.Length > 2)
                    {
                        var n = Normalize(s);
                        if (n.Length >= 3) inv.Names.Add(n);
                    }
                }

                if (k.GetValue("InstallLocation") is string loc && loc.Length > 3)
                {
                    try
                    {
                        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(loc)).TrimEnd('\\');
                        if (full.Length > 3) inv.Locations.Add(full);
                    }
                    catch { }
                }

                if (k.GetValue("DisplayIcon") is string icon)
                {
                    var exe = icon.Split(',')[0].Trim('"');
                    if (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        inv.Executables.Add(Path.GetFileName(exe));
                }
            }
        }

        foreach (var (hive, path) in new (RegistryKey, string)[]
                 {
                     (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                     (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
                     (Registry.CurrentUser,  @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                 })
        {
            try { ReadUninstall(hive, path); } catch (Exception ex) { Log.Trace("Инвентарь: " + ex.Message); }
        }

        // Store packages live outside the uninstall registry.
        try
        {
            using var pkg = Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (pkg is not null)
            {
                foreach (var sub in pkg.GetSubKeyNames())
                {
                    var family = sub.Split('_')[0];
                    var n = Normalize(family);
                    if (n.Length >= 3) inv.Names.Add(n);
                }
            }
        }
        catch { }

        // App Paths gives us well-known executables regardless of installer type.
        foreach (var (hive, path) in new (RegistryKey, string)[]
                 {
                     (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"),
                     (Registry.CurrentUser,  @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"),
                 })
        {
            try
            {
                using var k = hive.OpenSubKey(path);
                if (k is null) continue;
                foreach (var sub in k.GetSubKeyNames())
                {
                    inv.Executables.Add(sub);
                    var n = Normalize(Path.GetFileNameWithoutExtension(sub));
                    if (n.Length >= 3) inv.Names.Add(n);
                }
            }
            catch { }
        }

        return inv;
    }

    /// <summary>Lowercase, letters and digits only — "Adobe Acrobat (64-bit)" becomes "adobeacrobat64bit".</summary>
    private static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }
}
