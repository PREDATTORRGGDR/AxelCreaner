using System.Collections.Generic;
using System.Text.Json;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;

namespace AxelCleaner.Core.Tuning;

public sealed class ScheduledTaskItem : ObservableObject
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public string Description { get; init; } = "";
    public string Author { get; init; } = "";

    /// <summary>Set when the task appears on the curated "worth disabling" list.</summary>
    public string Rationale { get; init; } = "";
    public bool IsRecommendedTarget { get; init; }

    private string _state = "";
    public string State { get => _state; set { if (Set(ref _state, value)) { Raise(nameof(IsEnabled)); Raise(nameof(StateText)); } } }

    public bool IsEnabled => !State.Equals("Disabled", StringComparison.OrdinalIgnoreCase);

    public string StateText => State switch
    {
        "Disabled" => "отключена",
        "Running" => "выполняется",
        "Ready" => "готова",
        "Queued" => "в очереди",
        _ => State.ToLowerInvariant()
    };

    private bool _busy;
    public bool IsBusy { get => _busy; set => Set(ref _busy, value); }

    public string FullPath => Path.TrimEnd('\\') + "\\" + Name;
}

/// <summary>
/// Reads the Task Scheduler through PowerShell and toggles entries with schtasks.
/// The curated list focuses on telemetry collectors and third-party auto-updaters —
/// the tasks that wake the disk when the machine should be idle.
/// </summary>
public static class ScheduledTaskManager
{
    private sealed record Curated(string Match, string Rationale);

    private static readonly Curated[] CuratedTasks =
    {
        new(@"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
            "Собирает данные о совместимости установленных программ и отправляет их в Microsoft. Регулярно нагружает диск и процессор на несколько минут."),
        new(@"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
            "Обновляет базу телеметрии совместимости."),
        new(@"\Microsoft\Windows\Application Experience\StartupAppTask",
            "Собирает статистику автозагружаемых приложений."),
        new(@"\Microsoft\Windows\Application Experience\PcaPatchDbTask",
            "Обновляет базу помощника по совместимости."),
        new(@"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
            "Программа улучшения качества ПО — отправка статистики использования."),
        new(@"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip",
            "Телеметрия USB-устройств."),
        new(@"\Microsoft\Windows\Customer Experience Improvement Program\KernelCeipTask",
            "Телеметрия ядра."),
        new(@"\Microsoft\Windows\Autochk\Proxy",
            "Выгружает данные CEIP, собранные при проверке диска."),
        new(@"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector",
            "Собирает диагностику SMART для отправки в Microsoft. Само предупреждение о сбое диска работает и без этой задачи."),
        new(@"\Microsoft\Windows\Feedback\Siuf\DmClient",
            "Клиент «Центра отзывов»: периодически показывает опросы."),
        new(@"\Microsoft\Windows\Feedback\Siuf\DmClientOnScenarioDownload",
            "Загрузка сценариев опросов «Центра отзывов»."),
        new(@"\Microsoft\Windows\Windows Error Reporting\QueueReporting",
            "Отправка накопленных отчётов об ошибках."),
        new(@"\Microsoft\Windows\CloudExperienceHost\CreateObjectTask",
            "Часть облачного помощника первичной настройки."),
        new(@"\Microsoft\Windows\Retail Demo\CleanupOfflineContent",
            "Обслуживание демонстрационного режима для магазинов."),
        new(@"\Microsoft\Windows\Maps\MapsUpdateTask",
            "Обновление офлайн-карт в фоне."),
        new(@"\Microsoft\Windows\Maps\MapsToastTask",
            "Уведомления приложения «Карты»."),
        new(@"\Microsoft\Windows\Shell\FamilySafetyMonitor",
            "Мониторинг родительского контроля."),
        new(@"\Microsoft\Windows\Shell\FamilySafetyRefreshTask",
            "Обновление правил родительского контроля."),
        new(@"\Microsoft\Windows\Speech\SpeechModelDownloadTask",
            "Фоновая загрузка речевых моделей."),
        new(@"\Microsoft\Windows\Power Efficiency Diagnostics\AnalyzeSystem",
            "Анализ энергоэффективности — пишет отчёты, которые никто не читает."),
        new(@"\Microsoft\Windows\Device Information\Device",
            "Сбор сведений об устройстве."),
        new(@"\Microsoft\Windows\Device Information\Device User",
            "Сбор сведений о пользователе устройства."),
        new(@"\Microsoft\Office\OfficeTelemetryAgentLogOn",
            "Телеметрия Microsoft Office при входе."),
        new(@"\Microsoft\Office\OfficeTelemetryAgentFallBack",
            "Резервный агент телеметрии Office."),
        new(@"\Microsoft\Office\Office ClickToRun Service Monitor",
            "Монитор службы обновления Office."),
        new(@"GoogleUpdateTaskMachineUA",
            "Автообновление Google в фоне. Chrome обновляется и при обычном запуске."),
        new(@"GoogleUpdateTaskMachineCore",
            "Ядро автообновления Google."),
        new(@"GoogleSystem\GoogleUpdater",
            "Новый автообновлятор Google."),
        new(@"MicrosoftEdgeUpdateTaskMachineUA",
            "Фоновое автообновление Edge."),
        new(@"MicrosoftEdgeUpdateTaskMachineCore",
            "Ядро автообновления Edge."),
        new(@"Adobe Acrobat Update Task",
            "Автообновление Acrobat."),
        new(@"AdobeGCInvoker",
            "Проверка лицензий Adobe."),
        new(@"CCleanerSkipUAC",
            "Остаток от CCleaner."),
        new(@"NvTmRep",
            "Отчёты телеметрии NVIDIA."),
        new(@"NvTmMon",
            "Монитор телеметрии NVIDIA."),
        new(@"NvProfileUpdater",
            "Обновление игровых профилей NVIDIA в фоне."),
    };

