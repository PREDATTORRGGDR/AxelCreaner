using System.Collections.Generic;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;
using Microsoft.Win32;

namespace AxelCleaner.Core.Tuning;

public enum ServiceStartType { Boot = 0, System = 1, Automatic = 2, Manual = 3, Disabled = 4, Unknown = 99 }

public sealed class ServiceItem : ObservableObject
{
    public required string Name { get; init; }
    public required string DisplayName { get; init; }
    public string Description { get; init; } = "";

    /// <summary>Why this service is on the recommended list, and what breaks if it goes.</summary>
    public string Rationale { get; init; } = "";

    public ServiceStartType Recommended { get; init; } = ServiceStartType.Unknown;
    public bool IsRecommendedTarget { get; init; }
    public bool IsProtected { get; init; }

    private ServiceStartType _startType;
    public ServiceStartType StartType
    {
        get => _startType;
        set { if (Set(ref _startType, value)) { Raise(nameof(StartTypeText)); Raise(nameof(IsTuned)); } }
    }

    private bool _isRunning;
    public bool IsRunning { get => _isRunning; set { if (Set(ref _isRunning, value)) Raise(nameof(StateText)); } }

    private bool _busy;
    public bool IsBusy { get => _busy; set => Set(ref _busy, value); }

    public string StartTypeText => StartType switch
    {
        ServiceStartType.Boot => "Загрузка",
        ServiceStartType.System => "Система",
        ServiceStartType.Automatic => "Автоматически",
        ServiceStartType.Manual => "Вручную",
        ServiceStartType.Disabled => "Отключена",
        _ => "—"
    };

    public string StateText => IsRunning ? "работает" : "остановлена";

    /// <summary>True when the service already matches the recommendation.</summary>
    public bool IsTuned => Recommended != ServiceStartType.Unknown && StartType == Recommended;
}

/// <summary>
/// Service inventory and tuning. Start types are read straight from
/// HKLM\SYSTEM\CurrentControlSet\Services and changed through sc.exe so the
/// SCM stays in sync.
/// </summary>
public static class ServiceManager
{
    private const string ServicesKey = @"SYSTEM\CurrentControlSet\Services";

