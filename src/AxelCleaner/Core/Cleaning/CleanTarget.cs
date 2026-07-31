using System.Collections.Generic;
using AxelCleaner.Core.Infrastructure;

namespace AxelCleaner.Core.Cleaning;

public enum RiskLevel
{
    /// <summary>Regenerated automatically, no user-visible consequence.</summary>
    Safe,
    /// <summary>Costs you something small: a slower first launch, a re-login, a re-index.</summary>
    Moderate,
    /// <summary>Destroys state you may care about (history, saved sessions, rollback packages).</summary>
    Aggressive
}

public enum TargetState { Idle, Scanning, Scanned, Cleaning, Cleaned, Failed }

/// <summary>One directory sweep rule.</summary>
public sealed record PathRule
{
    public required string Root { get; init; }
    public string Pattern { get; init; } = "*";
    public bool Recursive { get; init; } = true;

    /// <summary>Only touch entries whose last write is older than this many days.</summary>
    public int MinAgeDays { get; init; }

    /// <summary>Remove directories that end up empty after the sweep.</summary>
    public bool PruneEmptyDirectories { get; init; } = true;

    /// <summary>File or directory names (case-insensitive) that must survive.</summary>
    public string[]? Keep { get; init; }

    /// <summary>Extensions (with dot) that must survive.</summary>
    public string[]? KeepExtensions { get; init; }
}

/// <summary>A single file scheduled for removal.</summary>
public sealed record ScanHit(string Path, long Size, bool IsDirectory);

/// <summary>A cleanable unit shown as one row in the UI.</summary>
public sealed class CleanTarget : ObservableObject
{
    public required string Id { get; init; }
    public required string Group { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }

    /// <summary>Plain-language statement of what you lose. Shown in the tooltip.</summary>
    public string Consequence { get; init; } = "Ничего: данные создаются системой заново.";

    public RiskLevel Risk { get; init; } = RiskLevel.Safe;
    public bool EnabledByDefault { get; init; } = true;
    public string Icon { get; init; } = "";

    /// <summary>Produces the sweep rules lazily so multi-profile apps expand at scan time.</summary>
    public Func<IEnumerable<PathRule>>? Rules { get; init; }

    /// <summary>Non-file cleanup (recycle bin, DNS cache, DISM…). Returns bytes reclaimed.</summary>
    public Func<CancellationToken, Task<long>>? CustomClean { get; init; }

    /// <summary>Cheap estimate for targets without an enumerable file set.</summary>
    public Func<CancellationToken, Task<long>>? CustomEstimate { get; init; }

    /// <summary>True when cleaning changes machine-wide state and warrants a restore point.</summary>
    public bool NeedsRestorePoint { get; init; }

    // ── mutable UI state ──────────────────────────────────────────
    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    private TargetState _state = TargetState.Idle;
    public TargetState State { get => _state; set { if (Set(ref _state, value)) Raise(nameof(StatusText)); } }

    private long _size;
    public long Size { get => _size; set { if (Set(ref _size, value)) { Raise(nameof(SizeText)); Raise(nameof(StatusText)); } } }

    private int _fileCount;
    public int FileCount { get => _fileCount; set { if (Set(ref _fileCount, value)) Raise(nameof(StatusText)); } }

    public List<ScanHit> Hits { get; } = new();

    // ── outcome of the last clean ─────────────────────────────────
    private long _freedBytes;
    /// <summary>Bytes that actually left the disk.</summary>
    public long FreedBytes { get => _freedBytes; set { if (Set(ref _freedBytes, value)) RaiseOutcome(); } }

    private long _quarantinedBytes;
    /// <summary>Bytes moved to the quarantine. Still occupying the disk until purged.</summary>
    public long QuarantinedBytes { get => _quarantinedBytes; set { if (Set(ref _quarantinedBytes, value)) RaiseOutcome(); } }

    private long _pendingRebootBytes;
    /// <summary>Bytes queued for removal at next boot because the file was locked.</summary>
    public long PendingRebootBytes { get => _pendingRebootBytes; set { if (Set(ref _pendingRebootBytes, value)) RaiseOutcome(); } }

    private long _blockedBytes;
    /// <summary>Bytes we could not touch at all.</summary>
    public long BlockedBytes { get => _blockedBytes; set { if (Set(ref _blockedBytes, value)) RaiseOutcome(); } }

    private int _removedCount;
    public int RemovedCount { get => _removedCount; set { if (Set(ref _removedCount, value)) RaiseOutcome(); } }

    private int _blockedCount;
    public int BlockedCount { get => _blockedCount; set { if (Set(ref _blockedCount, value)) RaiseOutcome(); } }

    private string _blockedBy = "";
    /// <summary>Programs holding the files open, e.g. "Google Chrome, Discord".</summary>
    public string BlockedBy { get => _blockedBy; set { if (Set(ref _blockedBy, value)) RaiseOutcome(); } }

    private void RaiseOutcome()
    {
        Raise(nameof(StatusText));
        Raise(nameof(OutcomeText));
        Raise(nameof(HasProblem));
    }

    public string SizeText => Size > 0 ? Humanize.Bytes(Size) : "—";

    public string StatusText => State switch
    {
        TargetState.Scanning => "сканирование…",
        TargetState.Scanned when Size <= 0 && FileCount == 0 => "чисто",
        TargetState.Scanned => $"{Humanize.Bytes(Size)} · {Humanize.Files(FileCount)}",
        TargetState.Cleaning => "очистка…",
        TargetState.Cleaned => OutcomeText,
        TargetState.Failed => "не удалось",
        _ => ""
    };

    /// <summary>Plain account of what happened, including what did not happen.</summary>
    public string OutcomeText
    {
        get
        {
            if (State is not (TargetState.Cleaned or TargetState.Failed)) return "";

            var parts = new List<string>();
            if (FreedBytes > 0) parts.Add($"освобождено {Humanize.Bytes(FreedBytes)}");
            if (QuarantinedBytes > 0) parts.Add($"в карантин {Humanize.Bytes(QuarantinedBytes)}");
            if (PendingRebootBytes > 0) parts.Add($"{Humanize.Bytes(PendingRebootBytes)} удалится после перезагрузки");
            if (BlockedBytes > 0)
            {
                var who = string.IsNullOrEmpty(BlockedBy) ? "" : $" — занято: {BlockedBy}";
                parts.Add($"не удалось {Humanize.Bytes(BlockedBytes)}{who}");
            }

            return parts.Count == 0 ? "нечего было удалять" : string.Join(" · ", parts);
        }
    }

    /// <summary>True when something did not get removed and the row deserves attention.</summary>
    public bool HasProblem => State == TargetState.Failed
                              || (State == TargetState.Cleaned && (BlockedBytes > 0 || PendingRebootBytes > 0));

    public string RiskText => Risk switch
    {
        RiskLevel.Safe => "БЕЗОПАСНО",
        RiskLevel.Moderate => "ВНИМАНИЕ",
        _ => "АГРЕССИВНО"
    };

    public void Reset()
    {
        Hits.Clear();
        Size = 0;
        FileCount = 0;
        FreedBytes = 0;
        QuarantinedBytes = 0;
        PendingRebootBytes = 0;
        BlockedBytes = 0;
        RemovedCount = 0;
        BlockedCount = 0;
        BlockedBy = "";
        State = TargetState.Idle;
    }
}
