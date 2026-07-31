using System.Collections.Generic;
using System.IO;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;
using Microsoft.Win32;

namespace AxelCleaner.Core.Tuning;

public sealed record RegistrySetting(
    string Hive,
    string Key,
    string Name,
    RegistryValueKind Kind,
    object Applied,
    object? Default = null)
{
    public RegistryKey Root => Hive switch
    {
        "HKLM" => Registry.LocalMachine,
        "HKCU" => Registry.CurrentUser,
        "HKU" => Registry.Users,
        _ => Registry.CurrentUser
    };

    public string FullKey => (Hive == "HKLM" ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER") + "\\" + Key;
}

public sealed class Tweak : ObservableObject
{
    public required string Id { get; init; }
    public required string Category { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string Consequence { get; init; }
    public string Icon { get; init; } = "";

    /// <summary>Marks tweaks whose measurable effect is real rather than cosmetic.</summary>
    public bool IsPerformance { get; init; }

    public IReadOnlyList<RegistrySetting> Settings { get; init; } = Array.Empty<RegistrySetting>();

    public Func<CancellationToken, Task>? ApplyAction { get; init; }
    public Func<CancellationToken, Task>? RevertAction { get; init; }
    public Func<bool>? Probe { get; init; }

    private bool _isApplied;
    public bool IsApplied { get => _isApplied; set => Set(ref _isApplied, value); }

    private bool _busy;
    public bool IsBusy { get => _busy; set => Set(ref _busy, value); }

    public void Refresh()
    {
        if (Probe is not null) { IsApplied = SafeProbe(); return; }
        if (Settings.Count == 0) { IsApplied = false; return; }

        IsApplied = Settings.All(s =>
        {
            try
            {
                using var key = s.Root.OpenSubKey(s.Key);
                var current = key?.GetValue(s.Name);
                return current is not null && current.ToString() == s.Applied.ToString();
            }
            catch { return false; }
        });
    }

    private bool SafeProbe()
    {
        try { return Probe!(); } catch { return false; }
    }
}

/// <summary>
/// Privacy and performance switches. Every one of them writes a .reg backup of the
/// touched keys before the first change in a session.
/// </summary>
public static class TweakCatalog
{
    public const string CatTelemetry = "Телеметрия и приватность";
    public const string CatBackground = "Фоновая активность";
    public const string CatPerformance = "Производительность";
    public const string CatInterface = "Интерфейс";

