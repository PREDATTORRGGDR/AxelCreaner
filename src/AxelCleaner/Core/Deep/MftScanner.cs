using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AxelCleaner.Core.Infrastructure;
using Microsoft.Win32.SafeHandles;

namespace AxelCleaner.Core.Deep;

/// <summary>
/// Reads the NTFS Master File Table directly instead of walking directories.
/// A million-file volume takes seconds rather than tens of minutes, because the
/// whole catalogue is one contiguous-ish structure on disk.
///
/// Needs administrator rights and an NTFS volume; <see cref="ScanAsync"/> falls back
/// to a parallel directory walk when either is missing.
/// </summary>
public sealed class MftScanner
{
    private const uint AttrStandardInformation = 0x10;
    private const uint AttrAttributeList = 0x20;
    private const uint AttrFileName = 0x30;
    private const uint AttrData = 0x80;
    private const uint AttrEnd = 0xFFFFFFFF;

    private const ushort FlagInUse = 0x0001;
    private const ushort FlagDirectory = 0x0002;

    private const uint RootRecord = 5;

    // ── entry point ───────────────────────────────────────────────

    public async Task<DiskTree> ScanAsync(
        string driveLetter, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var started = DateTime.UtcNow;
        var root = driveLetter.TrimEnd('\\', ':') + ":\\";

        long total = 0, free = 0;
        try
        {
            var di = new DriveInfo(root);
            total = di.TotalSize;
            free = di.AvailableFreeSpace;
        }
        catch { /* not ready */ }

        if (App.IsElevated && IsNtfs(root))
        {
            try
            {
                progress?.Report("читаю таблицу файлов NTFS…");
                var tree = await Task.Run(() => ScanMft(root, progress, ct), ct).ConfigureAwait(false);
                if (tree is not null)
                {
                    DiskTree.Rollup(tree);
                    var count = CountNodes(tree);

                    // Binary parsing that goes wrong produces plausible-looking nonsense.
                    // Refuse to show it: fall through to the slow-but-obvious walk instead.
                    if (LooksSane(tree, count, total, out var complaint))
                    {
                        var elapsed = DateTime.UtcNow - started;
                        Log.Good($"Карта диска {root} построена за {Humanize.Duration(elapsed)}: " +
                                 $"{count:N0} записей, {Humanize.Bytes(tree.TotalSize)}.");
                        return new DiskTree
                        {
                            Volume = root, Root = tree, TotalBytes = total, FreeBytes = free,
                            NodeCount = count, Elapsed = elapsed, FromMft = true
                        };
                    }

                    Log.Warn($"Результат разбора MFT не прошёл проверку ({complaint}); " +
                             "перехожу на обычный обход папок.");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Warn($"Чтение MFT не удалось ({ex.Message}); перехожу на обычный обход папок.");
            }
        }
        else
        {
            Log.Info(App.IsElevated
                ? $"{root} — не NTFS, использую обычный обход папок."
                : "Без прав администратора MFT недоступна, использую обычный обход папок.");
        }

        progress?.Report("обхожу папки…");
        var walked = await Task.Run(() => WalkDirectories(root, progress, ct), ct).ConfigureAwait(false);
        DiskTree.Rollup(walked);
        var span = DateTime.UtcNow - started;
        var n = CountNodes(walked);
        Log.Info($"Карта диска {root}: {n:N0} записей за {Humanize.Duration(span)}.");

        return new DiskTree
        {
            Volume = root, Root = walked, TotalBytes = total, FreeBytes = free,
            NodeCount = n, Elapsed = span, FromMft = false
        };
    }

    private static bool IsNtfs(string root)
    {
        try { return new DriveInfo(root).DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    /// <summary>
    /// Cheap plausibility checks on a parsed tree. Every one of these fires only when
    /// the parse is definitely broken, never on an unusual-but-real volume.
    /// </summary>
    private static bool LooksSane(FileNode tree, int nodeCount, long volumeSize, out string complaint)
    {
        complaint = "";

        if (nodeCount < 50)
        { complaint = $"найдено всего {nodeCount} записей"; return false; }

        if (tree.TotalSize <= 0)
        { complaint = "суммарный размер нулевой"; return false; }

        // Sizes are read from the MFT, so they cannot legitimately exceed the volume.
        // Allow generous headroom for compressed and sparse files.
        if (volumeSize > 0 && tree.TotalSize > volumeSize * 3)
        { complaint = $"сумма {Humanize.Bytes(tree.TotalSize)} втрое больше тома"; return false; }

        // A parse that loses parent links dumps everything into the root.
        var rootChildren = tree.Children?.Count ?? 0;
        if (rootChildren > nodeCount * 0.6 && nodeCount > 1000)
        { complaint = "почти все записи оказались в корне — потеряны связи с родителями"; return false; }

        var named = 0;
        foreach (var c in tree.Children ?? new List<FileNode>())
            if (c.Name.Length > 0 && c.Name.All(ch => !char.IsControl(ch))) named++;

        if (rootChildren > 0 && named < rootChildren / 2)
        { complaint = "имена файлов не читаются"; return false; }

        return true;
    }

    private static int CountNodes(FileNode root)
    {
        var n = 0;
        foreach (var _ in DiskTree.Walk(root)) n++;
        return n;
    }

    // ── MFT path ──────────────────────────────────────────────────

    private static FileNode? ScanMft(string root, IProgress<string>? progress, CancellationToken ct)
    {
        var letter = root[..1];
        using var handle = OpenVolume(letter);
        if (handle.IsInvalid)
        {
            Log.Trace($"Не удалось открыть том \\\\.\\{letter}: код {Marshal.GetLastWin32Error()}");
            return null;
        }

        using var stream = new FileStream(handle, FileAccess.Read);
        var reader = new VolumeReader(stream);

        // ── boot sector ──
        var boot = reader.ReadRaw(0, 512);
        if (Encoding.ASCII.GetString(boot, 3, 4) != "NTFS") return null;

        int bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(boot.AsSpan(0x0B));
        int sectorsPerCluster = boot[0x0D];
        long mftLcn = BinaryPrimitives.ReadInt64LittleEndian(boot.AsSpan(0x30));
        sbyte clustersPerRecord = (sbyte)boot[0x40];

        if (bytesPerSector <= 0 || sectorsPerCluster <= 0) return null;

        var bytesPerCluster = bytesPerSector * sectorsPerCluster;
        var recordSize = clustersPerRecord > 0
            ? clustersPerRecord * bytesPerCluster
            : 1 << (-clustersPerRecord);

        if (recordSize is < 256 or > 65536) return null;

        reader.SectorSize = bytesPerSector;

        // ── record 0 describes the MFT itself ──
        var first = reader.ReadRaw(mftLcn * bytesPerCluster, recordSize);
        if (!ApplyFixup(first, recordSize, bytesPerSector)) return null;

        var runs = ReadMftRuns(first, recordSize);
        if (runs.Count == 0) return null;

        var totalRecords = runs.Sum(r => r.Clusters) * bytesPerCluster / recordSize;
        if (totalRecords <= 0 || totalRecords > 40_000_000) return null;

        var nodes = new FileNode?[totalRecords];

        progress?.Report($"разбираю {totalRecords:N0} записей MFT…");

        // ── stream the MFT in large chunks ──
        const int chunkTarget = 8 * 1024 * 1024;
        var recordsPerChunk = Math.Max(1, chunkTarget / recordSize);
        var buffer = new byte[recordsPerChunk * recordSize];

        long recordIndex = 0;
        var parsed = 0;

        foreach (var run in runs)
        {
            ct.ThrowIfCancellationRequested();

            var runBytes = run.Clusters * bytesPerCluster;
            long done = 0;

            while (done < runBytes)
            {
                ct.ThrowIfCancellationRequested();

                var want = (int)Math.Min(buffer.Length, runBytes - done);
                want -= want % recordSize;
                if (want <= 0) break;

                var read = reader.ReadInto(run.Lcn * bytesPerCluster + done, buffer, want);
                if (read < recordSize) break;

                for (var off = 0; off + recordSize <= read; off += recordSize)
                {
                    var idx = recordIndex++;
                    if (idx >= nodes.Length) break;

                    var node = ParseRecord(buffer, off, recordSize, bytesPerSector, (uint)idx);
                    if (node is not null) { nodes[idx] = node; parsed++; }
                }

                done += read;

                if (parsed % 250_000 == 0 && parsed > 0)
                    progress?.Report($"разобрано записей: {parsed:N0}");
            }
        }

        progress?.Report("собираю дерево…");

        // ── link children to parents ──
        var rootNode = nodes.Length > RootRecord ? nodes[RootRecord] : null;
        if (rootNode is null)
        {
            rootNode = new FileNode { Index = RootRecord, Name = root, IsDirectory = true };
            if (nodes.Length > RootRecord) nodes[RootRecord] = rootNode;
        }
        rootNode.Name = root;
        rootNode.ParentIndex = RootRecord;

        for (uint i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            if (node is null || ReferenceEquals(node, rootNode)) continue;

            var parent = node.ParentIndex < nodes.Length ? nodes[node.ParentIndex] : null;

            // A parent that is missing or is not a directory means the record is
            // orphaned; hang it off the root so its bytes are still accounted for.
            if (parent is null || !parent.IsDirectory || ReferenceEquals(parent, node))
                parent = rootNode;

            parent.Add(node);
        }

        Log.Trace($"MFT: записей всего {totalRecords:N0}, используется {parsed:N0}.");
        return rootNode;
    }

    private readonly record struct Run(long Lcn, long Clusters);

    /// <summary>Parses the $DATA runlist of MFT record 0 — the extent map of the MFT itself.</summary>
    private static List<Run> ReadMftRuns(byte[] record, int recordSize)
    {
        var result = new List<Run>();
        var used = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(0x18)), (uint)recordSize);
        int off = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x14));

