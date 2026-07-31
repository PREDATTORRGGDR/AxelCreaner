using System.Collections.Generic;
using System.IO;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;

namespace AxelCleaner.Core.Cleaning;

public sealed record ScanProgress(string Current, int Done, int Total, long BytesSoFar)
{
    /// <summary>The exact file or step being handled right now.</summary>
    public string Detail { get; init; } = "";

    public int FilesDone { get; init; }
    public int FilesBlocked { get; init; }
}

public sealed record ScanSummary(long Bytes, int Files, TimeSpan Elapsed);

public sealed record CleanSummary(
    long FreedBytes,
    long QuarantinedBytes,
    long PendingRebootBytes,
    long BlockedBytes,
    int RemovedFiles,
    int BlockedFiles,
    IReadOnlyList<string> BlockingApps,
    TimeSpan Elapsed)
{
    public static readonly CleanSummary Empty =
        new(0, 0, 0, 0, 0, 0, Array.Empty<string>(), TimeSpan.Zero);
}

public sealed record CleanOptions
{
    /// <summary>
    /// Move irreversible deletions to the quarantine instead of removing them.
    /// Quarantined files still occupy the disk until the retention window expires.
    /// </summary>
    public bool UseQuarantine { get; init; }

    /// <summary>Overwrite file contents before deleting (slow; for privacy sweeps).</summary>
    public bool ShredFiles { get; init; }

    /// <summary>Queue files that are locked right now for deletion at next boot.</summary>
    public bool DeleteLockedOnReboot { get; init; } = true;

    /// <summary>Quarantining a multi-gigabyte cache is pointless — cap it.</summary>
    public long MaxQuarantineFileSize { get; init; } = 64L * 1024 * 1024;

    public long MaxQuarantineSessionSize { get; init; } = 1024L * 1024 * 1024;
}

/// <summary>Walks the catalogue, measures, then removes. All I/O is off the UI thread.</summary>
public sealed class CleanEngine
{
    private const int MaxParallelScans = 4;

    public async Task<ScanSummary> ScanAsync(
        IReadOnlyList<CleanTarget> targets,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        var started = DateTime.UtcNow;
        long totalBytes = 0;
        var totalFiles = 0;
        var done = 0;

        foreach (var t in targets) t.Reset();

        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelScans, CancellationToken = ct },
            async (target, token) =>
            {
                try
                {
                    target.State = TargetState.Scanning;
                    progress?.Report(new ScanProgress(target.Name, Volatile.Read(ref done), targets.Count, Interlocked.Read(ref totalBytes)));

                    long bytes = 0;
                    var files = 0;

                    if (target.Rules is not null)
                    {
                        foreach (var rule in target.Rules())
                        {
                            token.ThrowIfCancellationRequested();
                            foreach (var hit in Sweep(rule, token))
                            {
                                target.Hits.Add(hit);
                                bytes += hit.Size;
                                files++;
                            }
                        }
                    }

                    if (target.CustomEstimate is not null)
                    {
                        try { bytes += await target.CustomEstimate(token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) { Log.Trace($"{target.Name}: оценка не удалась — {ex.Message}"); }
                    }

                    target.Size = bytes;
                    target.FileCount = files;
                    target.State = TargetState.Scanned;

                    Interlocked.Add(ref totalBytes, bytes);
                    Interlocked.Add(ref totalFiles, files);

                    if (bytes > 0)
                        Log.Trace($"{target.Group} · {target.Name}: {Humanize.Bytes(bytes)} ({Humanize.Files(files)})");
                }
                catch (OperationCanceledException) { target.State = TargetState.Idle; throw; }
                catch (Exception ex)
                {
                    target.State = TargetState.Failed;
                    Log.Warn($"{target.Name}: сканирование не удалось — {ex.Message}");
                }
                finally
                {
                    var d = Interlocked.Increment(ref done);
                    progress?.Report(new ScanProgress(target.Name, d, targets.Count, Interlocked.Read(ref totalBytes)));
                }
            }).ConfigureAwait(false);

