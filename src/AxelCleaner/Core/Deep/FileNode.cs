using System.Collections.Generic;
using System.IO;
using AxelCleaner.Core.Infrastructure;

namespace AxelCleaner.Core.Deep;

/// <summary>
/// One entry of the volume tree. Kept deliberately lean: a full NTFS volume can hold
/// well over a million of these, so every field costs about a megabyte per million.
/// </summary>
public sealed class FileNode
{
    public uint Index;
    public uint ParentIndex;
    public string Name = "";

    /// <summary>Bytes this entry occupies by itself (0 for directories).</summary>
    public long OwnSize;

    /// <summary>Own size plus everything underneath. Filled in by <see cref="DiskTree.Rollup"/>.</summary>
    public long TotalSize;

    /// <summary>Files underneath, including this one when it is a file.</summary>
    public int FileCount;

    public DateTime Modified;
    public bool IsDirectory;

    /// <summary>The record is referenced from more than one directory.</summary>
    public bool IsHardLink;

    /// <summary>Carries named $DATA streams — alternate data streams.</summary>
    public bool HasAds;

    public FileNode? Parent;
    public List<FileNode>? Children;

    public void Add(FileNode child)
    {
        (Children ??= new List<FileNode>(4)).Add(child);
        child.Parent = this;
    }

    public string FullPath
    {
        get
        {
            if (Parent is null) return Name;

            var parts = new Stack<string>();
            for (var n = this; n is not null; n = n.Parent)
            {
                if (n.Name.Length > 0) parts.Push(n.Name);
                if (n.Parent is null) break;
            }

            var path = string.Join("\\", parts);
            // The root already carries the trailing separator, e.g. "C:\".
            return path.Replace("\\\\", "\\");
        }
    }

    public string SizeText => Humanize.Bytes(TotalSize);

    /// <summary>Share of the parent directory, 0..1 — used by the treemap and the bars.</summary>
    public double ShareOfParent =>
        Parent is null || Parent.TotalSize <= 0 ? 1 : (double)TotalSize / Parent.TotalSize;

    public override string ToString() => $"{Name} ({Humanize.Bytes(TotalSize)})";
}

/// <summary>The scanned volume: a root node plus lookup helpers.</summary>
public sealed class DiskTree
{
    public required string Volume { get; init; }
    public required FileNode Root { get; init; }
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public int NodeCount { get; init; }
    public TimeSpan Elapsed { get; init; }

    /// <summary>True when the tree came from the MFT rather than a directory walk.</summary>
    public bool FromMft { get; init; }

    /// <summary>Depth-first walk of every node under <paramref name="from"/>.</summary>
    public static IEnumerable<FileNode> Walk(FileNode from)
    {
        var stack = new Stack<FileNode>();
        stack.Push(from);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            yield return n;
            if (n.Children is null) continue;
            for (var i = n.Children.Count - 1; i >= 0; i--) stack.Push(n.Children[i]);
        }
    }

    /// <summary>Largest files anywhere under the given node.</summary>
    public static List<FileNode> LargestFiles(FileNode from, int take = 200)
    {
        var list = new List<FileNode>();
        foreach (var n in Walk(from))
            if (!n.IsDirectory && n.OwnSize > 0)
                list.Add(n);

        list.Sort((a, b) => b.OwnSize.CompareTo(a.OwnSize));
        if (list.Count > take) list.RemoveRange(take, list.Count - take);
        return list;
    }

    /// <summary>Files not written to in a long time — usually the easiest space to reclaim.</summary>
    public static List<FileNode> StaleFiles(FileNode from, int minDays, long minSize, int take = 200)
    {
        var cutoff = DateTime.Now.AddDays(-minDays);
        var list = new List<FileNode>();

        foreach (var n in Walk(from))
            if (!n.IsDirectory && n.OwnSize >= minSize && n.Modified < cutoff && n.Modified.Year > 1980)
                list.Add(n);

        list.Sort((a, b) => b.OwnSize.CompareTo(a.OwnSize));
        if (list.Count > take) list.RemoveRange(take, list.Count - take);
        return list;
    }

    /// <summary>Sums sizes bottom-up. Called once after the tree is linked.</summary>
    public static void Rollup(FileNode root)
    {
        // Iterative post-order: recursion would overflow on deep trees.
        var stack = new Stack<(FileNode Node, bool Visited)>();
        stack.Push((root, false));

        while (stack.Count > 0)
        {
            var (node, visited) = stack.Pop();

            if (visited)
            {
                var total = node.OwnSize;
                var files = node.IsDirectory ? 0 : 1;

                if (node.Children is not null)
                {
                    foreach (var c in node.Children)
                    {
                        total += c.TotalSize;
                        files += c.FileCount;
                    }
                    node.Children.Sort((a, b) => b.TotalSize.CompareTo(a.TotalSize));
                }

                node.TotalSize = total;
                node.FileCount = files;
                continue;
            }

            stack.Push((node, true));
            if (node.Children is null) continue;
            foreach (var c in node.Children) stack.Push((c, false));
        }
    }
}
