using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Tuning;
using AxelCleaner.Views;

namespace AxelCleaner.ViewModels;

public sealed class TasksViewModel : ObservableObject
{
    public TasksViewModel()
    {
        View = CollectionViewSource.GetDefaultView(Tasks);
        View.Filter = o => o is ScheduledTaskItem t && Matches(t);

        RefreshCommand = new AsyncCommand(LoadAsync, () => !IsBusy);
        ToggleCommand = new AsyncCommand(o => ToggleAsync(o as ScheduledTaskItem));
        DisableRecommendedCommand = new AsyncCommand(DisableRecommendedAsync, () => !IsBusy);
    }

    public ObservableCollection<ScheduledTaskItem> Tasks { get; } = new();
    public ICollectionView View { get; }

    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand ToggleCommand { get; }
    public AsyncCommand DisableRecommendedCommand { get; }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            RefreshCommand.RaiseCanExecuteChanged();
            DisableRecommendedCommand.RaiseCanExecuteChanged();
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
        $"Задач всего: {Tasks.Count} · в списке рекомендаций: {Tasks.Count(t => t.IsRecommendedTarget)} · " +
        $"из них включено: {Tasks.Count(t => t.IsRecommendedTarget && t.IsEnabled)}";

    public async Task LoadAsync()
    {
        IsBusy = true;
        Status = "Читаю планировщик заданий…";
        try
        {
            var items = await ScheduledTaskManager.EnumerateAsync();
            Tasks.Clear();
            foreach (var t in items) Tasks.Add(t);
            Raise(nameof(Summary));
            View.Refresh();
            Status = "";
            Log.Info($"Планировщик: прочитано задач — {items.Count}.");
        }
        finally { IsBusy = false; }
    }

    private async Task ToggleAsync(ScheduledTaskItem? item)
    {
        if (item is null) return;
        await ScheduledTaskManager.SetEnabledAsync(item, !item.IsEnabled);
        Raise(nameof(Summary));
    }

    private async Task DisableRecommendedAsync()
    {
        var pending = Tasks.Where(t => t.IsRecommendedTarget && t.IsEnabled).ToList();
        if (pending.Count == 0)
        {
            GlassDialog.Info("Нечего отключать", "Все рекомендованные задачи уже отключены.");
            return;
        }

        var confirmed = GlassDialog.Confirm(
            "Отключить фоновые задачи",
            $"Будет отключено задач: {pending.Count}. Это сборщики телеметрии и фоновые автообновления — они просыпаются по расписанию и нагружают диск.",
            string.Join(Environment.NewLine, pending.Select(t => $"  ·  {t.Name}")),
            confirmText: "Отключить");

        if (!confirmed) return;

        IsBusy = true;
        try
        {
            ScheduledTaskManager.Snapshot(Tasks);

            var done = 0;
            foreach (var t in pending)
            {
                Status = "Отключаю: " + t.Name;
                if (await ScheduledTaskManager.SetEnabledAsync(t, false)) done++;
            }

            Status = "";
            Raise(nameof(Summary));
            View.Refresh();

            GlassDialog.Info("Задачи отключены",
                $"Отключено задач: {done} из {pending.Count}.",
                "Снимок исходного состояния сохранён в разделе «Резервные копии». " +
                "Любую задачу можно включить обратно переключателем в этом списке.");
        }
        finally { IsBusy = false; }
    }

    private bool Matches(ScheduledTaskItem t)
    {
        if (OnlyRecommended && !t.IsRecommendedTarget) return false;
        if (Filter.Length == 0) return true;
        return t.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase)
            || t.Path.Contains(Filter, StringComparison.OrdinalIgnoreCase);
    }
}
