using System.Collections.ObjectModel;
using System.Windows.Threading;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Tuning;
using AxelCleaner.Views;

namespace AxelCleaner.ViewModels;

public sealed class DashboardViewModel : ObservableObject
{
    private readonly CleanViewModel _clean;
    private readonly DispatcherTimer _timer;

    public DashboardViewModel(CleanViewModel clean)
    {
        _clean = clean;

        QuickCleanCommand = new AsyncCommand(QuickCleanAsync, () => !_clean.IsBusy);
        ReleaseMemoryCommand = new AsyncCommand(ReleaseMemoryAsync, () => !IsReleasingMemory);

        RefreshDrives();
        Tick();

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();

        // The media type is probed in the background at start-up.
        SystemProbe.StorageDetected += () =>
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(
                new Action(() => Raise(nameof(StorageAdviceText))));
    }

    public string OsName => SystemProbe.OsName;
    public string CpuName => SystemProbe.CpuName;
    public string CoresText => Humanize.Count(SystemProbe.CpuCores, "поток", "потока", "потоков");
    public string ElevationText => App.IsElevated ? "Права администратора" : "Ограниченный режим";
    public bool IsElevated => App.IsElevated;

    public ObservableCollection<DriveSnapshot> Drives { get; } = new();

    public AsyncCommand QuickCleanCommand { get; }
    public AsyncCommand ReleaseMemoryCommand { get; }

    // ── live counters ─────────────────────────────────────────────
    private double _cpuLoad;
    public double CpuLoad { get => _cpuLoad; private set { if (Set(ref _cpuLoad, value)) Raise(nameof(CpuText)); } }
    public string CpuText => $"{CpuLoad:N0}%";

    private double _memoryLoad;
    public double MemoryLoad { get => _memoryLoad; private set => Set(ref _memoryLoad, value); }

    private string _memoryText = "";
    public string MemoryText { get => _memoryText; private set => Set(ref _memoryText, value); }

    private string _memoryPercentText = "";
    public string MemoryPercentText { get => _memoryPercentText; private set => Set(ref _memoryPercentText, value); }

    private string _uptimeText = "";
    public string UptimeText { get => _uptimeText; private set => Set(ref _uptimeText, value); }

    private bool _isReleasingMemory;
    public bool IsReleasingMemory
    {
        get => _isReleasingMemory;
        private set { if (Set(ref _isReleasingMemory, value)) ReleaseMemoryCommand.RaiseCanExecuteChanged(); }
    }

    private string _lastAction = "Ещё ничего не делали в этой сессии";
    public string LastAction { get => _lastAction; private set => Set(ref _lastAction, value); }

    public string StorageAdviceText => SystemProbe.SystemDriveIsSsd
        ? "Системный диск — SSD. Дефрагментация не нужна и вредна; выигрыш даёт освобождение места и снятие фоновой нагрузки."
        : "Системный диск — HDD. Здесь освобождение места и отключение фоновых задач дают самый заметный эффект.";

    private void Tick()
    {
        CpuLoad = SystemProbe.CpuLoad();

        var mem = SystemProbe.Memory();
        MemoryLoad = mem.LoadPercent;
        MemoryPercentText = $"{mem.LoadPercent}%";
        MemoryText = mem.UsedText;

        var up = SystemProbe.Uptime;
        UptimeText = up.TotalDays >= 1
            ? $"{(int)up.TotalDays} д {up.Hours} ч"
            : $"{up.Hours} ч {up.Minutes} мин";
    }

    public void RefreshDrives()
    {
        Drives.Clear();
        foreach (var d in SystemProbe.Drives()) Drives.Add(d);
    }

    private async Task QuickCleanAsync()
    {
        LastAction = "Быстрая очистка: сканирую…";
        _clean.SelectSafeCommand.Execute(null);
        await _clean.ScanAsync();

        if (_clean.SelectedFoundBytes <= 0)
        {
            LastAction = "Быстрая очистка: мусора не найдено";
            return;
        }

        await _clean.CleanAsync();
        RefreshDrives();
        LastAction = "Быстрая очистка завершена";
    }

    private async Task ReleaseMemoryAsync()
    {
        IsReleasingMemory = true;
        try
        {
            var before = SystemProbe.Memory();
            var result = await MemoryOptimizer.ReleaseAsync(purgeStandby: true, trimWorkingSets: true);
            Tick();

            LastAction = result.Freed > 0
                ? $"Освобождено {Humanize.Bytes(result.Freed)} оперативной памяти"
                : "Память уже используется эффективно";

            GlassDialog.Info("Освобождение памяти",
                result.Freed > 0
                    ? $"Стало доступно на {Humanize.Bytes(result.Freed)} больше."
                    : "Освобождать было нечего — свободной памяти не прибавилось.",
                $"Было свободно: {Humanize.Bytes((long)before.Available)}\n" +
                $"Стало свободно: {Humanize.Bytes((long)SystemProbe.Memory().Available)}\n" +
                $"Сжато рабочих наборов: {result.ProcessesTrimmed}\n" +
                $"Список ожидания очищен: {(result.StandbyPurged ? "да" : "нет")}\n\n" +
                "Это разовая мера: данные из списка ожидания будут прочитаны с диска заново, " +
                "если понадобятся. Полезно перед запуском игры или виртуальной машины, " +
                "но не заменяет установку дополнительной памяти.");
        }
        finally { IsReleasingMemory = false; }
    }

    public void Stop() => _timer.Stop();
}
