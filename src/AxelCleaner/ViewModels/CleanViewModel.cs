using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using AxelCleaner.Core.Cleaning;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;
using AxelCleaner.Views;

namespace AxelCleaner.ViewModels;

public sealed class CleanGroup
{
    public required string Name { get; init; }
    public required ObservableCollection<CleanTarget> Items { get; init; }
}

public sealed class CleanViewModel : ObservableObject
{
    private readonly CleanEngine _engine = new();
    private readonly List<CleanTarget> _all;
    private CancellationTokenSource? _cts;

    public CleanViewModel()
    {
        _all = CleanerCatalog.Build();

        Groups = new ObservableCollection<CleanGroup>(
            _all.GroupBy(t => t.Group)
                .Select(g => new CleanGroup { Name = g.Key, Items = new ObservableCollection<CleanTarget>(g) }));

        foreach (var t in _all)
            t.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(CleanTarget.IsSelected) or nameof(CleanTarget.Size))
                    RefreshSelection();
            };

        ScanCommand = new AsyncCommand(ScanAsync, () => !IsBusy);
        CleanCommand = new AsyncCommand(CleanAsync, () => !IsBusy && SelectedFoundBytes > 0);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        SelectSafeCommand = new RelayCommand(() => Select(t => t.Risk == RiskLevel.Safe));
        SelectRecommendedCommand = new RelayCommand(() => Select(t => t.EnabledByDefault));
        SelectAllCommand = new RelayCommand(() => Select(_ => true));
        SelectNoneCommand = new RelayCommand(() => Select(_ => false));

        Log.Written += OnLogWritten;

        RefreshSelection();
    }

    public ObservableCollection<CleanGroup> Groups { get; }

    /// <summary>Last few log lines, mirrored into the cleaning overlay.</summary>
    public ObservableCollection<LogEntry> LogTail { get; } = new();

    private void OnLogWritten(LogEntry entry)
    {
        if (entry.Level == LogLevel.Trace) return;
        LogTail.Add(entry);
        while (LogTail.Count > 9) LogTail.RemoveAt(0);
    }

    public AsyncCommand ScanCommand { get; }
    public AsyncCommand CleanCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand SelectSafeCommand { get; }
    public RelayCommand SelectRecommendedCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand SelectNoneCommand { get; }

    // ── state ─────────────────────────────────────────────────────
    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            ScanCommand.RaiseCanExecuteChanged();
            CleanCommand.RaiseCanExecuteChanged();
            CancelCommand.RaiseCanExecuteChanged();
        }
    }

    private string _status = "Готов к сканированию";
    public string Status { get => _status; private set => Set(ref _status, value); }

    private double _progress;
    public double Progress { get => _progress; private set => Set(ref _progress, value); }

    private long _foundBytes;
    public long FoundBytes
    {
        get => _foundBytes;
        private set { if (Set(ref _foundBytes, value)) Raise(nameof(FoundText)); }
    }

    private long _selectedFoundBytes;
    public long SelectedFoundBytes
    {
        get => _selectedFoundBytes;
        private set
        {
            if (!Set(ref _selectedFoundBytes, value)) return;
            Raise(nameof(SelectedText));
            CleanCommand.RaiseCanExecuteChanged();
        }
    }

    private int _selectedCount;
    public int SelectedCount { get => _selectedCount; private set => Set(ref _selectedCount, value); }

    private bool _hasScanned;
    public bool HasScanned { get => _hasScanned; private set => Set(ref _hasScanned, value); }

    // ── live state for the cleaning overlay ───────────────────────
    private bool _isCleaning;
    public bool IsCleaning { get => _isCleaning; private set => Set(ref _isCleaning, value); }

    private string _phase = "";
    public string Phase { get => _phase; private set => Set(ref _phase, value); }

    private string _currentCategory = "";
    public string CurrentCategory { get => _currentCategory; private set => Set(ref _currentCategory, value); }

    private string _currentDetail = "";
    public string CurrentDetail { get => _currentDetail; private set => Set(ref _currentDetail, value); }

    private long _freedSoFar;
    public long FreedSoFar
    {
        get => _freedSoFar;
        private set { if (Set(ref _freedSoFar, value)) Raise(nameof(FreedSoFarText)); }
    }
    public string FreedSoFarText => Humanize.Bytes(FreedSoFar);

    private int _filesDone;
    public int FilesDone { get => _filesDone; private set => Set(ref _filesDone, value); }

    private int _filesBlocked;
    public int FilesBlocked { get => _filesBlocked; private set => Set(ref _filesBlocked, value); }

    private string _lastReport = "";
    /// <summary>Banner shown after a run, so the outcome does not vanish with the dialog.</summary>
    public string LastReport { get => _lastReport; private set => Set(ref _lastReport, value); }

    private string _lastReportDetails = "";
    /// <summary>Full multi-line breakdown, shown in the banner tooltip after a run.</summary>
    public string LastReportDetails { get => _lastReportDetails; private set => Set(ref _lastReportDetails, value); }

    public string FoundText => Humanize.Bytes(FoundBytes);
    public string SelectedText => Humanize.Bytes(SelectedFoundBytes);

    /// <summary>Move risky deletions to quarantine instead of removing them outright.</summary>
    private bool _useQuarantine = true;
    public bool UseQuarantine { get => _useQuarantine; set => Set(ref _useQuarantine, value); }

    private bool _shredFiles;
    public bool ShredFiles { get => _shredFiles; set => Set(ref _shredFiles, value); }

    public event Action<CleanSummary>? Cleaned;

    // ── operations ────────────────────────────────────────────────

    public async Task ScanAsync()
    {
        _cts = new CancellationTokenSource();
        IsBusy = true;
        Progress = 0;
        Status = "Сканирование…";
        Log.Info("Начинаю сканирование мусора.");

        var progress = new Progress<ScanProgress>(p =>
        {
            Progress = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
            Status = $"{p.Current} — найдено {Humanize.Bytes(p.BytesSoFar)}";
            FoundBytes = p.BytesSoFar;
        });

        try
        {
            var summary = await Task.Run(() => _engine.ScanAsync(_all, progress, _cts.Token), _cts.Token);
            FoundBytes = summary.Bytes;
            HasScanned = true;
            Progress = 100;
            Status = summary.Bytes > 0
                ? $"Найдено {Humanize.Bytes(summary.Bytes)} в {Humanize.Files(summary.Files)}"
                : "Мусора не обнаружено — система уже чистая";
        }
        catch (OperationCanceledException)
        {
            Status = "Сканирование отменено";
            Log.Warn("Сканирование отменено пользователем.");
        }
        finally
        {
            IsBusy = false;
            RefreshSelection();
            _cts?.Dispose();
            _cts = null;
        }
    }

    public async Task CleanAsync()
    {
        var selected = _all.Where(t => t.IsSelected && (t.Size > 0 || t.CustomClean is not null)).ToList();
        if (selected.Count == 0) return;

        var risky = selected.Where(t => t.Risk != RiskLevel.Safe).ToList();
        var needsRestorePoint = selected.Any(t => t.NeedsRestorePoint);

        var details = string.Join(Environment.NewLine,
            selected.OrderByDescending(t => t.Size)
                    .Take(14)
                    .Select(t => $"  ·  {t.Name} — {Humanize.Bytes(t.Size)}"));

        if (selected.Count > 14) details += Environment.NewLine + $"  …и ещё {selected.Count - 14}";

        var warning = risky.Count == 0
            ? ""
            : Environment.NewLine + Environment.NewLine + "Необратимые пункты:" + Environment.NewLine +
              string.Join(Environment.NewLine, risky.Select(t => $"  ·  {t.Name} — {t.Consequence}"));

        // Files held open by a running program cannot be deleted. Say so up front
        // rather than letting the user discover it in the results.
        var blockers = DetectBlockingApps(selected);
        var blockerNote = blockers.Count == 0
            ? ""
            : Environment.NewLine + Environment.NewLine +
              "Сейчас запущено: " + string.Join(", ", blockers) + "." + Environment.NewLine +
              "Часть их файлов занята и не удалится. Закройте эти программы для полной очистки — " +
              "то, что останется занятым, будет удалено при следующей перезагрузке.";

        var confirmed = GlassDialog.Confirm(
            "Подтвердите очистку",
            $"Найдено {Humanize.Bytes(SelectedFoundBytes)} в {Humanize.Count(selected.Count, "категории", "категориях", "категориях")}. " +
            "Реально освободится меньше: часть файлов занята работающими программами.",
            details + warning + blockerNote,
            confirmText: "Очистить",
            danger: risky.Count > 0);

        if (!confirmed) { Log.Info("Очистка отменена пользователем."); return; }

        _cts = new CancellationTokenSource();
        IsBusy = true;
        IsCleaning = true;
        Progress = 0;
        FreedSoFar = 0;
        FilesDone = 0;
        FilesBlocked = 0;
        CurrentCategory = "";
        CurrentDetail = "";
        LastReport = "";

        try
        {
            if (needsRestorePoint)
            {
                Phase = "Создаю точку восстановления";
                CurrentDetail = "это может занять пару минут";
                await BackupManager.CreateRestorePointAsync("Axel Cleaner — перед глубокой очисткой", _cts.Token);
            }

            Phase = "Очистка";

            var options = new CleanOptions { UseQuarantine = UseQuarantine, ShredFiles = ShredFiles };
            var progress = new Progress<ScanProgress>(p =>
            {
                Progress = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
                CurrentCategory = p.Current;
                CurrentDetail = p.Detail;
                FreedSoFar = p.BytesSoFar;
                FilesDone = p.FilesDone;
                FilesBlocked = p.FilesBlocked;
                Status = $"{p.Current} — освобождено {Humanize.Bytes(p.BytesSoFar)}";
            });

            var summary = await Task.Run(() => _engine.CleanAsync(selected, options, progress, _cts.Token), _cts.Token);

            Progress = 100;
            FreedSoFar = summary.FreedBytes;
            Status = $"Освобождено {Humanize.Bytes(summary.FreedBytes)} за {Humanize.Duration(summary.Elapsed)}";
            LastReport = BuildReportLine(summary);
            LastReportDetails = BuildReportDetails(summary);
            Cleaned?.Invoke(summary);
        }
        catch (OperationCanceledException)
        {
            Status = "Очистка отменена";
            Log.Warn("Очистка отменена пользователем.");
        }
        finally
        {
            // Drop the overlay before anything else can steal focus: leaving it up while
            // dialogs open is what used to strand the app behind a hidden modal window.
            IsCleaning = false;
            IsBusy = false;
            RefreshSelection();
            _cts?.Dispose();
            _cts = null;
        }
    }

    /// <summary>Names of running programs known to hold the selected categories' files open.</summary>
    private static List<string> DetectBlockingApps(IEnumerable<CleanTarget> selected)
    {
        var groups = selected.Select(t => t.Group).ToHashSet();

        var watch = new List<(string Process, string Friendly, string Group)>
        {
            ("chrome", "Google Chrome", CleanerCatalog.GroupBrowsers),
            ("msedge", "Microsoft Edge", CleanerCatalog.GroupBrowsers),
            ("brave", "Brave", CleanerCatalog.GroupBrowsers),
            ("firefox", "Firefox", CleanerCatalog.GroupBrowsers),
            ("opera", "Opera", CleanerCatalog.GroupBrowsers),
            ("vivaldi", "Vivaldi", CleanerCatalog.GroupBrowsers),
            ("browser", "Yandex Browser", CleanerCatalog.GroupBrowsers),
            ("Discord", "Discord", CleanerCatalog.GroupApps),
            ("Spotify", "Spotify", CleanerCatalog.GroupApps),
            ("Teams", "Microsoft Teams", CleanerCatalog.GroupApps),
            ("ms-teams", "Microsoft Teams", CleanerCatalog.GroupApps),
            ("slack", "Slack", CleanerCatalog.GroupApps),
            ("Telegram", "Telegram", CleanerCatalog.GroupApps),
            ("steam", "Steam", CleanerCatalog.GroupGraphics),
            ("Code", "Visual Studio Code", CleanerCatalog.GroupDev),
            ("devenv", "Visual Studio", CleanerCatalog.GroupDev),
        };

        var found = new List<string>();
        foreach (var (process, friendly, group) in watch)
        {
            if (!groups.Contains(group)) continue;
            if (found.Contains(friendly)) continue;
            try
            {
                if (System.Diagnostics.Process.GetProcessesByName(process).Length > 0)
                    found.Add(friendly);
            }
            catch { /* enumeration can race with process exit */ }
        }

        return found;
    }

    private static string BuildReportLine(CleanSummary s)
    {
        var parts = new List<string> { $"освобождено {Humanize.Bytes(s.FreedBytes)}" };
        if (s.QuarantinedBytes > 0) parts.Add($"в карантине {Humanize.Bytes(s.QuarantinedBytes)}");
        if (s.PendingRebootBytes > 0) parts.Add($"{Humanize.Bytes(s.PendingRebootBytes)} после перезагрузки");
        if (s.BlockedBytes > 0) parts.Add($"не удалось {Humanize.Bytes(s.BlockedBytes)}");
        return string.Join(" · ", parts);
    }

    private static string BuildReportDetails(CleanSummary s)
    {
        var sb = new System.Text.StringBuilder();

        sb.AppendLine($"Освобождено на диске:        {Humanize.Bytes(s.FreedBytes)}");
        sb.AppendLine($"Удалено файлов:              {s.RemovedFiles}");

        if (s.QuarantinedBytes > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Перемещено в карантин:       {Humanize.Bytes(s.QuarantinedBytes)}");
            sb.AppendLine("Эти файлы всё ещё занимают место на диске. Они хранятся 14 дней,");
            sb.AppendLine("чтобы их можно было вернуть, а потом удаляются автоматически.");
            sb.AppendLine("Освободить место сразу можно в разделе «Резервные копии».");
        }

        if (s.PendingRebootBytes > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Удалится при перезагрузке:   {Humanize.Bytes(s.PendingRebootBytes)}");
            sb.AppendLine("Файлы были заняты работающими программами и поставлены в очередь");
            sb.AppendLine("на удаление системой при следующем запуске Windows.");
        }

        if (s.BlockedBytes > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Не удалось удалить:          {Humanize.Bytes(s.BlockedBytes)} ({s.BlockedFiles} шт.)");
            if (s.BlockingApps.Count > 0)
                sb.AppendLine("Держат файлы: " + string.Join(", ", s.BlockingApps.Take(6)));
            sb.AppendLine("Закройте эти программы и запустите очистку ещё раз.");
        }

        sb.AppendLine();
        sb.AppendLine($"Время: {Humanize.Duration(s.Elapsed)}");
        return sb.ToString().TrimEnd();
    }

    private void Select(Func<CleanTarget, bool> predicate)
    {
        foreach (var t in _all) t.IsSelected = predicate(t);
    }

    private void RefreshSelection()
    {
        var selected = _all.Where(t => t.IsSelected).ToList();
        SelectedCount = selected.Count;
        SelectedFoundBytes = selected.Sum(t => t.Size);
    }
}
