using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using AxelCleaner.Core.Infrastructure;

namespace AxelCleaner.Core.Deep;

/// <summary>
/// Space that Explorer does not show and no mainstream cleaner touches:
/// shadow copies, superseded drivers, WSL and Docker virtual disks, the search
/// index, Recall snapshots. Typically the biggest single win on a full drive.
/// </summary>
public sealed class BlindZone : ObservableObject
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string Consequence { get; init; }
    public string Location { get; init; } = "";

    /// <summary>Reclaiming this needs an explicit, separate confirmation.</summary>
    public bool IsDestructive { get; init; }

    /// <summary>Shrinks a virtual disk in place rather than deleting anything.</summary>
    public bool IsCompaction { get; init; }

    public Func<CancellationToken, Task<long>>? Reclaim { get; init; }

    private long _size;
    public long Size { get => _size; set { if (Set(ref _size, value)) { Raise(nameof(SizeText)); Raise(nameof(HasSpace)); } } }

    private string _detail = "";
    public string Detail { get => _detail; set => Set(ref _detail, value); }

    private bool _busy;
    public bool IsBusy { get => _busy; set => Set(ref _busy, value); }

    private bool _selected;
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }

    public bool HasSpace => Size > 0;
    public string SizeText => Size > 0 ? Humanize.Bytes(Size) : "—";
}

public static class BlindZoneScanner
{
    public static List<BlindZone> Build() => new()
    {
        ShadowCopies(),
        DriverStore(),
        WslDisks(),
        DockerDisks(),
        SearchIndex(),
        RecallSnapshots(),
        HyperV(),
        AlternateStreams(),
    };

    /// <summary>Measures every zone. Each probe is independent and never throws.</summary>
    public static async Task MeasureAsync(
        IEnumerable<BlindZone> zones, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        foreach (var z in zones)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(z.Name);
            z.IsBusy = true;
            try { await Measure(z, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Log.Trace($"{z.Name}: {ex.Message}"); }
            finally { z.IsBusy = false; }
        }
    }

    private static async Task Measure(BlindZone z, CancellationToken ct)
    {
        switch (z.Id)
        {
            case "vss": await MeasureShadowCopies(z, ct).ConfigureAwait(false); break;
            case "driverstore": await MeasureDriverStore(z, ct).ConfigureAwait(false); break;
            case "wsl": MeasureVhdx(z, WslVhdxFiles()); break;
            case "docker": MeasureVhdx(z, DockerVhdxFiles()); break;
            case "searchindex": MeasureFiles(z, SearchIndexFiles()); break;
            case "recall": MeasureDir(z, RecallDir()); break;
            case "hyperv": MeasureVhdx(z, HyperVFiles()); break;
            case "ads": await MeasureAdsAsync(z, ct).ConfigureAwait(false); break;
        }
    }

    // ── shadow copies ─────────────────────────────────────────────

    private static BlindZone ShadowCopies() => new()
    {
        Id = "vss",
        Name = "Теневые копии тома",
        Description = "Снимки System Restore и «Предыдущих версий». Не видны в проводнике и не входят ни в один подсчёт занятого места.",
        Consequence = "Пропадут все точки восстановления и возможность вернуть предыдущие версии файлов. Защита системы продолжит работать и создаст новые точки.",
        Location = "Служба теневого копирования тома",
        IsDestructive = true,
        Reclaim = ReclaimShadowCopies
    };

    private static async Task MeasureShadowCopies(BlindZone z, CancellationToken ct)
    {
        var r = await Shell.RunAsync("vssadmin.exe", "list shadowstorage", 60_000, ct).ConfigureAwait(false);

        // "Используется места в хранилище теневых копий: 12,5 ГБ (3%)" / "Used Shadow Copy Storage space: ..."
        var m = Regex.Match(r.All, @"(?:Used|spolz|Использ)\w*[^:]*:\s*([\d\s.,]+)\s*(KB|МБ|MB|ГБ|GB|ТБ|TB|КБ)",
                            RegexOptions.IgnoreCase);
        if (m.Success) z.Size = ParseSize(m.Groups[1].Value, m.Groups[2].Value);

        var count = Regex.Matches(r.All, @"Shadow Copy Volume|Том теневой копии").Count;
        var listing = await Shell.RunAsync("vssadmin.exe", "list shadows", 60_000, ct).ConfigureAwait(false);
        var shadows = Regex.Matches(listing.All, @"Shadow Copy ID|Идентификатор теневой копии").Count;

        z.Detail = shadows > 0
            ? $"снимков: {shadows}"
            : count > 0 ? "хранилище выделено, снимков нет" : "снимков нет";
    }

