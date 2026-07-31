using System.Collections.ObjectModel;
using System.IO;
using AxelCleaner.Core.Deep;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;
using AxelCleaner.Core.Tuning;
using AxelCleaner.Views;

namespace AxelCleaner.ViewModels;

/// <summary>The main screen: see the whole volume first, then decide what goes.</summary>
public sealed class DeepViewModel : ObservableObject
{
    private readonly MftScanner _scanner = new();
    private CancellationTokenSource? _cts;
    private DiskTree? _tree;

    public DeepViewModel()
    {
        Drives = new ObservableCollection<string>(SystemProbe.Drives().Select(d => d.Name));
        SelectedDrive = Drives.FirstOrDefault() ?? Paths.SystemDrive.TrimEnd('\\');

        ScanCommand = new AsyncCommand(ScanAsync, () => !IsBusy);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        UpCommand = new RelayCommand(GoUp, () => Current?.Parent is not null);
        OpenCommand = new RelayCommand(o => OpenInExplorer(o as FileNode));
        DeleteNodeCommand = new AsyncCommand(o => DeleteNodeAsync(o as FileNode));

        ScanZonesCommand = new AsyncCommand(ScanZonesAsync, () => !IsBusy);
        ReclaimZonesCommand = new AsyncCommand(ReclaimZonesAsync, () => !IsBusy);

        ScanOrphansCommand = new AsyncCommand(ScanOrphansAsync, () => !IsBusy);
        DeleteOrphansCommand = new AsyncCommand(DeleteOrphansAsync, () => !IsBusy);

        ScanDuplicatesCommand = new AsyncCommand(ScanDuplicatesAsync, () => !IsBusy);
        ResolveDuplicatesCommand = new AsyncCommand(ResolveDuplicatesAsync, () => !IsBusy);

        ToggleExpertCommand = new RelayCommand(ToggleExpert);

        Zones = new ObservableCollection<BlindZone>(BlindZoneScanner.Build());
    }

    // ── shared state ──────────────────────────────────────────────

    public ObservableCollection<string> Drives { get; }

    private string _selectedDrive = "C:";
    public string SelectedDrive { get => _selectedDrive; set => Set(ref _selectedDrive, value); }

