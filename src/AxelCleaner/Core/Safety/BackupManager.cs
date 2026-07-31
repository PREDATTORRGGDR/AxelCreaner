using System.IO;
using System.Text.Json;
using AxelCleaner.Core.Deep;
using AxelCleaner.Core.Infrastructure;
using Microsoft.Win32;

namespace AxelCleaner.Core.Safety;

public sealed record BackupRecord(
    string Id,
    string Kind,
    string Title,
    DateTime Created,
    string Path,
    string? Note = null);

/// <summary>
/// Everything reversible lives here: system restore points, .reg exports,
/// JSON snapshots of service/startup/task state, and the file quarantine.
/// </summary>
public static class BackupManager
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string IndexFile => Path.Combine(Paths.Backups, "index.json");

    // ── index ─────────────────────────────────────────────────────

    /// <summary>Everything the index file holds, including records whose files are gone.</summary>
    private static List<BackupRecord> LoadIndexRaw()
    {
        try
        {
            if (!File.Exists(IndexFile)) return new List<BackupRecord>();
            return JsonSerializer.Deserialize<List<BackupRecord>>(File.ReadAllText(IndexFile))
                   ?? new List<BackupRecord>();
        }
        catch { return new List<BackupRecord>(); }
    }

    /// <summary>Only the records that still have something behind them on disk.</summary>
    public static List<BackupRecord> LoadIndex() => LoadIndexRaw().Where(Exists).ToList();

    private static void Append(BackupRecord record)
    {
        try
        {
            var list = LoadIndexRaw();
            list.Insert(0, record);
            File.WriteAllText(IndexFile, JsonSerializer.Serialize(list, Json));
        }
        catch (Exception ex) { Log.Warn("Не удалось обновить индекс резервных копий: " + ex.Message); }
    }

    private static string NewId() => DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");

    // ── system restore point ──────────────────────────────────────
    /// <summary>
    /// Creates a restore point. Windows throttles these to one per 24 h by default;
    /// we relax the throttle for the duration of the call and put it back afterwards.
    /// </summary>
    public static async Task<bool> CreateRestorePointAsync(string description, CancellationToken ct = default)
    {
        Log.Info($"Создаю точку восстановления «{description}»…");

        object? previousFrequency = null;
        const string srKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore";
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(srKey, writable: true);
            if (key is not null)
            {
                previousFrequency = key.GetValue("SystemRestorePointCreationFrequency");
                key.SetValue("SystemRestorePointCreationFrequency", 0, RegistryValueKind.DWord);
            }
        }
        catch (Exception ex) { Log.Trace("Не удалось снять ограничение частоты точек: " + ex.Message); }

        try
        {
            var script = $"Checkpoint-Computer -Description '{description.Replace("'", "''")}' " +
                         "-RestorePointType 'MODIFY_SETTINGS' -ErrorAction Stop";
            var r = await Shell.PowerShellAsync(script, 240_000, ct).ConfigureAwait(false);

            if (r.Ok)
            {
                Log.Good("Точка восстановления создана.");
                Append(new BackupRecord(NewId(), "restore-point", description, DateTime.Now, "система"));
                return true;
            }

            Log.Warn("Точка восстановления не создана. " +
                     "Скорее всего защита системы отключена — включите её в «Свойства системы → Защита системы». " +
                     r.All.Trim());
            return false;
        }
        finally
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(srKey, writable: true);
                if (key is not null)
                {
                    if (previousFrequency is null) key.DeleteValue("SystemRestorePointCreationFrequency", false);
                    else key.SetValue("SystemRestorePointCreationFrequency", previousFrequency, RegistryValueKind.DWord);
                }
            }
            catch { /* best effort */ }
        }
    }

    // ── registry export ───────────────────────────────────────────
    /// <summary>Exports one key with reg.exe. <paramref name="key"/> uses full hive names (HKLM\...).</summary>
    public static async Task<string?> ExportRegistryAsync(string key, string title, CancellationToken ct = default)
    {
        var id = NewId();
        var file = Path.Combine(Paths.Backups, $"reg-{id}-{Sanitize(title)}.reg");
        var r = await Shell.RunAsync("reg.exe", $"export \"{key}\" \"{file}\" /y", 120_000, ct).ConfigureAwait(false);

        if (r.Ok && File.Exists(file))
        {
            Append(new BackupRecord(id, "registry", title, DateTime.Now, file, key));
            Log.Good($"Резервная копия реестра: {Path.GetFileName(file)}");
            return file;
        }

        Log.Warn($"Не удалось выгрузить ветку {key}: {r.All.Trim()}");
        return null;
    }

    /// <summary>Writes a .reg file that recreates the supplied values verbatim.</summary>
    public static string? WriteRegSnippet(string title, IEnumerable<string> regFileLines)
    {
        try
        {
            var id = NewId();
            var file = Path.Combine(Paths.Backups, $"reg-{id}-{Sanitize(title)}.reg");
            var body = new List<string> { "Windows Registry Editor Version 5.00", "" };
            body.AddRange(regFileLines);
            File.WriteAllLines(file, body, System.Text.Encoding.Unicode);
            Append(new BackupRecord(id, "registry", title, DateTime.Now, file));
            return file;
        }
        catch (Exception ex)
        {
            Log.Warn("Не удалось записать .reg-снимок: " + ex.Message);
            return null;
        }
    }

    // ── JSON state snapshot ───────────────────────────────────────
    public static string? SaveSnapshot<T>(string kind, string title, T payload)
    {
        try
        {
            var id = NewId();
            var file = Path.Combine(Paths.Backups, $"{kind}-{id}.json");
            File.WriteAllText(file, JsonSerializer.Serialize(payload, Json));
            Append(new BackupRecord(id, kind, title, DateTime.Now, file));
            Log.Good($"Снимок состояния сохранён: {Path.GetFileName(file)}");
            return file;
        }
        catch (Exception ex)
        {
            Log.Warn("Не удалось сохранить снимок состояния: " + ex.Message);
            return null;
        }
    }

    public static T? LoadSnapshot<T>(string file)
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(file)); }
        catch { return default; }
    }

    // ── quarantine ────────────────────────────────────────────────
    /// <summary>
    /// Moves a file into the quarantine instead of deleting it, preserving enough
    /// information to put it back. Returns false when the move failed.
    /// </summary>
    public static bool Quarantine(string sourcePath, string sessionId, out string? stored)
    {
        stored = null;
        try
        {
            var session = Path.Combine(Paths.Quarantine, sessionId);
            var rel = sourcePath.Replace(":", "").TrimStart('\\', '/');
            var dest = Path.Combine(session, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(sourcePath, dest);
            stored = dest;
            return true;
        }
        catch { return false; }
    }

    public static void SealQuarantineSession(string sessionId, int fileCount, long bytes)
    {
        if (fileCount == 0) return;
        var dir = Path.Combine(Paths.Quarantine, sessionId);
        Append(new BackupRecord(sessionId, "quarantine",
            $"Карантин: {Humanize.Files(fileCount)}, {Humanize.Bytes(bytes)}",
            DateTime.Now, dir));
    }

    /// <summary>Puts every file of a quarantine session back where it came from.</summary>
    public static int RestoreQuarantine(string sessionDir)
    {
        var restored = 0;
        if (!Directory.Exists(sessionDir)) return 0;

        foreach (var file in Directory.EnumerateFiles(sessionDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                var rel = Path.GetRelativePath(sessionDir, file);
                // "C\Users\..." → "C:\Users\..."
                var target = rel.Length > 1 && rel[1] == '\\'
                    ? rel[0] + ":" + rel[1..]
                    : rel;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(file, target, overwrite: true);
                restored++;
            }
            catch (Exception ex) { Log.Trace($"Восстановление {file} не удалось: {ex.Message}"); }
        }

        // The session folder is now empty (or holds only what could not be moved back).
        // Clear it out and drop the record, otherwise the entry lingers in the list forever.
        if (!Directory.EnumerateFiles(sessionDir, "*", SearchOption.AllDirectories).Any())
        {
            ForceDelete.DeleteDirectory(sessionDir, allowReboot: false);
            PruneIndex();
        }

        Log.Good($"Восстановлено из карантина: {Humanize.Files(restored)}");
        return restored;
    }

    /// <summary>Total bytes the quarantine is currently holding on the disk.</summary>
    public static long QuarantineSize()
    {
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(Paths.Quarantine, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    /// <summary>
    /// Empties the quarantine now, reclaiming the space it holds.
    ///
    /// Plain <see cref="Directory.Delete(string,bool)"/> is not enough here. Quarantined
    /// files keep their original attributes, so read-only and system flags block removal;
    /// worse, the store mirrors the full original path underneath its own folder, which
    /// pushes a lot of entries past the 260-character limit. Both are handled by
    /// <see cref="ForceDelete"/>, which prefixes paths with \\?\ and clears attributes.
    /// </summary>
    public static long PurgeQuarantineNow()
    {
        var before = QuarantineSize();
        var failed = 0;

        // Materialise first: deleting while the enumerator is live skips entries.
        string[] dirs, looseFiles;
        try { dirs = Directory.GetDirectories(Paths.Quarantine); } catch { dirs = Array.Empty<string>(); }
        try { looseFiles = Directory.GetFiles(Paths.Quarantine); } catch { looseFiles = Array.Empty<string>(); }

        foreach (var dir in dirs)
        {
            var outcome = ForceDelete.DeleteDirectory(dir, allowReboot: false);
            if (outcome.Result != ForceResult.Deleted || Directory.Exists(dir))
            {
                failed++;
                Log.Trace($"Карантин {Path.GetFileName(dir)}: {outcome.Detail}");
            }
        }

        // Stray files sitting directly in the store root were previously ignored entirely.
        foreach (var file in looseFiles)
        {
            if (ForceDelete.DeleteFile(file, allowReboot: false).Result != ForceResult.Deleted) failed++;
        }

        PruneIndex();

        var freed = before - QuarantineSize();

        if (failed > 0)
            Log.Warn($"Карантин очищен частично: освобождено {Humanize.Bytes(freed)}, " +
                     $"не удалось удалить объектов: {failed}. Обычно это файлы, занятые работающей программой.");
        else
            Log.Good($"Карантин очищен, освобождено {Humanize.Bytes(freed)}.");

        return freed;
    }

    /// <summary>
    /// Drops index records whose file or folder is gone. Without this the list keeps
    /// showing backups that were already deleted, and no amount of refreshing helps.
    /// </summary>
    public static int PruneIndex()
    {
        try
        {
            var list = LoadIndexRaw();
            var alive = list.Where(Exists).ToList();
            var removed = list.Count - alive.Count;

            if (removed > 0)
            {
                File.WriteAllText(IndexFile, JsonSerializer.Serialize(alive, Json));
                Log.Trace($"Из журнала резервных копий убрано мёртвых записей: {removed}.");
            }

            return removed;
        }
        catch (Exception ex)
        {
            Log.Trace("Чистка журнала резервных копий: " + ex.Message);
            return 0;
        }
    }

    /// <summary>Restore points live in the system, not on our disk — they always count as present.</summary>
    private static bool Exists(BackupRecord r) =>
        r.Kind == "restore-point" || File.Exists(r.Path) || Directory.Exists(r.Path);

    /// <summary>Deletes quarantine sessions older than the retention window.</summary>
    public static void PurgeQuarantine(int keepDays)
    {
        try
        {
            string[] dirs;
            try { dirs = Directory.GetDirectories(Paths.Quarantine); } catch { return; }

            foreach (var dir in dirs)
            {
                if (Directory.GetCreationTime(dir) >= DateTime.Now.AddDays(-keepDays)) continue;

                // Same reasoning as PurgeQuarantineNow: attributes and long paths.
                ForceDelete.DeleteDirectory(dir, allowReboot: false);
                Log.Trace("Карантин очищен по сроку: " + Path.GetFileName(dir));
            }
        }
        catch (Exception ex) { Log.Trace("Очистка карантина: " + ex.Message); }
        finally { PruneIndex(); }
    }

    private static string Sanitize(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '-');
        return s.Replace(' ', '-').ToLowerInvariant();
    }
}