        while (off + 8 <= used)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(off));
            if (type == AttrEnd) break;

            var len = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(off + 4));
            if (len <= 0 || off + len > used) break;

            if (type == AttrData && record[off + 8] == 1) // non-resident
            {
                var runOff = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(off + 0x20));
                var p = off + runOff;
                long lcn = 0;

                while (p < off + len && record[p] != 0)
                {
                    int header = record[p++];
                    int lenBytes = header & 0x0F;
                    int offBytes = (header >> 4) & 0x0F;
                    if (lenBytes is 0 or > 8 || offBytes > 8) break;
                    if (p + lenBytes + offBytes > off + len) break;

                    var clusters = ReadUnsigned(record, p, lenBytes); p += lenBytes;

                    if (offBytes == 0) { /* sparse — no data on disk */ }
                    else
                    {
                        lcn += ReadSigned(record, p, offBytes);
                        p += offBytes;
                        if (clusters > 0) result.Add(new Run(lcn, clusters));
                        continue;
                    }
                }
                break;
            }

            off += len;
        }

        return result;
    }

    /// <summary>Turns one FILE record into a node, or null when it should be skipped.</summary>
    private static FileNode? ParseRecord(
        byte[] buf, int start, int recordSize, int sectorSize, uint index)
    {
        if (buf[start] != (byte)'F' || buf[start + 1] != (byte)'I' ||
            buf[start + 2] != (byte)'L' || buf[start + 3] != (byte)'E') return null;

        var record = new byte[recordSize];
        Buffer.BlockCopy(buf, start, record, 0, recordSize);
        if (!ApplyFixup(record, recordSize, sectorSize)) return null;

        var flags = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x16));
        if ((flags & FlagInUse) == 0) return null;

        // Extension records belong to a base record that we handle separately.
        var baseRef = BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(0x20)) & 0xFFFFFFFFFFFF;
        if (baseRef != 0) return null;

        var isDir = (flags & FlagDirectory) != 0;
        var linkCount = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x12));

        var used = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(0x18)), (uint)recordSize);
        int off = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x14));

        string? name = null;
        byte bestNamespace = 255;
        uint parent = RootRecord;
        long dataSize = 0;
        var hasAds = false;
        var modified = default(DateTime);

        while (off + 8 <= used)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(off));
            if (type == AttrEnd) break;

            var len = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(off + 4));
            if (len <= 0 || off + len > used) break;

            var nonResident = record[off + 8] == 1;
            var nameLen = record[off + 9];

            switch (type)
            {
                case AttrStandardInformation when !nonResident:
                {
                    var vOff = off + BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(off + 0x14));
                    if (vOff + 0x20 <= used)
                    {
                        var raw = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(vOff + 0x08));
                        modified = ToDateTime(raw);
                    }
                    break;
                }

                case AttrFileName when !nonResident:
                {
                    var vOff = off + BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(off + 0x14));
                    if (vOff + 0x42 > used) break;

                    var chars = record[vOff + 0x40];
                    var ns = record[vOff + 0x41];
                    if (vOff + 0x42 + chars * 2 > used) break;

                    // Namespace 2 is the legacy 8.3 alias; prefer anything else.
                    if (ns != 2 && ns < bestNamespace)
                    {
                        bestNamespace = ns;
                        name = Encoding.Unicode.GetString(record, vOff + 0x42, chars * 2);
                        parent = (uint)(BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(vOff)) & 0xFFFFFFFF);
                    }
                    break;
                }

                case AttrData:
                {
                    if (nameLen > 0) { hasAds = true; break; } // named stream = ADS

                    if (nonResident)
                    {
                        if (off + 0x38 <= used)
                        {
                            var real = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(off + 0x30));
                            var alloc = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(off + 0x28));
                            dataSize = real > 0 ? real : alloc;
                        }
                    }
                    else if (off + 0x14 <= used)
                    {
                        dataSize = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(off + 0x10));
                    }
                    break;
                }
            }

            off += len;
        }

        if (name is null) return null;

        // Hard links share one MFT record, so the bytes are already counted exactly once —
        // the flag exists so the UI can explain why WinSxS looks smaller here than in Explorer.
        return new FileNode
        {
            Index = index,
            ParentIndex = parent,
            Name = name,
            OwnSize = isDir ? 0 : Math.Max(0, dataSize),
            IsDirectory = isDir,
            IsHardLink = linkCount > 1 && !isDir,
            HasAds = hasAds,
            Modified = modified
        };
    }

    /// <summary>
    /// NTFS stores the last two bytes of every sector in an update-sequence array and
    /// puts a signature in their place. Undo that before reading the record.
    /// </summary>
    private static bool ApplyFixup(byte[] record, int recordSize, int sectorSize)
    {
        var usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x04));
        var usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x06));

        if (usaCount == 0 || usaOffset + usaCount * 2 > recordSize) return false;

        for (var i = 1; i < usaCount; i++)
        {
            var end = i * sectorSize - 2;
            if (end < 0 || end + 2 > recordSize) break;
            record[end] = record[usaOffset + i * 2];
            record[end + 1] = record[usaOffset + i * 2 + 1];
        }

        return true;
    }

    private static long ReadUnsigned(byte[] b, int off, int count)
    {
        long v = 0;
        for (var i = count - 1; i >= 0; i--) v = (v << 8) | b[off + i];
        return v;
    }

    private static long ReadSigned(byte[] b, int off, int count)
    {
        long v = (sbyte)b[off + count - 1];
        for (var i = count - 2; i >= 0; i--) v = (v << 8) | b[off + i];
        return v;
    }

    private static DateTime ToDateTime(long fileTime)
    {
        try { return fileTime <= 0 ? default : DateTime.FromFileTime(fileTime); }
        catch { return default; }
    }

    // ── raw volume access ─────────────────────────────────────────

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string path, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);

    private static SafeFileHandle OpenVolume(string letter) =>
        CreateFileW($@"\\.\{letter}:", 0x80000000 /*GENERIC_READ*/, 0x00000003 /*SHARE_READ|WRITE*/,
                    IntPtr.Zero, 3 /*OPEN_EXISTING*/, 0, IntPtr.Zero);

    /// <summary>Raw volume reads must be aligned to the sector size in both offset and length.</summary>
    private sealed class VolumeReader(FileStream stream)
    {
        public int SectorSize { get; set; } = 512;

        public byte[] ReadRaw(long offset, int length)
        {
            var alignedStart = offset - offset % SectorSize;
            var delta = (int)(offset - alignedStart);
            var alignedLen = RoundUp(delta + length, SectorSize);

            var raw = new byte[alignedLen];
            stream.Seek(alignedStart, SeekOrigin.Begin);
            ReadExactly(raw, alignedLen);

            if (delta == 0 && alignedLen == length) return raw;

            var result = new byte[length];
            Buffer.BlockCopy(raw, delta, result, 0, Math.Min(length, alignedLen - delta));
            return result;
        }

        /// <summary>Reads straight into the caller's buffer. Offset and count must already be aligned.</summary>
        public int ReadInto(long offset, byte[] buffer, int count)
        {
            if (offset % SectorSize != 0 || count % SectorSize != 0)
            {
                var tmp = ReadRaw(offset, count);
                Buffer.BlockCopy(tmp, 0, buffer, 0, Math.Min(tmp.Length, buffer.Length));
                return Math.Min(tmp.Length, buffer.Length);
            }

            stream.Seek(offset, SeekOrigin.Begin);
            var total = 0;
            while (total < count)
            {
                var n = stream.Read(buffer, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private void ReadExactly(byte[] buffer, int count)
        {
            var total = 0;
            while (total < count)
            {
                var n = stream.Read(buffer, total, count - total);
                if (n <= 0) throw new IOException("том вернул меньше данных, чем запрошено");
                total += n;
            }
        }

        private static int RoundUp(int value, int step) => (value + step - 1) / step * step;
    }

    // ── fallback: ordinary directory walk ─────────────────────────

    private static FileNode WalkDirectories(string root, IProgress<string>? progress, CancellationToken ct)
    {
        var rootNode = new FileNode { Name = root, IsDirectory = true };
        var seen = 0;

        void Recurse(FileNode parent, string path, int depth)
        {
            if (ct.IsCancellationRequested || depth > 40) return;

            try
            {
                foreach (var file in Directory.EnumerateFiles(path))
                {
                    FileInfo fi;
                    try { fi = new FileInfo(file); } catch { continue; }
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;

                    long size;
                    try { size = fi.Length; } catch { continue; }

                    parent.Add(new FileNode
                    {
                        Name = fi.Name, OwnSize = size, Modified = fi.LastWriteTime
                    });

                    if (++seen % 40_000 == 0) progress?.Report($"просмотрено файлов: {seen:N0}");
                }
            }
            catch { /* access denied */ }

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(path))
                {
                    try
                    {
                        if ((new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch { continue; }

                    var node = new FileNode { Name = Path.GetFileName(dir), IsDirectory = true };
                    parent.Add(node);
                    Recurse(node, dir, depth + 1);
                }
            }
            catch { /* access denied */ }
        }

        Recurse(rootNode, root, 0);
        return rootNode;
    }
}