    /// <summary>Services that must never be disabled by this tool, whatever the user clicks.</summary>
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "DcomLaunch", "RpcSs", "RpcEptMapper", "LSM", "SamSs", "EventLog", "Power", "PlugPlay",
        "Schedule", "Winmgmt", "gpsvc", "ProfSvc", "CryptSvc", "BFE", "MpsSvc", "WinDefend",
        "SecurityHealthService", "wscsvc", "Dhcp", "Dnscache", "nsi", "NlaSvc", "netprofm",
        "AudioSrv", "AudioEndpointBuilder", "Themes", "ShellHWDetection", "StateRepository",
        "SystemEventsBroker", "TimeBrokerSvc", "UserManager", "TrustedInstaller", "msiserver",
        "WlanSvc", "WwanSvc", "LanmanServer", "LanmanWorkstation", "CoreMessagingRegistrar",
        "SgrmBroker", "DeviceInstall", "DsmSvc", "vmicheartbeat", "StorSvc", "wuauserv",
        "BrokerInfrastructure", "EventSystem", "KeyIso", "NcbService", "SENS", "UsoSvc",
    };

    // ── inventory ─────────────────────────────────────────────────

    public static async Task<List<ServiceItem>> EnumerateAsync(CancellationToken ct = default)
    {
        var running = await RunningServicesAsync(ct).ConfigureAwait(false);
        var recommendations = Recommendations();

        var items = new List<ServiceItem>();

        using var root = Registry.LocalMachine.OpenSubKey(ServicesKey);
        if (root is null) return items;

        foreach (var name in root.GetSubKeyNames())
        {
            ct.ThrowIfCancellationRequested();

            using var key = root.OpenSubKey(name);
            if (key is null) continue;

            // 0x10 = own process, 0x20 = shared process. Everything else is a driver.
            if (key.GetValue("Type") is not int type) continue;
            if ((type & 0x30) == 0) continue;

            var display = key.GetValue("DisplayName")?.ToString() ?? name;
            if (display.StartsWith("@", StringComparison.Ordinal)) display = name;

            var description = key.GetValue("Description")?.ToString() ?? "";
            if (description.StartsWith("@", StringComparison.Ordinal)) description = "";

            var start = key.GetValue("Start") is int s ? (ServiceStartType)s : ServiceStartType.Unknown;

            recommendations.TryGetValue(name, out var rec);

            items.Add(new ServiceItem
            {
                Name = name,
                DisplayName = display,
                Description = description,
                StartType = start,
                IsRunning = running.Contains(name),
                IsProtected = Protected.Contains(name),
                IsRecommendedTarget = rec is not null,
                Recommended = rec?.Target ?? ServiceStartType.Unknown,
                Rationale = rec?.Rationale ?? ""
            });
        }

        return items
            .OrderByDescending(i => i.IsRecommendedTarget)
            .ThenBy(i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static async Task<HashSet<string>> RunningServicesAsync(CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var r = await Shell.RunAsync("sc.exe", "query type= service state= all", 60_000, ct).ConfigureAwait(false);

        string? current = null;
        foreach (var line in r.StdOut.Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("SERVICE_NAME:", StringComparison.OrdinalIgnoreCase))
                current = t[13..].Trim();
            else if (current is not null && t.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
            {
                set.Add(current);
                current = null;
            }
        }

        return set;
    }

    // ── changes ───────────────────────────────────────────────────

    public static async Task<bool> SetStartTypeAsync(ServiceItem item, ServiceStartType target, CancellationToken ct = default)
    {
        if (item.IsProtected && target == ServiceStartType.Disabled)
        {
            Log.Warn($"«{item.DisplayName}» входит в защищённый список — отключение заблокировано.");
            return false;
        }

        var word = target switch
        {
            ServiceStartType.Automatic => "auto",
            ServiceStartType.Manual => "demand",
            ServiceStartType.Disabled => "disabled",
            _ => null
        };
        if (word is null) return false;

        item.IsBusy = true;
        try
        {
            if (target == ServiceStartType.Disabled && item.IsRunning)
            {
                var stop = await Shell.RunAsync("sc.exe", $"stop \"{item.Name}\"", 60_000, ct).ConfigureAwait(false);
                if (stop.Ok) item.IsRunning = false;
                else Log.Trace($"{item.Name}: остановить не удалось, тип запуска всё равно изменю.");
            }

            var r = await Shell.RunAsync("sc.exe", $"config \"{item.Name}\" start= {word}", 30_000, ct).ConfigureAwait(false);
            if (!r.Ok)
            {
                Log.Error($"«{item.DisplayName}»: {r.All.Trim()}");
                return false;
            }

            item.StartType = target;
            Log.Good($"Служба «{item.DisplayName}» → {item.StartTypeText}.");
            return true;
        }
        finally { item.IsBusy = false; }
    }

    /// <summary>Snapshots every start type so the whole set can be rolled back.</summary>
    public static void Snapshot(IEnumerable<ServiceItem> services)
    {
        var payload = services.Select(s => new { s.Name, s.DisplayName, Start = (int)s.StartType }).ToList();
        BackupManager.SaveSnapshot("services", "Типы запуска служб", payload);
    }

    // ── curated recommendations ───────────────────────────────────

    private sealed record Recommendation(ServiceStartType Target, string Rationale);

    private static Dictionary<string, Recommendation> Recommendations() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["DiagTrack"] = new(ServiceStartType.Disabled,
            "Отправка телеметрии в Microsoft. Постоянно пишет на диск и держит сетевое соединение. Отключение ни на что не влияет, кроме отчётов о работе системы."),
        ["dmwappushservice"] = new(ServiceStartType.Disabled,
            "Канал WAP-push для телеметрии. Не нужен на домашнем компьютере."),
        ["diagnosticshub.standardcollector.service"] = new(ServiceStartType.Manual,
            "Сборщик диагностики для профилировщиков Visual Studio. Вне разработки не используется."),
        ["SysMain"] = new(ServiceStartType.Manual,
            "Superfetch. На SSD с 16 ГБ ОЗУ и больше выигрыш нулевой, а фоновое чтение диска заметное. На HDD и на 8 ГБ — лучше оставить автоматически."),
        ["WSearch"] = new(ServiceStartType.Manual,
            "Индексатор поиска. Отключение убирает регулярную нагрузку на диск, но поиск по содержимому файлов и почта Outlook начнут искать медленно."),
        ["DoSvc"] = new(ServiceStartType.Manual,
            "Оптимизация доставки: раздаёт обновления другим компьютерам через ваш канал. Обновления продолжат работать напрямую."),
        ["Spooler"] = new(ServiceStartType.Disabled,
            "Диспетчер печати. Отключайте, только если принтера нет — иначе печать перестанет работать полностью."),
        ["Fax"] = new(ServiceStartType.Disabled, "Факс. Комментарии излишни."),
        ["RemoteRegistry"] = new(ServiceStartType.Disabled,
            "Удалённый доступ к реестру. Классический вектор атаки, дома не нужен."),
        ["RemoteAccess"] = new(ServiceStartType.Disabled,
            "Маршрутизация и удалённый доступ. Нужна только при настройке VPN-сервера на этой машине."),
        ["WMPNetworkSvc"] = new(ServiceStartType.Disabled,
            "Общий доступ к библиотеке Windows Media Player по сети."),
        ["MapsBroker"] = new(ServiceStartType.Disabled,
            "Загрузка офлайн-карт. Не нужна, если вы не пользуетесь приложением «Карты»."),
        ["lfsvc"] = new(ServiceStartType.Disabled,
            "Служба геолокации. Отключение лишает приложения доступа к местоположению."),
        ["RetailDemo"] = new(ServiceStartType.Disabled,
            "Демонстрационный режим для магазинов техники."),
        ["WalletService"] = new(ServiceStartType.Disabled, "Кошелёк Microsoft Pay."),
        ["SEMgrSvc"] = new(ServiceStartType.Disabled, "Платежи и NFC. Нужна только на устройствах с NFC."),
        ["PhoneSvc"] = new(ServiceStartType.Manual, "Телефония. Требуется только приложению «Связь с телефоном»."),
        ["AJRouter"] = new(ServiceStartType.Disabled, "Маршрутизатор AllJoyn для устройств умного дома."),
        ["WpcMonSvc"] = new(ServiceStartType.Disabled, "Родительский контроль."),
        ["SCardSvr"] = new(ServiceStartType.Disabled, "Смарт-карты. Нужна для корпоративных карт доступа."),
        ["ScDeviceEnum"] = new(ServiceStartType.Disabled, "Перечислитель смарт-карт."),
        ["SharedAccess"] = new(ServiceStartType.Manual, "Общий доступ к интернету (ICS). Нужен для раздачи Wi-Fi."),
        ["WerSvc"] = new(ServiceStartType.Manual,
            "Служба отчётов об ошибках. В ручном режиме продолжает работать по требованию."),
        ["PcaSvc"] = new(ServiceStartType.Manual,
            "Помощник по совместимости программ. Полезен редко, а в фоне висит всегда."),
        ["DPS"] = new(ServiceStartType.Manual,
            "Служба политики диагностики. В ручном режиме средство устранения неполадок ещё запустится."),
        ["WdiServiceHost"] = new(ServiceStartType.Manual, "Узел службы диагностики."),
        ["WdiSystemHost"] = new(ServiceStartType.Manual, "Узел системной диагностики."),
        ["TrkWks"] = new(ServiceStartType.Manual, "Отслеживание изменившихся связей ярлыков на NTFS."),
        ["SSDPSRV"] = new(ServiceStartType.Manual,
            "Обнаружение SSDP. Отключение ломает поиск DLNA-устройств и Miracast."),
        ["upnphost"] = new(ServiceStartType.Manual, "Узел универсальных PnP-устройств."),
        ["lmhosts"] = new(ServiceStartType.Manual, "Поддержка NetBIOS через TCP/IP. Наследие."),
        ["iphlpsvc"] = new(ServiceStartType.Manual,
            "IP Helper: туннели IPv6 (Teredo, 6to4). Обычному подключению не нужен."),
        ["XblAuthManager"] = new(ServiceStartType.Manual, "Авторизация Xbox Live. Нужна для Game Pass и игр из Store."),
        ["XblGameSave"] = new(ServiceStartType.Manual, "Облачные сохранения Xbox."),
        ["XboxNetApiSvc"] = new(ServiceStartType.Manual, "Сетевые функции Xbox Live."),
        ["XboxGipSvc"] = new(ServiceStartType.Manual, "Поддержка геймпадов Xbox по проводу."),
        ["WbioSrvc"] = new(ServiceStartType.Manual,
            "Биометрия. Нужна для входа по отпечатку и распознаванию лица — не отключайте, если пользуетесь Windows Hello."),
        ["BthAvctpSvc"] = new(ServiceStartType.Manual, "Bluetooth AVCTP — управление наушниками."),
        ["TabletInputService"] = new(ServiceStartType.Manual, "Экранная клавиатура и рукописный ввод."),
        ["edgeupdate"] = new(ServiceStartType.Manual, "Автообновление Edge. В ручном режиме обновляется при запуске браузера."),
        ["edgeupdatem"] = new(ServiceStartType.Disabled, "Второй планировщик обновлений Edge — дубль предыдущего."),
        ["MicrosoftEdgeElevationService"] = new(ServiceStartType.Manual, "Служба повышения прав Edge."),
        ["gupdate"] = new(ServiceStartType.Manual, "Автообновление Google. Chrome обновится при запуске."),
        ["gupdatem"] = new(ServiceStartType.Disabled, "Второй планировщик обновлений Google."),
        ["GoogleChromeElevationService"] = new(ServiceStartType.Manual, "Служба повышения прав Chrome."),
        ["AdobeARMservice"] = new(ServiceStartType.Manual, "Автообновление Adobe Acrobat/Reader."),
        ["AGSService"] = new(ServiceStartType.Manual, "Adobe Genuine Software — проверка лицензий."),
        ["AGMService"] = new(ServiceStartType.Manual, "Adobe Genuine Monitor."),
        ["Steam Client Service"] = new(ServiceStartType.Manual, "Служба Steam. Запускается сама при старте клиента."),
        ["NvTelemetryContainer"] = new(ServiceStartType.Disabled, "Телеметрия NVIDIA. На игры не влияет."),
        ["NVDisplay.ContainerLocalSystem"] = new(ServiceStartType.Automatic,
            "Контейнер драйвера NVIDIA — нужен для панели управления и оверлея. Оставьте как есть."),
        ["CDPSvc"] = new(ServiceStartType.Manual, "Connected Devices Platform — «Продолжить на этом устройстве»."),
        ["OneSyncSvc"] = new(ServiceStartType.Manual, "Синхронизация почты, календаря и контактов приложений Windows."),
        ["MessagingService"] = new(ServiceStartType.Manual, "Служба SMS для устройств с модемом."),
        ["PimIndexMaintenanceSvc"] = new(ServiceStartType.Manual, "Индексация контактов приложения «Люди»."),
        ["autotimesvc"] = new(ServiceStartType.Disabled, "Синхронизация времени по сотовой сети."),
        ["icssvc"] = new(ServiceStartType.Manual, "Мобильный хот-спот."),
        ["SensorService"] = new(ServiceStartType.Manual, "Служба датчиков — акселерометр, освещённость."),
        ["SensrSvc"] = new(ServiceStartType.Manual, "Наблюдение за датчиками."),
        ["SensorDataService"] = new(ServiceStartType.Manual, "Данные датчиков."),
        ["WpnService"] = new(ServiceStartType.Manual,
            "Push-уведомления Windows. Отключение убирает уведомления приложений Store."),
        ["Wecsvc"] = new(ServiceStartType.Manual, "Сборщик событий Windows — корпоративная функция."),
        ["WFDSConMgrSvc"] = new(ServiceStartType.Manual, "Wi-Fi Direct."),
        ["FrameServer"] = new(ServiceStartType.Manual, "Сервер кадров камеры Windows."),
        ["QWAVE"] = new(ServiceStartType.Manual, "QoS для потокового мультимедиа."),
        ["seclogon"] = new(ServiceStartType.Manual, "Запуск от имени другого пользователя."),
        ["stisvc"] = new(ServiceStartType.Manual, "Служба загрузки изображений со сканеров и камер."),
    };
}
