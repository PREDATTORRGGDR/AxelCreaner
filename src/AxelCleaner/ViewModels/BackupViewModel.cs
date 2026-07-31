using System.Collections.ObjectModel;
using System.IO;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;
using AxelCleaner.Views;

namespace AxelCleaner.ViewModels;

public sealed class BackupRow
{
    public required BackupRecord Record { get; init; }

    public string Title => Record.Title;
    public string When => Record.Created.ToString("dd.MM.yyyy HH:mm");
    public string Kind => Record.Kind switch
    {
        "restore-point" => "Точка восстановления",
        "registry" => "Реестр (.reg)",
        "services" => "Службы",
        "startup" => "Автозагрузка",
        "tasks" => "Планировщик",
        "quarantine" => "Карантин файлов",
        _ => Record.Kind
    };

    public string Location => Record.Path;
    public bool CanRestore => Record.Kind is "registry" or "quarantine";
    public bool CanOpen => Record.Kind != "restore-point" && (File.Exists(Record.Path) || Directory.Exists(Record.Path));
}

public sealed class BackupViewModel : ObservableObject
{
    public BackupViewModel()
    {
        RefreshCommand = new RelayCommand(Load);
        OpenFolderCommand = new RelayCommand(() => Shell.Open(Paths.Backups));
        OpenLogCommand = new RelayCommand(() => Shell.Open(Path.GetDirectoryName(Log.CurrentFile)!));
        RestoreCommand = new RelayCommand(o => Restore(o as BackupRow));
        OpenItemCommand = new RelayCommand(o => OpenItem(o as BackupRow));
        SystemRestoreCommand = new RelayCommand(() => Shell.Open("rstrui.exe"));
        PurgeQuarantineCommand = new RelayCommand(PurgeQuarantine);
        Load();
    }

    public ObservableCollection<BackupRow> Rows { get; } = new();

    public RelayCommand RefreshCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand OpenLogCommand { get; }
    public RelayCommand RestoreCommand { get; }
    public RelayCommand OpenItemCommand { get; }
    public RelayCommand SystemRestoreCommand { get; }
    public RelayCommand PurgeQuarantineCommand { get; }

    public string Summary => Rows.Count == 0
        ? "Резервных копий пока нет"
        : $"Записей: {Rows.Count} · папка: {Paths.Backups}";

    private long _quarantineSize;
    public long QuarantineSize
    {
        get => _quarantineSize;
        private set { if (Set(ref _quarantineSize, value)) Raise(nameof(QuarantineText)); }
    }

    public string QuarantineText => QuarantineSize > 0
        ? $"Карантин занимает {Humanize.Bytes(QuarantineSize)} на диске. Это место освободится автоматически через 14 дней — или прямо сейчас."
        : "Карантин пуст.";

    public void Load()
    {
        Rows.Clear();
        foreach (var r in BackupManager.LoadIndex())
            Rows.Add(new BackupRow { Record = r });
        Raise(nameof(Summary));
        QuarantineSize = BackupManager.QuarantineSize();
    }

    private void PurgeQuarantine()
    {
        if (QuarantineSize <= 0)
        {
            GlassDialog.Info("Карантин пуст", "Освобождать нечего.");
            return;
        }

        var confirmed = GlassDialog.Confirm(
            "Очистить карантин",
            $"Будет окончательно удалено {Humanize.Bytes(QuarantineSize)}. После этого вернуть эти файлы будет нельзя.",
            Paths.Quarantine, confirmText: "Очистить", danger: true);

        if (!confirmed) return;

        var freed = BackupManager.PurgeQuarantineNow();
        Load();
        GlassDialog.Info("Карантин очищен", $"На диске освободилось {Humanize.Bytes(freed)}.");
    }

    private void OpenItem(BackupRow? row)
    {
        if (row is null) return;
        Shell.Open(Directory.Exists(row.Record.Path)
            ? row.Record.Path
            : Path.GetDirectoryName(row.Record.Path) ?? Paths.Backups);
    }

    private void Restore(BackupRow? row)
    {
        if (row is null) return;

        if (row.Record.Kind == "registry")
        {
            var confirmed = GlassDialog.Confirm(
                "Вернуть значения реестра",
                "Будет выполнено слияние сохранённого .reg-файла с реестром — записи вернутся в состояние на момент копии.",
                row.Record.Path, confirmText: "Восстановить", danger: true);

            if (!confirmed) return;

            _ = Shell.RunAsync("reg.exe", $"import \"{row.Record.Path}\"")
                     .ContinueWith(t =>
                     {
                         if (t.Result.Ok) Log.Good("Реестр восстановлен из " + Path.GetFileName(row.Record.Path));
                         else Log.Error("Восстановление не удалось: " + t.Result.All.Trim());
                     });
        }
        else if (row.Record.Kind == "quarantine")
        {
            var confirmed = GlassDialog.Confirm(
                "Вернуть файлы из карантина",
                "Файлы будут возвращены по исходным путям.",
                row.Record.Path, confirmText: "Восстановить");

            if (!confirmed) return;

            var count = BackupManager.RestoreQuarantine(row.Record.Path);
            GlassDialog.Info("Восстановление завершено", $"Возвращено файлов: {count}.");
        }
    }
}