    private static async Task<long> ReclaimShadowCopies(CancellationToken ct)
    {
        var before = await ShadowStorageBytes(ct).ConfigureAwait(false);
        Log.Info("Удаляю теневые копии…");

        var r = await Shell.RunAsync("vssadmin.exe", $"delete shadows /for={Paths.SystemDrive.TrimEnd('\\')} /all /quiet",
                                     300_000, ct).ConfigureAwait(false);
        if (!r.Ok) Log.Warn("vssadmin: " + r.All.Trim());

        var after = await ShadowStorageBytes(ct).ConfigureAwait(false);
        return Math.Max(0, before - after);
    }

    private static async Task<long> ShadowStorageBytes(CancellationToken ct)
    {
        var r = await Shell.RunAsync("vssadmin.exe", "list shadowstorage", 60_000, ct).ConfigureAwait(false);
        var m = Regex.Match(r.All, @"(?:Used|Использ)\w*[^:]*:\s*([\d\s.,]+)\s*(KB|КБ|MB|МБ|GB|ГБ|TB|ТБ)",
                            RegexOptions.IgnoreCase);
        return m.Success ? ParseSize(m.Groups[1].Value, m.Groups[2].Value) : 0;
    }

    // ── driver store ──────────────────────────────────────────────

    private static BlindZone DriverStore() => new()
    {
        Id = "driverstore",
        Name = "Устаревшие версии драйверов",
        Description = "DriverStore хранит каждую когда-либо установленную версию драйвера. После нескольких обновлений видеокарты там оседает 5–15 ГБ.",
        Consequence = "Откатить драйвер на предыдущую версию станет нельзя. Действующие драйверы не трогаются.",
        Location = @"%WINDIR%\System32\DriverStore\FileRepository",
        IsDestructive = true,
        Reclaim = ReclaimDriverStore
    };

    private static async Task MeasureDriverStore(BlindZone z, CancellationToken ct)
    {
        var repo = Path.Combine(Paths.WinDir, "System32", "DriverStore", "FileRepository");
        var superseded = await SupersededDriversAsync(ct).ConfigureAwait(false);

        long size = 0;
        foreach (var d in superseded)
        {
            var dir = Directory.Exists(repo)
                ? Directory.EnumerateDirectories(repo, Path.GetFileNameWithoutExtension(d.OriginalName) + "*")
                           .FirstOrDefault()
                : null;
            if (dir is not null) size += DirSize(dir);
        }

        z.Size = size;
        z.Detail = superseded.Count == 0
            ? "устаревших пакетов нет"
            : $"устаревших пакетов: {superseded.Count}";
    }

    private readonly record struct DriverPackage(string PublishedName, string OriginalName, string Provider, string Version);

    private static async Task<List<DriverPackage>> SupersededDriversAsync(CancellationToken ct)
    {
        var r = await Shell.RunAsync("pnputil.exe", "/enum-drivers", 180_000, ct).ConfigureAwait(false);
        var packages = new List<DriverPackage>();

        string pub = "", orig = "", prov = "", ver = "";
        foreach (var raw in r.StdOut.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                if (pub.Length > 0) packages.Add(new DriverPackage(pub, orig, prov, ver));
                pub = orig = prov = ver = "";
                continue;
            }

            var idx = line.IndexOf(':');
            if (idx < 0) continue;
            var key = line[..idx].Trim().ToLowerInvariant();
            var val = line[(idx + 1)..].Trim();

            if (key.Contains("published") || key.Contains("опублик")) pub = val;
            else if (key.Contains("original") || key.Contains("исходн")) orig = val;
            else if (key.Contains("provider") || key.Contains("поставщ")) prov = val;
            else if (key.Contains("version") || key.Contains("верси")) ver = val;
        }
        if (pub.Length > 0) packages.Add(new DriverPackage(pub, orig, prov, ver));

        // Within one original INF + provider, everything but the newest version is dead weight.
        var superseded = new List<DriverPackage>();
        foreach (var group in packages.GroupBy(p => (p.OriginalName.ToLowerInvariant(), p.Provider.ToLowerInvariant())))
        {
            if (group.Count() < 2) continue;
            var ordered = group.OrderByDescending(p => ParseVersion(p.Version)).ToList();
            superseded.AddRange(ordered.Skip(1));
        }

