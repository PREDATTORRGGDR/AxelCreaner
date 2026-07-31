using System.Collections.ObjectModel;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;
using AxelCleaner.Core.Tuning;
using AxelCleaner.Views;

namespace AxelCleaner.ViewModels;

public sealed class TweakGroup
{
    public required string Name { get; init; }
    public required ObservableCollection<Tweak> Items { get; init; }
}

public sealed class TweaksViewModel : ObservableObject
{
    private readonly List<Tweak> _all;

    public TweaksViewModel()
    {
        _all = TweakCatalog.Build();

        Groups = new ObservableCollection<TweakGroup>(
            _all.GroupBy(t => t.Category)
                .Select(g => new TweakGroup { Name = g.Key, Items = new ObservableCollection<Tweak>(g) }));

        ToggleCommand = new AsyncCommand(o => ToggleAsync(o as Tweak));
        ApplyPerformanceCommand = new AsyncCommand(ApplyPerformanceAsync, () => !IsBusy);
        RefreshCommand = new RelayCommand(Refresh);
    }

    public ObservableCollection<TweakGroup> Groups { get; }

    public AsyncCommand ToggleCommand { get; }
    public AsyncCommand ApplyPerformanceCommand { get; }
    public RelayCommand RefreshCommand { get; }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set { if (Set(ref _isBusy, value)) ApplyPerformanceCommand.RaiseCanExecuteChanged(); }
    }

    public string Summary => $"Применено настроек: {_all.Count(t => t.IsApplied)} из {_all.Count}";

    private async Task ToggleAsync(Tweak? tweak)
    {
        if (tweak is null) return;

        var turningOn = !tweak.IsApplied;
        if (turningOn)
        {
            var confirmed = GlassDialog.Confirm(
                tweak.Name,
                tweak.Description,
                "Что изменится: " + tweak.Consequence + Environment.NewLine + Environment.NewLine +
                "Затрагиваемые ключи реестра сохраняются в .reg-файл перед изменением. " +
                "Переключатель работает в обе стороны.",
                confirmText: "Включить");

            if (!confirmed) return;
        }

        await TweakCatalog.SetAsync(tweak, turningOn);
        Raise(nameof(Summary));
    }

    private async Task ApplyPerformanceAsync()
    {
        var pending = _all.Where(t => t.IsPerformance && !t.IsApplied).ToList();
        if (pending.Count == 0)
        {
            GlassDialog.Info("Всё уже включено", "Все настройки с измеримым эффектом на производительность применены.");
            return;
        }

        var details = string.Join(Environment.NewLine + Environment.NewLine,
            pending.Select(t => $"  ·  {t.Name}{Environment.NewLine}     {t.Consequence}"));

        var confirmed = GlassDialog.Confirm(
            "Применить набор «Производительность»",
            $"Будет включено настроек: {pending.Count}. Это те пункты, у которых есть измеримый эффект, а не косметический.",
            details, confirmText: "Применить", danger: true);

        if (!confirmed) return;

        IsBusy = true;
        try
        {
            await BackupManager.CreateRestorePointAsync("Axel Cleaner — перед применением настроек");
            foreach (var t in pending) await TweakCatalog.SetAsync(t, true);
            Raise(nameof(Summary));

            GlassDialog.Info("Настройки применены",
                $"Включено настроек: {pending.Count}.",
                "Часть изменений вступит в силу после перезагрузки или повторного входа в систему.");
        }
        finally { IsBusy = false; }
    }

    public void Refresh()
    {
        foreach (var t in _all) t.Refresh();
        Raise(nameof(Summary));
    }
}
