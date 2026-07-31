using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using AxelCleaner.Core.Infrastructure;

namespace AxelCleaner.Core.Deep;

/// <summary>A set of byte-identical files. The first entry is the one that survives.</summary>
public sealed class DuplicateGroup : ObservableObject
{
    public required List<string> Files { get; init; }
    public required long FileSize { get; init; }

    /// <summary>Bytes recoverable by keeping one copy.</summary>
    public long Recoverable => FileSize * (Files.Count - 1);

    public string Keeper => Files[0];
    public IEnumerable<string> Extras => Files.Skip(1);

    private bool _selected = true;
    public bool IsSelected { get => _selected; set => Set(ref _selected, value); }

    public string Title => Path.GetFileName(Files[0]);
    public string SizeText => Humanize.Bytes(FileSize);
    public string RecoverableText => Humanize.Bytes(Recoverable);
    public string CountText => Humanize.Count(Files.Count, "копия", "копии", "копий");
    public string Locations => string.Join("\n", Files);
}

public sealed record DedupeSummary(long Freed, int Linked, int Deleted, int Failed);

/// <summary>
/// Finds byte-identical files in three passes — size, head hash, full hash — so that
/// only genuine candidates are ever read end to end.
/// </summary>
public sealed class DuplicateFinder
{
    private const int HeadBytes = 64 * 1024;

    public long MinimumSize { get; init; } = 1024 * 1024;

    public async Task<List<DuplicateGroup>> ScanAsync(
        IReadOnlyList<string> roots,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        // ── pass 1: group by exact size ──
        progress?.Report("собираю список файлов…");
        var bySize = new Dictionary<long, List<string>>();

        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;

            foreach (var file in EnumerateFiles(root, ct))
            {
                long size;
                try
                {
                    var fi = new FileInfo(file);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    size = fi.Length;
                }
                catch { continue; }

                if (size < MinimumSize) continue;

                if (!bySize.TryGetValue(size, out var list))
                    bySize[size] = list = new List<string>(2);
                list.Add(file);
            }
        }

        var candidates = bySize.Where(kv => kv.Value.Count > 1).ToList();
        var candidateFiles = candidates.Sum(kv => kv.Value.Count);
        progress?.Report($"кандидатов с совпадающим размером: {candidateFiles:N0}");

        if (candidateFiles == 0) return new List<DuplicateGroup>();

        // ── pass 2: hash the first 64 KB ──
        var byHead = new ConcurrentDictionary<string, List<string>>();
        var processed = 0;

        await Parallel.ForEachAsync(candidates,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (group, token) =>
            {
                foreach (var file in group.Value)
                {
                    token.ThrowIfCancellationRequested();
                    var head = await HashAsync(file, HeadBytes, token).ConfigureAwait(false);
                    if (head is null) continue;

                    var key = group.Key + ":" + head;
                    byHead.AddOrUpdate(key,
                        _ => new List<string> { file },
                        (_, list) => { lock (list) { list.Add(file); } return list; });

                    var n = Interlocked.Increment(ref processed);
                    if (n % 500 == 0) progress?.Report($"проверено файлов: {n:N0} из {candidateFiles:N0}");
                }
            }).ConfigureAwait(false);

        // ── pass 3: full hash only where heads collided ──
        var confirmed = new ConcurrentBag<DuplicateGroup>();
        var shortlist = byHead.Where(kv => kv.Value.Count > 1).ToList();
        progress?.Report($"сверяю содержимое: групп {shortlist.Count:N0}");

        await Parallel.ForEachAsync(shortlist,
            new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
            async (entry, token) =>
            {
                var byFull = new Dictionary<string, List<string>>();

                foreach (var file in entry.Value)
                {
                    token.ThrowIfCancellationRequested();
                    var full = await HashAsync(file, -1, token).ConfigureAwait(false);
                    if (full is null) continue;

                    if (!byFull.TryGetValue(full, out var list))
                        byFull[full] = list = new List<string>(2);
                    list.Add(file);
                }

                foreach (var group in byFull.Values.Where(v => v.Count > 1))
                {
                    long size;
                    try { size = new FileInfo(group[0]).Length; } catch { continue; }

                    // Keep the copy in the shallowest path — usually the "real" one.
                    group.Sort((a, b) =>
                    {
                        var d = a.Count(c => c == '\\').CompareTo(b.Count(c => c == '\\'));
                        return d != 0 ? d : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
                    });

                    confirmed.Add(new DuplicateGroup { Files = group, FileSize = size });
                }
            }).ConfigureAwait(false);