        return superseded;
    }

    private static Version ParseVersion(string raw)
    {
        var m = Regex.Match(raw, @"(\d+)\.(\d+)\.(\d+)\.(\d+)");
        return m.Success && Version.TryParse(m.Value, out var v) ? v : new Version(0, 0);
    }

    private static async Task<long> ReclaimDriverStore(CancellationToken ct)
    {
        var superseded = await SupersededDriversAsync(ct).ConfigureAwait(false);
        if (superseded.Count == 0) return 0;

        var repo = Path.Combine(Paths.WinDir, "System32", "DriverStore", "FileRepository");
        long freed = 0;

        foreach (var d in superseded)
        {
            ct.ThrowIfCancellationRequested();

            var dir = Directory.Exists(repo)
                ? Directory.EnumerateDirectories(repo, Path.GetFileNameWithoutExtension(d.OriginalName) + "*")
                           .FirstOrDefault()
                : null;
            var before = dir is null ? 0 : DirSize(dir);

            var r = await Shell.RunAsync("pnputil.exe", $"/delete-driver {d.PublishedName}", 60_000, ct)
                               .ConfigureAwait(false);

            if (r.Ok)
            {
                freed += before;
                Log.Trace($"Удалён пакет драйвера {d.PublishedName} ({d.Provider} {d.Version})");
            }
            else
            {
                // Drivers currently bound to a device refuse to go, which is correct.
                Log.Trace($"{d.PublishedName}: используется устройством, пропускаю");
            }
        }

        Log.Good($"Устаревших драйверов удалено: освобождено {Humanize.Bytes(freed)}.");
        return freed;
    }

    // ── virtual disks ─────────────────────────────────────────────

    private static BlindZone WslDisks() => new()
    {
        Id = "wsl",
        Name = "Виртуальные диски WSL",
        Description = "ext4.vhdx растёт при работе и никогда не сжимается сам: удалили 20 ГБ внутри Linux — на Windows место не вернулось.",
        Consequence = "Ничего. Данные внутри дистрибутива остаются на месте, сжимается только пустое пространство файла.",
        Location = @"%LOCALAPPDATA%\Packages\...\ext4.vhdx",
        IsCompaction = true,
        Reclaim = ct => CompactVhdxAsync(WslVhdxFiles(), shutdownWsl: true, ct)
    };

    private static BlindZone DockerDisks() => new()
    {
        Id = "docker",
        Name = "Виртуальные диски Docker",
        Description = "Образы и слои Docker Desktop живут в vhdx, который тоже только растёт. После prune файл остаётся прежнего размера.",
        Consequence = "Ничего. Сжимается только неиспользуемое пространство внутри файла.",
        Location = @"%LOCALAPPDATA%\Docker\wsl\...\ext4.vhdx",
        IsCompaction = true,
        Reclaim = ct => CompactVhdxAsync(DockerVhdxFiles(), shutdownWsl: true, ct)
    };

    private static BlindZone HyperV() => new()
    {
        Id = "hyperv",
        Name = "Виртуальные диски Hyper-V",
        Description = "Динамические vhdx виртуальных машин, выросшие до максимума и не сжатые обратно.",
        Consequence = "Ничего, если машина выключена. Сжатие включённой машины пропускается.",
        Location = @"%PUBLIC%\Documents\Hyper-V, C:\ProgramData\Microsoft\Windows\Virtual Hard Disks",
        IsCompaction = true,
        Reclaim = ct => CompactVhdxAsync(HyperVFiles(), shutdownWsl: false, ct)
    };

    private static List<string> WslVhdxFiles()
    {
        var found = new List<string>();
        var packages = Path.Combine(Paths.LocalAppData, "Packages");

        foreach (var root in new[] { packages, Path.Combine(Paths.LocalAppData, "wsl") })
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "*.vhdx", SearchOption.AllDirectories))
                    found.Add(f);
            }
            catch { /* long paths / access */ }
        }

        return found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> DockerVhdxFiles()
    {
        var found = new List<string>();
        foreach (var root in new[]
                 {
                     Path.Combine(Paths.LocalAppData, "Docker", "wsl"),
                     Path.Combine(Paths.LocalAppData, "DockerDesktop"),
                 })
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "*.vhdx", SearchOption.AllDirectories))
                    found.Add(f);
            }
            catch { }
        }
        return found;
    }

    private static List<string> HyperVFiles()
    {
        var found = new List<string>();
        foreach (var root in new[]
                 {
                     Path.Combine(Paths.ProgramData, "Microsoft", "Windows", "Virtual Hard Disks"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), "Hyper-V"),
                 })
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "*.vhdx", SearchOption.AllDirectories))
                    found.Add(f);
            }
            catch { }
        }
        return found;
    }

    private static void MeasureVhdx(BlindZone z, List<string> files)
    {
        long total = 0;
        foreach (var f in files)
        {
            try { total += new FileInfo(f).Length; } catch { }
        }

        z.Size = total;
        z.Detail = files.Count == 0 ? "не найдено" : $"файлов: {files.Count}";
    }

    /// <summary>
    /// Shrinks vhdx files in place. Uses Optimize-VHD when Hyper-V tools are present,
    /// otherwise falls back to diskpart's compact vdisk, which needs no extra features.
    /// </summary>
    private static async Task<long> CompactVhdxAsync(List<string> files, bool shutdownWsl, CancellationToken ct)
    {
        if (files.Count == 0) return 0;

        if (shutdownWsl)
        {
            Log.Info("Останавливаю WSL перед сжатием…");
            await Shell.RunAsync("wsl.exe", "--shutdown", 60_000, ct).ConfigureAwait(false);
            await Task.Delay(2000, ct).ConfigureAwait(false);
        }

        var hasOptimize = (await Shell.PowerShellAsync(
            "if (Get-Command Optimize-VHD -ErrorAction SilentlyContinue) { 'yes' }", 30_000, ct)
            .ConfigureAwait(false)).StdOut.Contains("yes");

        long freed = 0;

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();

            long before;
            try { before = new FileInfo(file).Length; } catch { continue; }

            Log.Info($"Сжимаю {Path.GetFileName(file)} ({Humanize.Bytes(before)})…");

            ProcResult r;
            if (hasOptimize)
            {
                r = await Shell.PowerShellAsync(
                    $"Optimize-VHD -Path '{file.Replace("'", "''")}' -Mode Full -ErrorAction Stop",
                    1_800_000, ct).ConfigureAwait(false);
            }
            else
            {
                var script = Path.Combine(Path.GetTempPath(), "axel-compact.txt");
                await File.WriteAllTextAsync(script,
                    $"select vdisk file=\"{file}\"{Environment.NewLine}attach vdisk readonly{Environment.NewLine}" +
                    $"compact vdisk{Environment.NewLine}detach vdisk{Environment.NewLine}exit{Environment.NewLine}",
                    ct).ConfigureAwait(false);

                r = await Shell.RunAsync("diskpart.exe", $"/s \"{script}\"", 1_800_000, ct).ConfigureAwait(false);
                try { File.Delete(script); } catch { }
            }

            long after;
            try { after = new FileInfo(file).Length; } catch { continue; }

            var gain = before - after;
            if (gain > 0)
            {
                freed += gain;
                Log.Good($"{Path.GetFileName(file)}: освобождено {Humanize.Bytes(gain)}");
            }
            else if (!r.Ok)
            {
                Log.Warn($"{Path.GetFileName(file)}: сжать не удалось — файл занят или машина запущена");
            }
        }

        return freed;
    }

    // ── search index ──────────────────────────────────────────────

    private static BlindZone SearchIndex() => new()
    {
        Id = "searchindex",
        Name = "База индекса поиска",
        Description = "Windows.edb хранит индекс содержимого файлов и почты. На машине с большим архивом разрастается до 5–15 ГБ.",
        Consequence = "Поиск по содержимому временно перестанет находить файлы, пока индекс не построится заново. Сами файлы не трогаются.",
        Location = @"%PROGRAMDATA%\Microsoft\Search\Data",
        IsDestructive = true,
        Reclaim = ReclaimSearchIndex
    };

    private static List<string> SearchIndexFiles()
    {
        var dir = Path.Combine(Paths.ProgramData, "Microsoft", "Search", "Data", "Applications", "Windows");
        if (!Directory.Exists(dir)) return new List<string>();
        try { return Directory.EnumerateFiles(dir, "*.edb").ToList(); }
        catch { return new List<string>(); }
    }

    private static async Task<long> ReclaimSearchIndex(CancellationToken ct)
    {
        var files = SearchIndexFiles();
        long before = 0;
        foreach (var f in files) { try { before += new FileInfo(f).Length; } catch { } }
        if (before == 0) return 0;

        Log.Info("Останавливаю службу поиска…");
        await Shell.RunAsync("net.exe", "stop WSearch /y", 120_000, ct).ConfigureAwait(false);
        await Task.Delay(1500, ct).ConfigureAwait(false);

        long freed = 0;
        foreach (var f in files)
        {
            try { var s = new FileInfo(f).Length; File.Delete(f); freed += s; }
            catch (Exception ex) { Log.Trace($"{f}: {ex.Message}"); }
        }

        await Shell.RunAsync("net.exe", "start WSearch", 120_000, ct).ConfigureAwait(false);
        Log.Info("Служба поиска запущена, индекс будет построен заново в фоне.");
        return freed;
    }

    // ── Recall ────────────────────────────────────────────────────

    private static BlindZone RecallSnapshots() => new()
    {
        Id = "recall",
        Name = "Снимки Recall",
        Description = "Windows 11 24H2 и новее делает скриншоты экрана каждые несколько секунд для поиска по истории действий.",
        Consequence = "Вся история снимков будет удалена безвозвратно. Сама функция останется включённой — отключить её можно в разделе настроек системы.",
        Location = @"%LOCALAPPDATA%\CoreAIPlatform.00\UKP",
        IsDestructive = true,
        Reclaim = ct => Task.Run(() => DeleteDir(RecallDir()), ct)
    };

    private static string RecallDir() => Path.Combine(Paths.LocalAppData, "CoreAIPlatform.00", "UKP");

    // ── alternate data streams ────────────────────────────────────

    private static BlindZone AlternateStreams() => new()
    {
        Id = "ads",
        Name = "Метки Zone.Identifier",
        Description = "Каждый скачанный файл несёт скрытый поток с отметкой «получен из интернета». Из-за него Windows ругается при запуске и блокирует содержимое архивов.",
        Consequence = "Пропадёт предупреждение SmartScreen при открытии этих файлов. Сами файлы не меняются.",
        Location = "Загрузки, Рабочий стол, Документы",
        Reclaim = ct => Task.Run(() => StripZoneIdentifiers(ct), ct)
    };

    private static readonly string[] AdsRoots =
    {
        "Downloads", "Desktop", "Documents"
    };

    private static async Task MeasureAdsAsync(BlindZone z, CancellationToken ct)
    {
        var count = await Task.Run(() => CountZoneIdentifiers(ct), ct).ConfigureAwait(false);
        z.Size = count * 26L; // the stream itself is tiny; the annoyance is not
        z.Detail = count == 0 ? "помеченных файлов нет" : $"помечено файлов: {count:N0}";
    }

    private static int CountZoneIdentifiers(CancellationToken ct)
    {
        var count = 0;
        foreach (var file in AdsCandidates(ct))
        {
            if (File.Exists(file + ":Zone.Identifier")) count++;
            if (count > 50_000) break;
        }
        return count;
    }

    private static long StripZoneIdentifiers(CancellationToken ct)
    {
        var removed = 0;
        foreach (var file in AdsCandidates(ct))
        {
            var stream = file + ":Zone.Identifier";
            if (!File.Exists(stream)) continue;
            try { File.Delete(stream); removed++; }
            catch { }
        }

        Log.Good($"Снято меток «получен из интернета»: {removed:N0}.");
        return removed * 26L;
    }

    private static IEnumerable<string> AdsCandidates(CancellationToken ct)
    {
        foreach (var name in AdsRoots)
        {
            var root = Path.Combine(Paths.UserProfile, name);
            if (!Directory.Exists(root)) continue;

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories); }
            catch { continue; }

            foreach (var f in files)
            {
                if (ct.IsCancellationRequested) yield break;
                yield return f;
            }
        }
    }

    // ── helpers ───────────────────────────────────────────────────

    private static void MeasureFiles(BlindZone z, List<string> files)
    {
        long total = 0;
        foreach (var f in files) { try { total += new FileInfo(f).Length; } catch { } }
        z.Size = total;
        z.Detail = files.Count == 0 ? "не найдено" : $"файлов: {files.Count}";
    }

    private static void MeasureDir(BlindZone z, string dir)
    {
        z.Size = DirSize(dir);
        z.Detail = z.Size > 0 ? "" : "не найдено";
    }

    internal static long DirSize(string path)
    {
        if (!Directory.Exists(path)) return 0;
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    private static long DeleteDir(string path)
    {
        var before = DirSize(path);
        if (before == 0) return 0;
        try { Directory.Delete(path, recursive: true); }
        catch (Exception ex) { Log.Warn($"{path}: {ex.Message}"); }
        return Math.Max(0, before - DirSize(path));
    }

    private static long ParseSize(string number, string unit)
    {
        var cleaned = number.Replace(" ", "").Replace("\u00A0", "").Replace(",", ".");
        if (!double.TryParse(cleaned, System.Globalization.NumberStyles.Any,
                             System.Globalization.CultureInfo.InvariantCulture, out var value))
            return 0;

        var factor = unit.ToUpperInvariant() switch
        {
            "KB" or "КБ" => 1024L,
            "MB" or "МБ" => 1024L * 1024,
            "GB" or "ГБ" => 1024L * 1024 * 1024,
            "TB" or "ТБ" => 1024L * 1024 * 1024 * 1024,
            _ => 1L
        };

        return (long)(value * factor);
    }
}