        var summary = new ScanSummary(totalBytes, totalFiles, DateTime.UtcNow - started);
        Log.Info($"Сканирование завершено за {Humanize.Duration(summary.Elapsed)}: " +
                 $"{Humanize.Bytes(summary.Bytes)} в {Humanize.Files(summary.Files)}.");
        return summary;
    }

    public async Task<CleanSummary> CleanAsync(
        IReadOnlyList<CleanTarget> targets,
        CleanOptions options,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        var started = DateTime.UtcNow;
        var sessionId = DateTime.Now.ToString("yyyyMMdd-HHmmss");

        long totalFreed = 0, totalQuarantined = 0, totalPending = 0, totalBlocked = 0;
        int totalRemoved = 0, totalBlockedFiles = 0, done = 0;
        long quarantineBudget = options.MaxQuarantineSessionSize;

        var blockingApps = new List<string>();

        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();

            target.State = TargetState.Cleaning;
            target.FreedBytes = target.QuarantinedBytes = target.PendingRebootBytes = target.BlockedBytes = 0;
            target.RemovedCount = target.BlockedCount = 0;
            target.BlockedBy = "";

            progress?.Report(new ScanProgress(target.Name, done, targets.Count, totalFreed)
            {
                Detail = "подготовка…", FilesDone = totalRemoved, FilesBlocked = totalBlockedFiles
            });

            long freed = 0, quarantined = 0, pending = 0, blocked = 0;
            int removed = 0, blockedFiles = 0;
            var stubborn = new List<ScanHit>();

            // ── first pass ────────────────────────────────────────
            foreach (var hit in target.Hits)
            {
                ct.ThrowIfCancellationRequested();

                if (!PathGuard.IsDeletable(hit.Path, out var reason))
                {
                    blocked += hit.Size;
                    blockedFiles++;
                    Log.Trace($"Пропуск {hit.Path}: {reason}");
                    continue;
                }

                // Report every 25th file: enough to look alive, cheap enough to stay fast.
                if ((removed + blockedFiles) % 25 == 0)
                {
                    progress?.Report(new ScanProgress(target.Name, done, targets.Count, totalFreed + freed)
                    {
                        Detail = Shorten(hit.Path),
                        FilesDone = totalRemoved + removed,
                        FilesBlocked = totalBlockedFiles + blockedFiles
                    });
                }

                // Quarantine only buys something for irreversible categories, and only
                // for files small enough that holding a copy is not absurd.
                var quarantineThis = options.UseQuarantine
                                     && target.Risk == RiskLevel.Aggressive
                                     && hit.Size <= options.MaxQuarantineFileSize
                                     && quarantineBudget >= hit.Size;

                if (quarantineThis)
                {
                    if (BackupManager.Quarantine(hit.Path, sessionId, out _))
                    {
                        quarantined += hit.Size;
                        quarantineBudget -= hit.Size;
                        removed++;
                    }
                    else stubborn.Add(hit);
                    continue;
                }

                if (TryDelete(hit, options.ShredFiles))
                {
                    freed += hit.Size;
                    removed++;
                }
                else stubborn.Add(hit);
            }

            // ── second pass: some handles close on their own ──────
            if (stubborn.Count > 0)
            {
                progress?.Report(new ScanProgress(target.Name, done, targets.Count, totalFreed + freed)
                {
                    Detail = $"повторная попытка для {Humanize.Files(stubborn.Count)}…",
                    FilesDone = totalRemoved + removed,
                    FilesBlocked = totalBlockedFiles + blockedFiles
                });

                await Task.Delay(250, ct).ConfigureAwait(false);

                var stillStuck = new List<ScanHit>();
                foreach (var hit in stubborn)
                {
                    ct.ThrowIfCancellationRequested();
                    if (TryDelete(hit, options.ShredFiles)) { freed += hit.Size; removed++; }
                    else stillStuck.Add(hit);
                }

                // ── third pass: hand the rest to the session manager ──
                foreach (var hit in stillStuck)
                {
                    if (options.DeleteLockedOnReboot && Native.DeleteOnReboot(hit.Path))
                    {
                        pending += hit.Size;
                    }
                    else
                    {
                        blocked += hit.Size;
                        blockedFiles++;
                    }
                }

                // Name the culprits so the user knows what to close. A handful is plenty.
                foreach (var hit in stillStuck.Take(6))
                {
                    foreach (var app in Native.ProcessesLocking(hit.Path))
                        if (!blockingApps.Contains(app)) blockingApps.Add(app);
                }

                if (stillStuck.Count > 0)
                    Log.Warn($"{target.Name}: {Humanize.Files(stillStuck.Count)} заняты другими программами" +
                             (blockingApps.Count > 0 ? " (" + string.Join(", ", blockingApps.Take(4)) + ")" : "") +
                             (pending > 0 ? $"; {Humanize.Bytes(pending)} удалится после перезагрузки" : ""));
            }

            // Directories left empty by the sweep.
            if (target.Rules is not null)
            {
                foreach (var rule in target.Rules())
                {
                    if (!rule.PruneEmptyDirectories) continue;
                    PruneEmptyDirectories(rule.Root, ct);
                }
            }

            // Non-file work (recycle bin, DNS, DISM, event logs…).
            if (target.CustomClean is not null)
            {
                progress?.Report(new ScanProgress(target.Name, done, targets.Count, totalFreed + freed)
                {
                    Detail = "выполняю системную операцию…",
                    FilesDone = totalRemoved + removed,
                    FilesBlocked = totalBlockedFiles + blockedFiles
                });

                try
                {
                    freed += await target.CustomClean(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Log.Warn($"{target.Name}: {ex.Message}");
                    target.State = TargetState.Failed;
                }
            }

            target.FreedBytes = freed;
            target.QuarantinedBytes = quarantined;
            target.PendingRebootBytes = pending;
            target.BlockedBytes = blocked;
            target.RemovedCount = removed;
            target.BlockedCount = blockedFiles;
            target.BlockedBy = string.Join(", ", blockingApps.Take(3));
            if (target.State != TargetState.Failed) target.State = TargetState.Cleaned;
            target.Hits.Clear();

            totalFreed += freed;
            totalQuarantined += quarantined;
            totalPending += pending;
            totalBlocked += blocked;
            totalRemoved += removed;
            totalBlockedFiles += blockedFiles;

            if (freed > 0 || quarantined > 0)
                Log.Good($"{target.Name}: {target.OutcomeText}");

            done++;
            progress?.Report(new ScanProgress(target.Name, done, targets.Count, totalFreed)
            {
                Detail = "", FilesDone = totalRemoved, FilesBlocked = totalBlockedFiles
            });
        }

        BackupManager.SealQuarantineSession(sessionId, totalRemoved, totalQuarantined);

        var summary = new CleanSummary(
            totalFreed, totalQuarantined, totalPending, totalBlocked,
            totalRemoved, totalBlockedFiles, blockingApps, DateTime.UtcNow - started);

        Log.Info($"Очистка завершена за {Humanize.Duration(summary.Elapsed)}: " +
                 $"на диске освобождено {Humanize.Bytes(totalFreed)}" +
                 (totalQuarantined > 0 ? $", в карантин {Humanize.Bytes(totalQuarantined)}" : "") +
                 (totalPending > 0 ? $", после перезагрузки удалится {Humanize.Bytes(totalPending)}" : "") +
                 (totalBlocked > 0 ? $", не удалось {Humanize.Bytes(totalBlocked)}" : "") + ".");

        return summary;
    }

    /// <summary>One deletion attempt. Clears attributes that block removal first.</summary>
    private static bool TryDelete(ScanHit hit, bool shred)
    {
        try
        {
            try { File.SetAttributes(hit.Path, FileAttributes.Normal); } catch { /* not fatal */ }
            if (shred) Shred(hit.Path, hit.Size);
            File.Delete(hit.Path);
            return true;
        }
        catch (Exception ex)
        {
            Log.Trace($"Занят или защищён: {hit.Path} ({ex.GetType().Name})");
            return false;
        }
    }

    private static string Shorten(string path)
    {
        const int max = 78;
        if (path.Length <= max) return path;
        var name = Path.GetFileName(path);
        var dir = Path.GetDirectoryName(path) ?? "";
        if (name.Length + 8 >= max) return "…" + path[^(max - 1)..];
        var keep = max - name.Length - 4;
        return dir.Length > keep ? dir[..keep] + "…\\" + name : path;
    }

    // ── enumeration ───────────────────────────────────────────────
    private static IEnumerable<ScanHit> Sweep(PathRule rule, CancellationToken ct)
    {
        var root = Paths.Resolve(rule.Root);
        if (root is null || !Directory.Exists(root)) yield break;
        if (!PathGuard.CanTraverse(root)) yield break;

        var cutoff = rule.MinAgeDays > 0 ? DateTime.Now.AddDays(-rule.MinAgeDays) : DateTime.MinValue;
        var keep = rule.Keep is null
            ? null
            : new HashSet<string>(rule.Keep, StringComparer.OrdinalIgnoreCase);
        var keepExt = rule.KeepExtensions is null
            ? null
            : new HashSet<string>(rule.KeepExtensions, StringComparer.OrdinalIgnoreCase);

        foreach (var file in WalkFiles(root, rule.Pattern, rule.Recursive, ct))
        {
            ct.ThrowIfCancellationRequested();

            var name = file.Name;
            if (keep is not null && keep.Contains(name)) continue;
            if (keepExt is not null && keepExt.Contains(file.Extension)) continue;
            if (rule.MinAgeDays > 0 && file.LastWriteTime > cutoff) continue;
            if (!PathGuard.IsDeletable(file.FullName)) continue;

            long size;
            try { size = file.Length; } catch { continue; }

            yield return new ScanHit(file.FullName, size, false);
        }
    }

    /// <summary>Depth-first walk that survives permission errors and reparse points.</summary>
    private static IEnumerable<FileInfo> WalkFiles(string root, string pattern, bool recursive, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();

            if (!PathGuard.CanTraverse(dir)) continue;

            FileInfo[] files;
            try
            {
                files = new DirectoryInfo(dir).GetFiles(pattern, SearchOption.TopDirectoryOnly);
            }
            catch { continue; }

            foreach (var f in files)
            {
                if ((f.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                yield return f;
            }

            if (!recursive) continue;

            string[] subs;
            try { subs = Directory.GetDirectories(dir); }
            catch { continue; }

            foreach (var sub in subs)
            {
                try
                {
                    var attr = new DirectoryInfo(sub).Attributes;
                    if ((attr & FileAttributes.ReparsePoint) != 0) continue; // never follow junctions
                }
                catch { continue; }
                stack.Push(sub);
            }
        }
    }

    private static void PruneEmptyDirectories(string rawRoot, CancellationToken ct)
    {
        var root = Paths.Resolve(rawRoot);
        if (root is null || !Directory.Exists(root)) return;

        void Walk(string dir, int depth)
        {
            if (ct.IsCancellationRequested || depth > 24) return;

            string[] subs;
            try { subs = Directory.GetDirectories(dir); } catch { return; }

            foreach (var sub in subs)
            {
                try
                {
                    if ((new DirectoryInfo(sub).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }

                Walk(sub, depth + 1);

                try
                {
                    if (!PathGuard.IsDeletable(sub)) continue;
                    if (Directory.EnumerateFileSystemEntries(sub).Any()) continue;
                    Directory.Delete(sub);
                }
                catch { /* in use — leave it */ }
            }
        }

        Walk(root, 0);
    }

    private static void Shred(string path, long size)
    {
        if (size <= 0 || size > 64L * 1024 * 1024) return; // don't spend minutes on huge files
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
            var buffer = new byte[Math.Min(size, 1 << 20)];
            Random.Shared.NextBytes(buffer);
            long written = 0;
            while (written < size)
            {
                var chunk = (int)Math.Min(buffer.Length, size - written);
                fs.Write(buffer, 0, chunk);
                written += chunk;
            }
            fs.Flush(true);
        }
        catch { /* fall through to plain delete */ }
    }
}
