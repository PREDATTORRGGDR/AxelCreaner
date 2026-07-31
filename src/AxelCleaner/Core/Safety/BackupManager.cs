using System.IO;
using System.Text.Json;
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
    public static List<BackupRecord> LoadIndex()
    {
        try
        {
            if (!File.Exists(IndexFile)) return new List<BackupRecord>();
            return JsonSerializer.Deserialize<List<BackupRecord>>(File.ReadAllText(IndexFile))
                   ?? new List<BackupRecord>();
        }
        catch { return new List<BackupRecord>(); }
    }

    private static void Append(BackupRecord record)
    {
        try
        {
            var list = LoadIndex();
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

    /// <summary>Empties the quarantine now, reclaiming the space it holds.</summary>
    public static long PurgeQuarantineNow()
    {
        var before = QuarantineSize();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(Paths.Quarantine))
            {
                try { Directory.Delete(dir, recursive: true); }
                catch (Exception ex) { Log.Trace($"Карантин {dir}: {ex.Message}"); }
            }
        }
        catch (Exception ex) { Log.Warn("Очистка карантина: " + ex.Message); }

        var freed = before - QuarantineSize();
        Log.Good($"Карантин очищен, освобождено {Humanize.Bytes(freed)}.");
        return freed;
    }

    /// <summary>Deletes quarantine sessions older than the retention window.</summary>
    public static void PurgeQuarantine(int keepDays)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(Paths.Quarantine))
            {
                if (Directory.GetCreationTime(dir) >= DateTime.Now.AddDays(-keepDays)) continue;
                Directory.Delete(dir, recursive: true);
                Log.Trace("Карантин очищен: " + Path.GetFileName(dir));
            }
        }
        catch (Exception ex) { Log.Trace("Очистка карантина: " + ex.Message); }
    }

    private static string Sanitize(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '-');
        return s.Replace(' ', '-').ToLowerInvariant();
    }
}
