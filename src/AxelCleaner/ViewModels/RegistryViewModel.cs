using System.Collections.ObjectModel;
using AxelCleaner.Core.Cleaning;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;
using AxelCleaner.Views;

namespace AxelCleaner.ViewModels;

public sealed class RegistryViewModel : ObservableObject
{
    private readonly RegistryCleaner _cleaner = new();
    private CancellationTokenSource? _cts;

    public RegistryViewModel()
    {
        ScanCommand = new AsyncCommand(ScanAsync, () => !IsBusy);
        RepairCommand = new AsyncCommand(RepairAsync, () => !IsBusy && Issues.Any(i => i.IsSelected));
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        SelectAllCommand = new RelayCommand(() => SetAll(true));
        SelectNoneCommand = new RelayCommand(() => SetAll(false));
        OpenBackupsCommand = new RelayCommand(() => Shell.Open(Paths.Backups));
    }

    public ObservableCollection<RegistryIssue> Issues { get; } = new();

    public AsyncCommand ScanCommand { get; }
    public AsyncCommand RepairCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand SelectNoneCommand { get; }
    public RelayCommand OpenBackupsCommand { get; }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            ScanCommand.RaiseCanExecuteChanged();
            RepairCommand.RaiseCanExecuteChanged();
            CancelCommand.RaiseCanExecuteChanged();
        }
    }

    private string _status = "Реестр ещё не проверялся";
    public string Status { get => _status; private set => Set(ref _status, value); }

    private bool _hasScanned;
    public bool HasScanned { get => _hasScanned; private set => Set(ref _hasScanned, value); }

    public int IssueCount => Issues.Count;

    public async Task ScanAsync()
    {
        _cts = new CancellationTokenSource();
        IsBusy = true;
        Issues.Clear();
        Status = "Проверка реестра…";

        var progress = new Progress<string>(s => Status = "Проверяю: " + s);

        try
        {
            var found = await _cleaner.ScanAsync(progress, _cts.Token);
            foreach (var issue in found.OrderBy(i => i.Kind).ThenBy(i => i.Detail))
            {
                issue.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(RegistryIssue.IsSelected)) RepairCommand.RaiseCanExecuteChanged();
                };
                Issues.Add(issue);
            }

            HasScanned = true;
            Raise(nameof(IssueCount));
            RepairCommand.RaiseCanExecuteChanged();

            Status = Issues.Count == 0
                ? "Проблем не найдено — реестр в порядке"
                : $"Найдено записей с проблемами: {Issues.Count}";
        }
        catch (OperationCanceledException)
        {
            Status = "Проверка отменена";
        }
        finally
        {
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    public async Task RepairAsync()
    {
        var selected = Issues.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0) return;

        var byKind = selected.GroupBy(i => i.KindText)
                             .OrderByDescending(g => g.Count())
                             .Select(g => $"  ·  {g.Key} — {g.Count()}");

        var confirmed = GlassDialog.Confirm(
            "Исправить записи реестра",
            $"Будет удалено записей: {selected.Count}. Перед изменением создаётся .reg-файл, которым всё возвращается двойным щелчком.",
            string.Join(Environment.NewLine, byKind),
            confirmText: "Исправить");

        if (!confirmed) return;

        _cts = new CancellationTokenSource();
        IsBusy = true;
        Status = "Создаю резервную копию и исправляю…";

        try
        {
            var fixedCount = await _cleaner.RepairAsync(selected, _cts.Token);

            foreach (var issue in selected) Issues.Remove(issue);
            Raise(nameof(IssueCount));
            Status = $"Исправлено записей: {fixedCount}";

            GlassDialog.Info("Реестр исправлен",
                $"Удалено записей: {fixedCount}.",
                "Резервная копия лежит в папке резервных копий. Чтобы вернуть всё как было, откройте .reg-файл двойным щелчком и подтвердите слияние.");
        }
        catch (OperationCanceledException)
        {
            Status = "Исправление отменено";
        }
        finally
        {
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void SetAll(bool value)
    {
        foreach (var i in Issues) i.IsSelected = value;
        RepairCommand.RaiseCanExecuteChanged();
    }
}