    public static List<Tweak> Build()
    {
        var list = new List<Tweak>
        {
            // ── telemetry ─────────────────────────────────────────
            new()
            {
                Id = "telemetry-off", Category = CatTelemetry, Icon = "",
                Name = "Минимальная телеметрия",
                Description = "Уровень сбора диагностических данных выставляется в «Безопасность» — минимум, который вообще допускает Windows.",
                Consequence = "Microsoft перестанет получать данные об использовании. Обновления безопасности продолжат приходить.",
                IsPerformance = true,
                Settings = new[]
                {
                    new RegistrySetting("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "DoNotShowFeedbackNotifications", RegistryValueKind.DWord, 1),
                }
            },
            new()
            {
                Id = "advertising-id", Category = CatTelemetry, Icon = "",
                Name = "Отключить рекламный идентификатор",
                Description = "Приложения перестанут получать сквозной ID для таргетирования рекламы.",
                Consequence = "Реклама в приложениях станет менее релевантной. Больше ничего.",
                Settings = new[]
                {
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo", "DisabledByGroupPolicy", RegistryValueKind.DWord, 1),
                }
            },
            new()
            {
                Id = "suggestions-off", Category = CatTelemetry, Icon = "",
                Name = "Убрать рекомендации и «предложенные» приложения",
                Description = "Windows перестанет подсовывать приложения в меню «Пуск», на экран блокировки и в уведомления, а также тихо доустанавливать промо-приложения.",
                Consequence = "Ничего полезного не пропадёт.",
                IsPerformance = true,
                Settings = new[]
                {
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SilentInstalledAppsEnabled", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SystemPaneSuggestionsEnabled", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "PreInstalledAppsEnabled", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "OemPreInstalledAppsEnabled", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SoftLandingEnabled", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "RotatingLockScreenOverlayEnabled", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338389Enabled", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353698Enabled", RegistryValueKind.DWord, 0),
                }
            },
            new()
            {
                Id = "web-search-off", Category = CatTelemetry, Icon = "",
                Name = "Убрать поиск в интернете из меню «Пуск»",
                Description = "Поле поиска перестанет отправлять каждое нажатие клавиши в Bing и станет заметно быстрее открываться.",
                Consequence = "Поиск будет искать только по компьютеру.",
                IsPerformance = true,
                Settings = new[]
                {
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "CortanaConsent", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "DisableWebSearch", RegistryValueKind.DWord, 1),
                    new RegistrySetting("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "ConnectedSearchUseWeb", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\Windows Search", "AllowCortana", RegistryValueKind.DWord, 0),
                }
            },

            // ── background ────────────────────────────────────────
            new()
            {
                Id = "background-apps", Category = CatBackground, Icon = "",
                Name = "Запретить приложениям работать в фоне",
                Description = "Приложения из Store перестанут запускаться сами и держать процессы после закрытия. Одна из немногих настроек с заметным влиянием на расход батареи и на количество процессов в диспетчере задач.",
                Consequence = "Уведомления и живые плитки таких приложений работать не будут.",
                IsPerformance = true,
                Settings = new[]
                {
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", RegistryValueKind.DWord, 1),
                    new RegistrySetting("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy", "LetAppsRunInBackground", RegistryValueKind.DWord, 2),
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Search", "BackgroundAppGlobalToggle", RegistryValueKind.DWord, 0),
                }
            },
            new()
            {
                Id = "delivery-p2p", Category = CatBackground, Icon = "",
                Name = "Запретить раздачу обновлений другим ПК",
                Description = "Оптимизация доставки перестанет использовать ваш канал, чтобы раздавать обновления соседям по сети и в интернете.",
                Consequence = "Обновления будут загружаться напрямую от Microsoft.",
                IsPerformance = true,
                Settings = new[]
                {
                    new RegistrySetting("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", RegistryValueKind.DWord, 0),
                }
            },
            new()
            {
                Id = "game-dvr", Category = CatBackground, Icon = "",
                Name = "Отключить фоновую запись Game DVR",
                Description = "Игровая панель постоянно пишет последние минуты игры в буфер. Отключение возвращает несколько процентов FPS и убирает микрофризы.",
                Consequence = "Перестанет работать «Записать последние 30 секунд» в Xbox Game Bar.",
                IsPerformance = true,
                Settings = new[]
                {
                    new RegistrySetting("HKCU", @"System\GameConfigStore", "GameDVR_Enabled", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKCU", @"System\GameConfigStore", "GameDVR_FSEBehaviorMode", RegistryValueKind.DWord, 2),
                    new RegistrySetting("HKLM", @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", RegistryValueKind.DWord, 0),
                }
            },
            new()
            {
                Id = "widgets-off", Category = CatBackground, Icon = "",
                Name = "Отключить виджеты и «Новости и интересы»",
                Description = "Панель виджетов держит собственный процесс WebView2, который тянет контент даже когда панель закрыта.",
                Consequence = "Кнопка виджетов на панели задач перестанет работать.",
                IsPerformance = true,
                Settings = new[]
                {
                    new RegistrySetting("HKLM", @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", RegistryValueKind.DWord, 0),
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa", RegistryValueKind.DWord, 0),
                }
            },

            // ── performance ───────────────────────────────────────
            new()
            {
                Id = "hibernation-off", Category = CatPerformance, Icon = "",
                Name = "Отключить гибернацию",
                Description = "Удаляет hiberfil.sys — файл размером примерно с объём оперативной памяти. На машине с 32 ГБ это 25–32 ГБ на системном диске.",
                Consequence = "Пропадут режим гибернации и быстрый запуск. Обычный сон продолжит работать.",
                IsPerformance = true,
                Probe = () => !File.Exists(Path.Combine(Paths.SystemDrive, "hiberfil.sys")),
                ApplyAction = async ct => await Shell.RunAsync("powercfg.exe", "/hibernate off", 60_000, ct).ConfigureAwait(false),
                RevertAction = async ct => await Shell.RunAsync("powercfg.exe", "/hibernate on", 60_000, ct).ConfigureAwait(false),
            },
            new()
            {
                Id = "ntfs-lastaccess", Category = CatPerformance, Icon = "",
                Name = "Не обновлять время последнего доступа NTFS",
                Description = "Каждое чтение файла перестанет вызывать запись в файловую таблицу. Заметно на каталогах с тысячами мелких файлов — сборках, node_modules, игровых ассетах.",
                Consequence = "Атрибут «дата доступа» у файлов перестанет обновляться. Программы резервного копирования им почти никогда не пользуются.",
                IsPerformance = true,
                Settings = new[]
                {
                    // 0x80000001 = "user managed, disabled"; 0x80000002 is the Windows default.
                    new RegistrySetting("HKLM", @"SYSTEM\CurrentControlSet\Control\FileSystem", "NtfsDisableLastAccessUpdate",
                        RegistryValueKind.DWord, unchecked((int)0x80000001), unchecked((int)0x80000002)),
                }
            },
            new()
            {
                Id = "foreground-boost", Category = CatPerformance, Icon = "",
                Name = "Приоритет активному окну",
                Description = "Планировщик получает более короткий квант и втрое больший приоритет переднего плана. Помогает, когда в фоне идёт компиляция или распаковка, а вы работаете в другом окне.",
                Consequence = "Фоновые задачи будут выполняться чуть медленнее. Обратимо одной кнопкой.",
                IsPerformance = true,
                Settings = new[]
                {
                    new RegistrySetting("HKLM", @"SYSTEM\CurrentControlSet\Control\PriorityControl", "Win32PrioritySeparation", RegistryValueKind.DWord, 0x26, 0x02),
                }
            },
            new()
            {
                Id = "startup-delay-off", Category = CatPerformance, Icon = "",
                Name = "Убрать задержку автозагрузки",
                Description = "Windows искусственно откладывает запуск программ автозагрузки примерно на 10 секунд после входа. Снятие задержки ускоряет готовность рабочего стола.",
                Consequence = "Приложения автозагрузки стартуют сразу — рабочий стол на пару секунд будет занят сильнее.",
                IsPerformance = true,
                Settings = new[]
                {
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize", "StartupDelayInMSec", RegistryValueKind.DWord, 0),
                }
            },

            // ── interface ─────────────────────────────────────────
            new()
            {
                Id = "menu-delay", Category = CatInterface, Icon = "",
                Name = "Мгновенные меню и всплывающие подсказки",
                Description = "Задержка раскрытия меню снижается с 400 мс до нуля. Самая дешёвая прибавка к ощущению скорости системы.",
                Consequence = "Меню будут раскрываться сразу под курсором. Требуется перезаход в систему.",
                Settings = new[]
                {
                    new RegistrySetting("HKCU", @"Control Panel\Desktop", "MenuShowDelay", RegistryValueKind.String, "0", "400"),
                    new RegistrySetting("HKCU", @"Control Panel\Mouse", "MouseHoverTime", RegistryValueKind.String, "8", "400"),
                }
            },
            new()
            {
                Id = "transparency-off", Category = CatInterface, Icon = "",
                Name = "Отключить прозрачность интерфейса",
                Description = "Эффекты акрила и слюды считаются графическим процессором постоянно. На встроенной графике и ноутбуках это заметная экономия.",
                Consequence = "Панель задач и меню станут непрозрачными.",
                Settings = new[]
                {
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", RegistryValueKind.DWord, 0, 1),
                }
            },
            new()
            {
                Id = "recent-files-off", Category = CatInterface, Icon = "",
                Name = "Не показывать недавние файлы в проводнике",
                Description = "Проводник перестанет вести список последних файлов и папок быстрого доступа.",
                Consequence = "«Быстрый доступ» станет пустым.",
                Settings = new[]
                {
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_TrackDocs", RegistryValueKind.DWord, 0, 1),
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer", "ShowRecent", RegistryValueKind.DWord, 0, 1),
                    new RegistrySetting("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer", "ShowFrequent", RegistryValueKind.DWord, 0, 1),
                }
            },
        };

        foreach (var t in list) t.Refresh();
        return list;
    }

    // ── apply / revert ────────────────────────────────────────────

    private static readonly HashSet<string> BackedUpKeys = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<bool> SetAsync(Tweak tweak, bool apply, CancellationToken ct = default)
    {
        tweak.IsBusy = true;
        try
        {
            await BackupTouchedKeysAsync(tweak, ct).ConfigureAwait(false);

            foreach (var s in tweak.Settings)
            {
                try
                {
                    if (apply)
                    {
                        using var key = s.Root.CreateSubKey(s.Key, writable: true);
                        key?.SetValue(s.Name, s.Applied, s.Kind);
                    }
                    else
                    {
                        using var key = s.Root.OpenSubKey(s.Key, writable: true);
                        if (key is null) continue;
                        if (s.Default is null) key.DeleteValue(s.Name, throwOnMissingValue: false);
                        else key.SetValue(s.Name, s.Default, s.Kind);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"{tweak.Name}: {s.Hive}\\{s.Key}\\{s.Name} — {ex.Message}");
                }
            }

            var action = apply ? tweak.ApplyAction : tweak.RevertAction;
            if (action is not null) await action(ct).ConfigureAwait(false);

            tweak.Refresh();
            Log.Good($"{tweak.Name}: {(apply ? "включено" : "возвращено к исходному")}.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"{tweak.Name}: {ex.Message}");
            return false;
        }
        finally { tweak.IsBusy = false; }
    }

    private static async Task BackupTouchedKeysAsync(Tweak tweak, CancellationToken ct)
    {
        foreach (var key in tweak.Settings.Select(s => s.FullKey).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!BackedUpKeys.Add(key)) continue;
            await BackupManager.ExportRegistryAsync(key, "tweak-" + tweak.Id, ct).ConfigureAwait(false);
        }
    }
}