        var result = confirmed.OrderByDescending(g => g.Recoverable).ToList();
        Log.Info($"Дубликатов: {result.Count} групп, можно освободить " +
                 $"{Humanize.Bytes(result.Sum(g => g.Recoverable))}.");
        return result;
    }

    /// <summary>
    /// Replaces extra copies with hard links to the survivor when they live on the same
    /// volume — the space comes back and every path keeps working. Falls back to deletion
    /// across volumes, and only when the caller asked for it.
    /// </summary>
    public static async Task<DedupeSummary> ResolveAsync(
        IReadOnlyList<DuplicateGroup> groups,
        bool preferHardLinks,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        long freed = 0;
        int linked = 0, deleted = 0, failed = 0;

        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(group.Title);

            var keeper = group.Keeper;
            if (!File.Exists(keeper)) { failed++; continue; }

            foreach (var extra in group.Extras)
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(extra)) continue;

                var sameVolume = string.Equals(
                    Path.GetPathRoot(keeper), Path.GetPathRoot(extra), StringComparison.OrdinalIgnoreCase);

                if (preferHardLinks && sameVolume)
                {
                    var backup = extra + ".axel-tmp";
                    try
                    {
                        File.Move(extra, backup);
                        if (ForceDelete.CreateHardLink(extra, keeper))
                        {
                            File.Delete(backup);
                            freed += group.FileSize;
                            linked++;
                            continue;
                        }

                        // Link failed — put the original back untouched.
                        File.Move(backup, extra);
                        failed++;
                        continue;
                    }
                    catch (Exception ex)
                    {
                        Log.Trace($"Жёсткая ссылка для {extra}: {ex.Message}");
                        try { if (File.Exists(backup) && !File.Exists(extra)) File.Move(backup, extra); } catch { }
                        failed++;
                        continue;
                    }
                }

                var outcome = ForceDelete.DeleteFile(extra, allowReboot: false);
                if (outcome.Result == ForceResult.Deleted) { freed += group.FileSize; deleted++; }
                else failed++;
            }

            await Task.Yield();
        }

        Log.Good($"Дубликаты обработаны: заменено ссылками {linked}, удалено {deleted}, " +
                 $"не удалось {failed}, освобождено {Humanize.Bytes(freed)}.");

        return new DedupeSummary(freed, linked, deleted, failed);
    }

    // ── helpers ───────────────────────────────────────────────────

    private static async Task<string?> HashAsync(string path, int maxBytes, CancellationToken ct)
    {
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                                                bufferSize: 1 << 16, useAsync: true);
            using var sha = SHA256.Create();

            if (maxBytes < 0)
            {
                var full = await sha.ComputeHashAsync(fs, ct).ConfigureAwait(false);
                return Convert.ToHexString(full);
            }

            var buffer = new byte[Math.Min(maxBytes, 1 << 16)];
            var remaining = maxBytes;

            while (remaining > 0)
            {
                var want = Math.Min(buffer.Length, remaining);
                var read = await fs.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                if (read <= 0) break;
                sha.TransformBlock(buffer, 0, read, null, 0);
                remaining -= read;
            }

            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return sha.Hash is null ? null : Convert.ToHexString(sha.Hash);
        }
        catch { return null; }
    }

    private static IEnumerable<string> EnumerateFiles(string root, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            if (ct.IsCancellationRequested) yield break;
            var dir = stack.Pop();

            string[] files;
            try { files = Directory.GetFiles(dir); } catch { continue; }
            foreach (var f in files) yield return f;

            string[] subs;
            try { subs = Directory.GetDirectories(dir); } catch { continue; }
            foreach (var s in subs)
            {
                try
                {
                    if ((new DirectoryInfo(s).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                stack.Push(s);
            }
        }
    }
}