    private int _tab;
    public int Tab { get => _tab; set => Set(ref _tab, value); }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            foreach (var c in new AsyncCommand[]
                     {
                         ScanCommand, ScanZonesCommand, ReclaimZonesCommand, ScanOrphansCommand,
                         DeleteOrphansCommand, ScanDuplicatesCommand, ResolveDuplicatesCommand
                     }) c.RaiseCanExecuteChanged();
            CancelCommand.RaiseCanExecuteChanged();
        }
    }

    private string _status = "Диск ещё не просканирован";
    public string Status { get => _status; private set => Set(ref _status, value); }

    public AsyncCommand ScanCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand UpCommand { get; }
    public RelayCommand OpenCommand { get; }
    public AsyncCommand DeleteNodeCommand { get; }
    public AsyncCommand ScanZonesCommand { get; }
    public AsyncCommand ReclaimZonesCommand { get; }
    public AsyncCommand ScanOrphansCommand { get; }
    public AsyncCommand DeleteOrphansCommand { get; }
    public AsyncCommand ScanDuplicatesCommand { get; }
    public AsyncCommand ResolveDuplicatesCommand { get; }
    public RelayCommand ToggleExpertCommand { get; }

    // ── disk map ──────────────────────────────────────────────────

    private FileNode? _current;
    public FileNode? Current
    {
        get => _current;
        private set
        {
            if (!Set(ref _current, value)) return;
            Raise(nameof(CurrentPath));
            Raise(nameof(CurrentSizeText));
            UpCommand.RaiseCanExecuteChanged();
            RefreshLists();
        }
    }

    public string CurrentPath => Current?.FullPath ?? "";
    public string CurrentSizeText => Current is null ? "" : Humanize.Bytes(Current.TotalSize);

    private string _hoverText = "";
    public string HoverText { get => _hoverText; set => Set(ref _hoverText, value); }

    public ObservableCollection<FileNode> Entries { get; } = new();
    public ObservableCollection<FileNode> BiggestFiles { get; } = new();
    public ObservableCollection<FileNode> StaleFiles { get; } = new();

    private string _summary = "";
    public string Summary { get => _summary; private set => Set(ref _summary, value); }

    public async Task ScanAsync()
    {
        _cts = new CancellationTokenSource();
        IsBusy = true;
        Status = "Читаю таблицу файлов…";

        var progress = new Progress<string>(s => Status = s);

        try
        {
            _tree = await _scanner.ScanAsync(SelectedDrive, progress, _cts.Token);
            Current = _tree.Root;

            Summary = $"{_tree.NodeCount:N0} записей · занято {Humanize.Bytes(_tree.Root.TotalSize)} · " +
                      $"свободно {Humanize.Bytes(_tree.FreeBytes)} · за {Humanize.Duration(_tree.Elapsed)}" +
                      (_tree.FromMft ? " · прямое чтение MFT" : " · обход папок");

            Status = _tree.FromMft
                ? "Карта построена по таблице NTFS"
                : "Карта построена обходом папок";
        }
        catch (OperationCanceledException) { Status = "Сканирование отменено"; }
        finally
        {
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    public void Drill(FileNode node)
    {
        if (node.IsDirectory && node.Children is { Count: > 0 }) Current = node;
        else OpenInExplorer(node);
    }

    private void GoUp()
    {
        if (Current?.Parent is not null) Current = Current.Parent;
    }

    private void RefreshLists()
    {
        Entries.Clear();
        BiggestFiles.Clear();
        StaleFiles.Clear();
        if (Current is null) return;

        foreach (var c in (Current.Children ?? new List<FileNode>()).Take(300)) Entries.Add(c);

        // The tree is a snapshot taken at scan time. Anything removed since — by us, by
        // another program, or by an uninstaller — would otherwise keep showing up in the
        // actionable lists and refuse to disappear on refresh.
        foreach (var f in DiskTree.LargestFiles(Current, 200))
        {
            if (BiggestFiles.Count >= 120) break;
            if (StillOnDisk(f)) BiggestFiles.Add(f);
        }

        foreach (var f in DiskTree.StaleFiles(Current, minDays: 365, minSize: 32L * 1024 * 1024, take: 200))
        {
            if (StaleFiles.Count >= 120) break;
            if (StillOnDisk(f)) StaleFiles.Add(f);
        }
    }

    private static bool StillOnDisk(FileNode node)
    {
        try
        {
            var path = node.FullPath;
            return node.IsDirectory ? Directory.Exists(path) : File.Exists(path);
        }
        catch { return false; }
    }

    private static void OpenInExplorer(FileNode? node)
    {
        if (node is null) return;
        var path = node.FullPath;
        try
        {
            if (Directory.Exists(path)) Shell.Open(path);
            else if (File.Exists(path))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe",
                    $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Warn($"Не удалось открыть {path}: {ex.Message}"); }
    }

    private async Task DeleteNodeAsync(FileNode? node)
    {
        if (node is null) return;
        var path = node.FullPath;

        if (!PathGuard.IsDeletable(path, out var reason))
        {
            GlassDialog.Error("Удаление заблокировано",
                $"«{node.Name}» защищён: {reason}.",
                PathGuard.ExpertMode
                    ? path
                    : path + "\n\nСнять защиту можно переключателем «Режим эксперта» на этом экране.");
            return;
        }

        var confirmed = GlassDialog.Confirm(
            "Удалить безвозвратно",
            $"«{node.Name}» — {Humanize.Bytes(node.TotalSize)}. Мимо корзины, без возможности отмены.",
            path + (node.IsDirectory ? $"\n\nВнутри файлов: {node.FileCount:N0}" : "") +
            "\n\nЗанятые файлы будут поставлены в очередь на удаление при перезагрузке.",
            confirmText: "Удалить", danger: true);

        if (!confirmed) return;

        IsBusy = true;
        try
        {
            var outcome = await Task.Run(() => node.IsDirectory
                ? ForceDelete.DeleteDirectory(path)
                : ForceDelete.DeleteFile(path));

            Log.Info($"{path}: {outcome.Result} — {outcome.Detail}");

            if (outcome.Result == ForceResult.Blocked)
            {
                GlassDialog.Error("Не удалось удалить", outcome.Detail, path);
            }
            else
            {
                // Only drop it from the tree once it is really gone. A file queued for
                // deletion at reboot still occupies its bytes until then, and pretending
                // otherwise would make the map lie about free space.
                if (!StillOnDisk(node))
                {
                    var parent = node.Parent;
                    parent?.Children?.Remove(node);
                    if (parent is not null) DiskTree.Rollup(_tree?.Root ?? parent);
                }
                RefreshLists();

                GlassDialog.Info("Удалено",
                    outcome.Result == ForceResult.ScheduledForReboot
                        ? "Часть файлов занята — они будут удалены при следующей перезагрузке."
                        : $"Освобождено {Humanize.Bytes(outcome.Bytes)}.",
                    outcome.Detail);
            }
        }
        finally { IsBusy = false; }
    }

    // ── blind zones ───────────────────────────────────────────────

    public ObservableCollection<BlindZone> Zones { get; }

    public string ZonesSummary
    {
        get
        {
            var total = Zones.Sum(z => z.Size);
            return total > 0
                ? $"В слепых зонах найдено {Humanize.Bytes(total)}"
                : "Слепые зоны ещё не измерялись";
        }
    }

    private async Task ScanZonesAsync()
    {
        _cts = new CancellationTokenSource();
        IsBusy = true;
        try
        {
            var progress = new Progress<string>(s => Status = "Измеряю: " + s);
            await BlindZoneScanner.MeasureAsync(Zones, progress, _cts.Token);
            Raise(nameof(ZonesSummary));
            Status = ZonesSummary;
        }
        catch (OperationCanceledException) { Status = "Измерение отменено"; }
        finally { IsBusy = false; _cts?.Dispose(); _cts = null; }
    }

    private async Task ReclaimZonesAsync()
    {
        var chosen = Zones.Where(z => z.IsSelected && z.Reclaim is not null).ToList();
        if (chosen.Count == 0)
        {
            GlassDialog.Info("Ничего не выбрано", "Отметьте зоны, которые нужно освободить.");
            return;
        }

        var details = string.Join(Environment.NewLine + Environment.NewLine,
            chosen.Select(z => $"  ·  {z.Name} — {z.SizeText}{Environment.NewLine}     {z.Consequence}"));

        var destructive = chosen.Any(z => z.IsDestructive);

        var confirmed = GlassDialog.Confirm(
            "Освободить слепые зоны",
            $"Выбрано зон: {chosen.Count}, суммарно {Humanize.Bytes(chosen.Sum(z => z.Size))}. " +
            (destructive ? "Часть операций необратима." : "Сжатие дисков данные не трогает."),
            details, confirmText: "Освободить", danger: destructive);

        if (!confirmed) return;

        _cts = new CancellationTokenSource();
        IsBusy = true;
        long freed = 0;

        try
        {
            if (destructive)
                await BackupManager.CreateRestorePointAsync("Axel Cleaner — перед очисткой слепых зон", _cts.Token);

            foreach (var z in chosen)
            {
                _cts.Token.ThrowIfCancellationRequested();
                Status = z.Name;
                z.IsBusy = true;
                try
                {
                    var got = await z.Reclaim!(_cts.Token);
                    freed += got;
                    z.Size = Math.Max(0, z.Size - got);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Log.Warn($"{z.Name}: {ex.Message}"); }
                finally { z.IsBusy = false; }
            }

            Raise(nameof(ZonesSummary));
            Status = $"Освобождено {Humanize.Bytes(freed)}";
            GlassDialog.Info("Готово", $"Освобождено {Humanize.Bytes(freed)}.",
                "Сжатие виртуальных дисков и удаление теневых копий вступают в силу сразу.");
        }
        catch (OperationCanceledException) { Status = "Операция отменена"; }
        finally { IsBusy = false; _cts?.Dispose(); _cts = null; }
    }

    // ── orphans ───────────────────────────────────────────────────

    public ObservableCollection<OrphanCandidate> Orphans { get; } = new();

    public string OrphansSummary => Orphans.Count == 0
        ? "Поиск ещё не выполнялся"
        : $"Найдено каталогов: {Orphans.Count} · суммарно {Humanize.Bytes(Orphans.Sum(o => o.Size))} · " +
          $"выбрано {Humanize.Bytes(Orphans.Where(o => o.IsSelected).Sum(o => o.Size))}";

    private async Task ScanOrphansAsync()
    {
        _cts = new CancellationTokenSource();
        IsBusy = true;
        Orphans.Clear();

        try
        {
            var progress = new Progress<string>(s => Status = s);
            var found = await OrphanHunter.ScanAsync(progress, _cts.Token);

            foreach (var o in found)
            {
                o.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(OrphanCandidate.IsSelected)) Raise(nameof(OrphansSummary));
                };
                Orphans.Add(o);
            }

            Raise(nameof(OrphansSummary));
            Status = OrphansSummary;
        }
        catch (OperationCanceledException) { Status = "Поиск отменён"; }
        finally { IsBusy = false; _cts?.Dispose(); _cts = null; }
    }

    private async Task DeleteOrphansAsync()
    {
        var chosen = Orphans.Where(o => o.IsSelected).ToList();
        if (chosen.Count == 0) return;

        var details = string.Join(Environment.NewLine,
            chosen.Take(20).Select(o => $"  ·  {o.Name} — {o.SizeText} ({o.Area}, {o.AgeText})"));
        if (chosen.Count > 20) details += Environment.NewLine + $"  …и ещё {chosen.Count - 20}";

        var confirmed = GlassDialog.Confirm(
            "Удалить остатки программ",
            $"Будет удалено каталогов: {chosen.Count}, суммарно {Humanize.Bytes(chosen.Sum(o => o.Size))}. " +
            "Проверьте список: определение делается по совпадению имён и может ошибаться.",
            details, confirmText: "Удалить", danger: true);

        if (!confirmed) return;

        _cts = new CancellationTokenSource();
        IsBusy = true;
        long freed = 0;
        var failed = 0;

        try
        {
            foreach (var o in chosen)
            {
                _cts.Token.ThrowIfCancellationRequested();
                Status = o.Name;

                var outcome = await Task.Run(() => ForceDelete.DeleteDirectory(o.Path), _cts.Token);
                if (outcome.Result == ForceResult.Blocked) failed++;
                else { freed += outcome.Bytes; Orphans.Remove(o); }
            }

            Raise(nameof(OrphansSummary));
            Status = $"Освобождено {Humanize.Bytes(freed)}";
            GlassDialog.Info("Готово", $"Освобождено {Humanize.Bytes(freed)}.",
                failed > 0 ? $"Не удалось удалить каталогов: {failed} — они заняты работающими программами." : "");
        }
        catch (OperationCanceledException) { Status = "Удаление отменено"; }
        finally { IsBusy = false; _cts?.Dispose(); _cts = null; }
    }

    // ── duplicates ────────────────────────────────────────────────

    public ObservableCollection<DuplicateGroup> Duplicates { get; } = new();

    private bool _useHardLinks = true;
    public bool UseHardLinks { get => _useHardLinks; set => Set(ref _useHardLinks, value); }

    public string DuplicatesSummary => Duplicates.Count == 0
        ? "Поиск ещё не выполнялся"
        : $"Групп: {Duplicates.Count} · можно освободить {Humanize.Bytes(Duplicates.Sum(d => d.Recoverable))}";

    private async Task ScanDuplicatesAsync()
    {
        _cts = new CancellationTokenSource();
        IsBusy = true;
        Duplicates.Clear();

        try
        {
            var roots = new List<string>
            {
                Path.Combine(Paths.UserProfile, "Downloads"),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            }.Where(Directory.Exists).ToList();

            var progress = new Progress<string>(s => Status = s);
            var finder = new DuplicateFinder();
            var groups = await finder.ScanAsync(roots, progress, _cts.Token);

            foreach (var g in groups.Take(500)) Duplicates.Add(g);
            Raise(nameof(DuplicatesSummary));
            Status = DuplicatesSummary;
        }
        catch (OperationCanceledException) { Status = "Поиск отменён"; }
        finally { IsBusy = false; _cts?.Dispose(); _cts = null; }
    }

    private async Task ResolveDuplicatesAsync()
    {
        var chosen = Duplicates.Where(d => d.IsSelected).ToList();
        if (chosen.Count == 0) return;

        var confirmed = GlassDialog.Confirm(
            UseHardLinks ? "Заменить дубликаты ссылками" : "Удалить дубликаты",
            UseHardLinks
                ? $"Лишние копии будут заменены жёсткими ссылками на оригинал. Все пути продолжат работать, " +
                  $"место освободится: {Humanize.Bytes(chosen.Sum(d => d.Recoverable))}."
                : $"Лишние копии будут удалены безвозвратно. Освободится {Humanize.Bytes(chosen.Sum(d => d.Recoverable))}.",
            string.Join(Environment.NewLine, chosen.Take(15).Select(d => $"  ·  {d.Title} — {d.CountText}, {d.SizeText}")),
            confirmText: UseHardLinks ? "Заменить ссылками" : "Удалить",
            danger: !UseHardLinks);

        if (!confirmed) return;

        _cts = new CancellationTokenSource();
        IsBusy = true;

        try
        {
            var progress = new Progress<string>(s => Status = s);
            var summary = await DuplicateFinder.ResolveAsync(chosen, UseHardLinks, progress, _cts.Token);

            foreach (var d in chosen) Duplicates.Remove(d);
            Raise(nameof(DuplicatesSummary));
            Status = $"Освобождено {Humanize.Bytes(summary.Freed)}";

            GlassDialog.Info("Готово", $"Освобождено {Humanize.Bytes(summary.Freed)}.",
                $"Заменено ссылками: {summary.Linked}\nУдалено: {summary.Deleted}\nНе удалось: {summary.Failed}");
        }
        catch (OperationCanceledException) { Status = "Операция отменена"; }
        finally { IsBusy = false; _cts?.Dispose(); _cts = null; }
    }

    // ── expert mode ───────────────────────────────────────────────

    public bool ExpertMode => PathGuard.ExpertMode;

    public string ExpertText => PathGuard.ExpertMode
        ? "Режим эксперта включён: защита путей снята"
        : "Обычный режим: системные и личные папки защищены";

    private void ToggleExpert()
    {
        if (!PathGuard.ExpertMode)
        {
            var confirmed = GlassDialog.Confirm(
                "Включить режим эксперта",
                "Будет снят белый список разрешённых корней и защита личных и системных папок. " +
                "Программа перестанет вам мешать — и перестанет вас страховать.",
                "После включения удалить можно будет что угодно, куда дотягиваются права администратора: " +
                "содержимое System32, Документы, Program Files.\n\n" +
                "Неприкосновенной остаётся только папка резервных копий самой программы — без неё " +
                "нельзя было бы ничего вернуть.\n\n" +
                "Резервные копии, карантин и подтверждения продолжают работать.",
                confirmText: "Включить", danger: true);

            if (!confirmed) return;
        }

        PathGuard.ExpertMode = !PathGuard.ExpertMode;
        Raise(nameof(ExpertMode));
        Raise(nameof(ExpertText));
    }
}
