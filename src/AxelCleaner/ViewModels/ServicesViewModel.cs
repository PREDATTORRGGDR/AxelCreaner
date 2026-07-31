using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;
using AxelCleaner.Core.Tuning;
using AxelCleaner.Views;

namespace AxelCleaner.ViewModels;

public sealed class ServicesViewModel : ObservableObject
{
    public ServicesViewModel()
    {
        View = CollectionViewSource.GetDefaultView(Services);
        View.Filter = o => o is ServiceItem s && Matches(s);

        RefreshCommand = new AsyncCommand(LoadAsync, () => !IsBusy);
        ApplyRecommendedCommand = new AsyncCommand(ApplyRecommendedAsync, () => !IsBusy);
        SetManualCommand = new AsyncCommand(o => SetAsync(o as ServiceItem, ServiceStartType.Manual));
        SetDisabledCommand = new AsyncCommand(o => SetAsync(o as ServiceItem, ServiceStartType.Disabled));
        SetAutomaticCommand = new AsyncCommand(o => SetAsync(o as ServiceItem, ServiceStartType.Automatic));
        SnapshotCommand = new RelayCommand(() => ServiceManager.Snapshot(Services));
    }

    public ObservableCollection<ServiceItem> Services { get; } = new();
    public ICollectionView View { get; }

    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand ApplyRecommendedCommand { get; }
    public AsyncCommand SetManualCommand { get; }
    public AsyncCommand SetDisabledCommand { get; }
    public AsyncCommand SetAutomaticCommand { get; }
    public RelayCommand SnapshotCommand { get; }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            RefreshCommand.RaiseCanExecuteChanged();
            ApplyRecommendedCommand.RaiseCanExecuteChanged();
        }
    }

    private string _filter = "";
    public string Filter { get => _filter; set { if (Set(ref _filter, value)) View.Refresh(); } }

    private bool _onlyRecommended = true;
    public bool OnlyRecommended
    {
        get => _onlyRecommended;
        set { if (Set(ref _onlyRecommended, value)) View.Refresh(); }
    }

    private string _status = "";
    public string Status { get => _status; private set => Set(ref _status, value); }

    public string Summary =>
        $"Служб всего: {Services.Count} · рекомендаций: {Services.Count(s => s.IsRecommendedTarget)} · " +
        $"уже настроено: {Services.Count(s => s.IsRecommendedTarget && s.IsTuned)}";

    public async Task LoadAsync()
    {
        IsBusy = true;
        Status = "Читаю список служб…";
        try
        {
            var items = await ServiceManager.EnumerateAsync();
            Services.Clear();
            foreach (var s in items) Services.Add(s);
            Raise(nameof(Summary));
            View.Refresh();
            Status = "";
            Log.Info($"Службы: прочитано {items.Count}.");
        }
        finally { IsBusy = false; }
    }

    private async Task SetAsync(ServiceItem? item, ServiceStartType target)
    {
        if (item is null || IsBusy) return;

        if (target == ServiceStartType.Disabled)
        {
            var confirmed = GlassDialog.Confirm(
                "Отключить службу",
                $"«{item.DisplayName}» будет остановлена, и её запуск отключён.",
                (item.Rationale.Length > 0 ? item.Rationale + Environment.NewLine + Environment.NewLine : "") +
                "Имя службы: " + item.Name + Environment.NewLine +
                "Вернуть: выберите «Вручную» или «Автоматически» в этом же списке.",
                confirmText: "Отключить", danger: true);

            if (!confirmed) return;
        }

        await ServiceManager.SetStartTypeAsync(item, target);
        Raise(nameof(Summary));
    }

    private async Task ApplyRecommendedAsync()
    {
        var pending = Services.Where(s => s.IsRecommendedTarget && !s.IsTuned).ToList();
        if (pending.Count == 0)
        {
            GlassDialog.Info("Всё уже настроено", "Все рекомендации по службам применены.");
            return;
        }

        var details = string.Join(Environment.NewLine, pending.Select(s =>
        {
            var to = s.Recommended switch
            {
                ServiceStartType.Manual => "вручную",
                ServiceStartType.Disabled => "отключена",
                ServiceStartType.Automatic => "автоматически",
                _ => "—"
            };
            return $"  ·  {s.DisplayName} → {to}";
        }));

        var confirmed = GlassDialog.Confirm(
            "Применить рекомендации",
            $"Будет изменён тип запуска у {Humanize.Count(pending.Count, "службы", "служб", "служб")}. " +
            "Перед изменением создаются точка восстановления и снимок текущих настроек.",
            details, confirmText: "Применить", danger: true);

        if (!confirmed) return;

        IsBusy = true;
        try
        {
            ServiceManager.Snapshot(Services);
            Status = "Создаю точку восстановления…";
            await BackupManager.CreateRestorePointAsync("Axel Cleaner — перед настройкой служб");

            var done = 0;
            foreach (var s in pending)
            {
                Status = $"Настраиваю: {s.DisplayName}";
                if (await ServiceManager.SetStartTypeAsync(s, s.Recommended)) done++;
            }

            Status = "";
            Raise(nameof(Summary));
            View.Refresh();

            GlassDialog.Info("Службы настроены",
                $"Изменено служб: {done} из {pending.Count}.",
                "Изменения вступят в силу полностью после перезагрузки. " +
                "Снимок исходных настроек сохранён в разделе «Резервные копии».");
        }
        finally { IsBusy = false; }
    }

    private bool Matches(ServiceItem s)
    {
        if (OnlyRecommended && !s.IsRecommendedTarget) return false;
        if (Filter.Length == 0) return true;
        return s.DisplayName.Contains(Filter, StringComparison.OrdinalIgnoreCase)
            || s.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase);
    }
}