    public static async Task<List<ScheduledTaskItem>> EnumerateAsync(CancellationToken ct = default)
    {
        const string script = """
            $ErrorActionPreference = 'SilentlyContinue'
            Get-ScheduledTask | ForEach-Object {
                [pscustomobject]@{
                    Name        = $_.TaskName
                    Path        = $_.TaskPath
                    State       = [string]$_.State
                    Author      = [string]$_.Author
                    Description = [string]$_.Description
                }
            } | ConvertTo-Json -Compress -Depth 3
            """;

        var r = await Shell.PowerShellAsync(script, 180_000, ct).ConfigureAwait(false);
        var json = r.StdOut.Trim();
        if (json.Length == 0)
        {
            Log.Warn("Не удалось получить список задач планировщика.");
            return new List<ScheduledTaskItem>();
        }

        List<RawTask>? raw;
        try
        {
            raw = json.StartsWith('[')
                ? JsonSerializer.Deserialize<List<RawTask>>(json)
                : new List<RawTask> { JsonSerializer.Deserialize<RawTask>(json)! };
        }
        catch (Exception ex)
        {
            Log.Warn("Разбор списка задач не удался: " + ex.Message);
            return new List<ScheduledTaskItem>();
        }

        var items = new List<ScheduledTaskItem>();
        foreach (var t in raw ?? new List<RawTask>())
        {
            if (string.IsNullOrWhiteSpace(t.Name)) continue;

            var full = (t.Path ?? "\\").TrimEnd('\\') + "\\" + t.Name;
            var curated = CuratedTasks.FirstOrDefault(c =>
                full.Contains(c.Match, StringComparison.OrdinalIgnoreCase));

            items.Add(new ScheduledTaskItem
            {
                Name = t.Name!,
                Path = t.Path ?? "\\",
                State = t.State ?? "Unknown",
                Author = t.Author ?? "",
                Description = t.Description ?? "",
                IsRecommendedTarget = curated is not null,
                Rationale = curated?.Rationale ?? ""
            });
        }

        return items
            .OrderByDescending(i => i.IsRecommendedTarget)
            .ThenBy(i => i.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static async Task<bool> SetEnabledAsync(ScheduledTaskItem item, bool enabled, CancellationToken ct = default)
    {
        item.IsBusy = true;
        try
        {
            var flag = enabled ? "/ENABLE" : "/DISABLE";
            var r = await Shell.RunAsync("schtasks.exe", $"/Change /TN \"{item.FullPath}\" {flag}", 30_000, ct)
                               .ConfigureAwait(false);

            if (!r.Ok)
            {
                Log.Error($"Задача «{item.Name}»: {r.All.Trim()}");
                return false;
            }

            item.State = enabled ? "Ready" : "Disabled";
            Log.Good($"Задача «{item.Name}» {(enabled ? "включена" : "отключена")}.");
            return true;
        }
        finally { item.IsBusy = false; }
    }

    public static void Snapshot(IEnumerable<ScheduledTaskItem> tasks)
    {
        var payload = tasks.Select(t => new { t.Name, t.Path, t.State }).ToList();
        BackupManager.SaveSnapshot("tasks", "Состояние задач планировщика", payload);
    }

    private sealed class RawTask
    {
        public string? Name { get; set; }
        public string? Path { get; set; }
        public string? State { get; set; }
        public string? Author { get; set; }
        public string? Description { get; set; }
    }
}
