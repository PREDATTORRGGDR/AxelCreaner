using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Tuning;
using AxelCleaner.Views;

namespace AxelCleaner.ViewModels;

public sealed class StartupViewModel : ObservableObject
{
    public StartupViewModel()
    {
        View = CollectionViewSource.GetDefaultView(Entries);
        View.Filter = o => o is StartupEntry e && Matches(e);

        RefreshCommand = new AsyncCommand(LoadAsync, () => !IsBusy);
        ToggleCommand = new RelayCommand(o => Toggle(o as StartupEntry));
        DisableHeavyCommand = new AsyncCommand(DisableHeavyAsync, () => !IsBusy);
        SnapshotCommand = new RelayCommand(() => StartupManager.Snapshot(Entries));
    }

    public ObservableCollection<StartupEntry> Entries { get; } = new();
    public ICollectionView View { get; }

    public AsyncCommand RefreshCommand { get; }
    public RelayCommand ToggleCommand { get; }
    public AsyncCommand DisableHeavyCommand { get; }
    public RelayCommand SnapshotCommand { get; }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            RefreshCommand.RaiseCanExecuteChanged();
            DisableHeavyCommand.RaiseCanExecuteChanged();
        }
    }

    private string _filter = "";
    public string Filter
    {
        get => _filter;
        set { if (Set(ref _filter, value)) View.Refresh(); }
    }

    private bool _onlyEnabled;
    public bool OnlyEnabled
    {
        get => _onlyEnabled;
        set { if (Set(ref _onlyEnabled, value)) View.Refresh(); }
    }

    public string Summary =>
        $"Всего записей: {Entries.Count} · включено: {Entries.Count(e => e.IsEnabled)} · " +
        $"с высоким влиянием: {Entries.Count(e => e.IsEnabled && e.Impact >= 3)}";

    public async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            var entries = await Task.Run(StartupManager.Enumerate);
            Entries.Clear();
            foreach (var e in entries) Entries.Add(e);
            Raise(nameof(Summary));
            View.Refresh();
            Log.Info($"Автозагрузка: найдено записей — {entries.Count}.");
        }
        finally { IsBusy = false; }
    }

    private void Toggle(StartupEntry? entry)
    {
        if (entry is null) return;

        if (StartupManager.SetEnabled(entry, !entry.IsEnabled))
            Raise(nameof(Summary));
    }

    private async Task DisableHeavyAsync()
    {
        var heavy = Entries.Where(e => e.IsEnabled && e.Impact >= 3).ToList();
        if (heavy.Count == 0)
        {
            GlassDialog.Info("Нечего отключать", "Тяжёлых программ в автозагрузке не найдено.");
            return;
        }

        var confirmed = GlassDialog.Confirm(
            "Отключить тяжёлую автозагрузку",
            $"Будет отключено записей: {heavy.Count}. Программы никуда не денутся — просто перестанут запускаться сами при входе в систему.",
            string.Join(Environment.NewLine, heavy.Select(e => $"  ·  {e.Name}  ({e.SourceText})")),
            confirmText: "Отключить");

        if (!confirmed) return;

        IsBusy = true;
        try
        {
            StartupManager.Snapshot(Entries);
            await Task.Run(() =>
            {
                foreach (var e in heavy) StartupManager.SetEnabled(e, false);
            });
            Raise(nameof(Summary));
            View.Refresh();
        }
        finally { IsBusy = false; }
    }

    private bool Matches(StartupEntry e)
    {
        if (OnlyEnabled && !e.IsEnabled) return false;
        if (Filter.Length == 0) return true;
        return e.Name.Contains(Filter, StringComparison.OrdinalIgnoreCase)
            || e.Command.Contains(Filter, StringComparison.OrdinalIgnoreCase)
            || e.Publisher.Contains(Filter, StringComparison.OrdinalIgnoreCase);
    }
}
