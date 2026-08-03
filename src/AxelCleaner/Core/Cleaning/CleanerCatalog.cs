using System.Diagnostics;
using System.IO;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;
using Microsoft.Win32;

namespace AxelCleaner.Core.Cleaning;

/// <summary>
/// The complete catalogue of cleanable targets. Ordering inside a group is
/// roughly "most reclaimed space first".
/// </summary>
public static class CleanerCatalog
{
    public const string GroupWindows = "Windows";
    public const string GroupLogs = "Логи и отчёты";
    public const string GroupUpdates = "Обновления и установщики";
    public const string GroupGraphics = "Графика и шейдеры";
    public const string GroupBrowsers = "Браузеры";
    public const string GroupApps = "Приложения";
    public const string GroupDev = "Разработка";
    public const string GroupPrivacy = "Следы работы";

    public static List<CleanTarget> Build()
    {
        RegisterDiscoveredRoots();

        var l = Paths.LocalAppData;
        var r = Paths.RoamingAppData;
        var w = Paths.WinDir;
        var pd = Paths.ProgramData;
        var sys = Paths.SystemDrive;

        var list = new List<CleanTarget>
        {
            // ══════════════ Windows ══════════════════════════════
            new()
            {
                Id = "user-temp", Group = GroupWindows, Icon = "\uE74D",
                Name = "Временные файлы пользователя",
                Description = @"%TEMP% — свалка установщиков, распаковщиков и приложений.",
                Consequence = "Ничего. Файлы старше суток уже никому не нужны.",
                Risk = RiskLevel.Safe,
                Rules = () => new[]
                {
                    new PathRule { Root = Paths.UserTemp, MinAgeDays = 1 }
                }
            },
            new()
            {
                Id = "windows-temp", Group = GroupWindows, Icon = "\uE74D",
                Name = "Временные файлы Windows",
                Description = @"C:\Windows\Temp — то же самое, но на уровне системы.",
                Consequence = "Ничего. Занятые файлы будут пропущены.",
                Risk = RiskLevel.Safe,
                Rules = () => new[]
                {
                    new PathRule { Root = Path.Combine(w, "Temp"), MinAgeDays = 1 }
                }
            },
            new()
            {
                Id = "recycle-bin", Group = GroupWindows, Icon = "\uE74D",
                Name = "Корзина",
                Description = "Окончательное удаление всего, что лежит в корзине на всех дисках.",
                Consequence = "Файлы из корзины восстановить будет нельзя.",
                Risk = RiskLevel.Moderate,
                EnabledByDefault = false,
                CustomEstimate = _ => Task.FromResult(RecycleBinSize()),
                CustomClean = _ =>
                {
                    var before = RecycleBinSize();
                    Native.SHEmptyRecycleBin(IntPtr.Zero, null,
                        Native.SHERB_NOCONFIRMATION | Native.SHERB_NOPROGRESSUI | Native.SHERB_NOSOUND);
                    return Task.FromResult(before);
                }
            },
            new()
            {
                Id = "thumbnail-cache", Group = GroupWindows, Icon = "\uEB9F",
                Name = "Кэш эскизов и значков",
                Description = "thumbcache_*.db и iconcache_*.db. Разрастаются до сотен мегабайт и часто ломают отрисовку значков.",
                Consequence = "Проводник заново отрисует эскизы — первое открытие папки чуть медленнее.",
                Risk = RiskLevel.Safe,
                CustomEstimate = _ => Task.FromResult(DirSize(Path.Combine(l, "Microsoft", "Windows", "Explorer"))),
                CustomClean = ct => ClearThumbnailCacheAsync(ct)
            },
            new()
            {
                Id = "windows-error-reports", Group = GroupWindows, Icon = "\uE7BA",
                Name = "Отчёты об ошибках (WER)",
                Description = "Дампы упавших приложений: ReportQueue, ReportArchive, LiveKernelReports.",
                Consequence = "Ничего, если вы не отлаживаете падения прямо сейчас.",
                Risk = RiskLevel.Safe,
                Rules = () => new[]
                {
                    new PathRule { Root = Path.Combine(l, "Microsoft", "Windows", "WER") },
                    new PathRule { Root = Path.Combine(pd, "Microsoft", "Windows", "WER") },
                    new PathRule { Root = Path.Combine(w, "LiveKernelReports") },
                    new PathRule { Root = Path.Combine(w, "Minidump") },
                }
            },
            new()
            {
                Id = "memory-dumps", Group = GroupWindows, Icon = "\uE7BA",
                Name = "Дампы памяти после BSOD",
                Description = @"MEMORY.DMP — полный слепок оперативной памяти, часто размером с всю установленную RAM.",
                Consequence = "Пропадёт возможность разобрать причину прошлого синего экрана.",
                Risk = RiskLevel.Moderate,
                Rules = () => new[]
                {
                    new PathRule { Root = w, Pattern = "MEMORY.DMP", Recursive = false, PruneEmptyDirectories = false }
                }
            },
            new()
            {
                Id = "font-cache", Group = GroupWindows, Icon = "\uE8D2",
                Name = "Кэш шрифтов",
                Description = "Перестроение кэша FontCache — лечит «квадратики» вместо букв и тормоза при открытии диалогов.",
                Consequence = "Первый запуск приложений после перезагрузки чуть медленнее.",
                Risk = RiskLevel.Moderate,
                EnabledByDefault = false,
                CustomEstimate = _ => Task.FromResult(
                    DirSize(Path.Combine(w, "ServiceProfiles", "LocalService", "AppData", "Local", "FontCache"))),
                CustomClean = ct => ClearFontCacheAsync(ct)
            },
            new()
            {
                Id = "prefetch", Group = GroupWindows, Icon = "\uE81C",
                Name = "Prefetch",
                Description = "Данные предзагрузки приложений. Чистить их — популярный совет, который делает хуже.",
                Consequence = "Запуск программ временно замедлится, пока Windows не соберёт статистику заново. Оставьте включённым только для диагностики.",
                Risk = RiskLevel.Aggressive,
                EnabledByDefault = false,
                Rules = () => new[]
                {
                    new PathRule { Root = Path.Combine(w, "Prefetch"), Pattern = "*.pf", Recursive = false }
                }
            },
            new()
            {
                Id = "dns-cache", Group = GroupWindows, Icon = "\uE968",
                Name = "DNS-кэш",
                Description = "Сброс кэша распознавателя имён. Лечит «сайт не открывается, а у всех работает».",
                Consequence = "Первое обращение к каждому домену чуть дольше.",
                Risk = RiskLevel.Safe,
                CustomClean = _ =>
                {
                    Native.DnsFlushResolverCache();
                    Log.Info("DNS-кэш сброшен.");
                    return Task.FromResult(0L);
                }
            },
            new()
            {
                Id = "clipboard-history", Group = GroupWindows, Icon = "\uE8C8",
                Name = "История буфера обмена",
                Description = "Очистка облачного и локального журнала буфера обмена.",
                Consequence = "История Win+V станет пустой.",
                Risk = RiskLevel.Safe,
                EnabledByDefault = false,
                CustomClean = async ct =>
                {
                    await Shell.RunAsync("cmd.exe", "/c echo off | clip", 10_000, ct).ConfigureAwait(false);
                    await Shell.PowerShellAsync("Clear-Clipboard -ErrorAction SilentlyContinue", 15_000, ct).ConfigureAwait(false);
                    return 0L;
                }
            },

            // ══════════════ Логи ═════════════════════════════════
            new()
            {
                Id = "cbs-logs", Group = GroupLogs, Icon = "\uE9D9",
                Name = "Логи обслуживания образа (CBS/DISM)",
                Description = @"C:\Windows\Logs — CBS.log и спутники легко разрастаются до гигабайта.",
                Consequence = "Ничего. Логи пишутся заново по мере надобности.",
                Risk = RiskLevel.Safe,
                Rules = () => new[]
                {
                    new PathRule { Root = Path.Combine(w, "Logs"), Keep = new[] { "CBS.log" } },
                    new PathRule { Root = Path.Combine(w, "System32", "LogFiles") },
                    new PathRule { Root = Path.Combine(w, "Panther"), MinAgeDays = 7 },
                    new PathRule { Root = Path.Combine(w, "inf"), Pattern = "setupapi.*.log", Recursive = false },
                }
            },
            new()
            {
                Id = "event-logs", Group = GroupLogs, Icon = "\uE9D9",
                Name = "Журналы событий Windows",
                Description = "Очистка всех каналов журнала событий через wevtutil.",
                Consequence = "Пропадёт история системных событий — диагностировать прошлые сбои будет нечем.",
                Risk = RiskLevel.Aggressive,
                EnabledByDefault = false,
                CustomEstimate = _ => Task.FromResult(DirSize(Path.Combine(w, "System32", "winevt", "Logs"))),
                CustomClean = ct => ClearEventLogsAsync(ct)
            },
            new()
            {
                Id = "sleep-study", Group = GroupLogs, Icon = "\uE9D9",
                Name = "Отчёты энергопотребления",
                Description = "SleepStudy, отчёты о батарее и трассировки энергопрофиля.",
                Consequence = "Ничего.",
                Risk = RiskLevel.Safe,
                Rules = () => new[]
                {
                    new PathRule { Root = Path.Combine(w, "System32", "SleepStudy") },
                    new PathRule { Root = Path.Combine(l, "Microsoft", "Windows", "PowerEfficiencyDiagnostics") },
                }
            },

            // ══════════════ Обновления ═══════════════════════════
            new()
            {
                Id = "update-cache", Group = GroupUpdates, Icon = "\uE895",
                Name = "Кэш Центра обновления",
                Description = @"SoftwareDistribution\Download — уже установленные пакеты обновлений, которые никто не удаляет.",
                Consequence = "Повторная установка того же обновления потребует новой загрузки.",
                Risk = RiskLevel.Moderate,
                CustomEstimate = _ => Task.FromResult(DirSize(Path.Combine(w, "SoftwareDistribution", "Download"))),
                CustomClean = ct => ClearUpdateCacheAsync(ct)
            },
            new()
            {
                Id = "delivery-optimization", Group = GroupUpdates, Icon = "\uE895",
                Name = "Кэш оптимизации доставки",
                Description = "Куски обновлений, которые ваш компьютер хранит, чтобы раздавать их другим.",
                Consequence = "Ничего.",
                Risk = RiskLevel.Safe,
                CustomEstimate = _ => Task.FromResult(
                    DirSize(Path.Combine(w, "SoftwareDistribution", "DeliveryOptimization")) +
                    DirSize(Path.Combine(pd, "Microsoft", "Network", "Downloader"))),
                CustomClean = ct => ClearDeliveryOptimizationAsync(ct)
            },
            new()
            {
                Id = "component-store", Group = GroupUpdates, Icon = "\uE895",
                Name = "Сжатие хранилища компонентов (WinSxS)",
                Description = "DISM /StartComponentCleanup /ResetBase — удаляет заменённые версии компонентов. Самая крупная разовая экономия на системном диске: обычно 3–10 ГБ.",
                Consequence = "Установленные обновления станет нельзя удалить. Операция идёт 5–20 минут.",
                Risk = RiskLevel.Aggressive,
                EnabledByDefault = false,
                NeedsRestorePoint = true,
                CustomClean = ct => ComponentCleanupAsync(ct)
            },
            new()
            {
                Id = "windows-old", Group = GroupUpdates, Icon = "\uE8B7",
                Name = "Предыдущая установка Windows",
                Description = @"Windows.old, $WINDOWS.~BT, $WINDOWS.~WS — остатки обновления версии, обычно 15–30 ГБ.",
                Consequence = "Откат к предыдущей сборке Windows станет невозможен.",
                Risk = RiskLevel.Aggressive,
                EnabledByDefault = false,
                NeedsRestorePoint = true,
                Rules = () => new[]
                {
                    new PathRule { Root = Path.Combine(sys, "Windows.old") },
                    new PathRule { Root = Path.Combine(sys, "$WINDOWS.~BT") },
                    new PathRule { Root = Path.Combine(sys, "$WINDOWS.~WS") },
                    new PathRule { Root = Path.Combine(sys, "$SysReset") },
                }
            },
            new()
            {
                Id = "installer-leftovers", Group = GroupUpdates, Icon = "\uE8B7",
                Name = "Остатки установщиков",
                Description = "Downloaded Program Files, распакованные драйверы и брошенные каталоги установки.",
                Consequence = "Ничего.",
                Risk = RiskLevel.Safe,
                Rules = () => new[]
                {
                    new PathRule { Root = Path.Combine(w, "Downloaded Program Files") },
                    new PathRule { Root = Path.Combine(l, "Temp"), MinAgeDays = 3 },
                    // ProgramData\Package Cache is deliberately left alone: Visual Studio
                    // and the VC++ redistributables need it to repair and uninstall.
                }
            },

            // ══════════════ Графика ══════════════════════════════
            new()
            {
                Id = "shader-cache", Group = GroupGraphics, Icon = "\uE7F4",
                Name = "Кэш шейдеров DirectX и драйверов",
                Description = "D3DSCache, NVIDIA DXCache/GLCache, AMD и Intel. Повреждённый кэш шейдеров — частая причина фризов и артефактов в играх.",
                Consequence = "Первые минуты в игре возможны подгрузки, пока шейдеры компилируются заново.",
                Risk = RiskLevel.Safe,
                Rules = () => new[]
                {
                    new PathRule { Root = Path.Combine(l, "D3DSCache") },
                    new PathRule { Root = Path.Combine(l, "NVIDIA", "DXCache") },
                    new PathRule { Root = Path.Combine(l, "NVIDIA", "GLCache") },
                    new PathRule { Root = Path.Combine(l, "NVIDIA", "PerDriverVersion", "DXCache") },
                    new PathRule { Root = Path.Combine(r, "NVIDIA", "ComputeCache") },
                    new PathRule { Root = Path.Combine(l, "AMD", "DxCache") },
                    new PathRule { Root = Path.Combine(l, "AMD", "GLCache") },
                    new PathRule { Root = Path.Combine(l, "AMD", "VkCache") },
                    new PathRule { Root = Path.Combine(l, "Intel", "ShaderCache") },
                }
            },
            new()
            {
                Id = "game-shader-cache", Group = GroupGraphics, Icon = "\uE7FC",
                Name = "Кэш шейдеров игровых платформ",
                Description = "Steam shadercache, Epic Games DerivedDataCache, Battle.net и Origin.",
                Consequence = "Первый запуск игры дольше на несколько минут.",
                Risk = RiskLevel.Moderate,
                EnabledByDefault = false,
                Rules = () => GameCacheRules()
            },

            // ══════════════ Браузеры ═════════════════════════════
            new()
            {
                Id = "browser-cache", Group = GroupBrowsers, Icon = "\uE774",
                Name = "Кэш браузеров",
                Description = "Chrome, Edge, Brave, Opera, Vivaldi, Yandex, Firefox и производные — все профили сразу.",
                Consequence = "Сайты откроются чуть медленнее в первый раз. Пароли, вкладки и закладки не трогаются.",
                Risk = RiskLevel.Safe,
                Rules = () => BrowserProfiles.ChromiumCacheRules().Concat(BrowserProfiles.GeckoCacheRules())
            },
            new()
            {
                Id = "browser-history", Group = GroupBrowsers, Icon = "\uE81C",
                Name = "История посещений",
                Description = "Журнал, часто посещаемые сайты, автодополнение адресной строки.",
                Consequence = "Адресная строка перестанет подсказывать сайты, история пропадёт.",
                Risk = RiskLevel.Aggressive,
                EnabledByDefault = false,
                Rules = () => BrowserProfiles.ChromiumHistoryRules().Concat(BrowserProfiles.GeckoHistoryRules())
            },
            new()
            {
                Id = "browser-cookies", Group = GroupBrowsers, Icon = "\uE72E",
                Name = "Cookie и хранилище сайтов",
                Description = "Cookie, Local Storage, IndexedDB, сессии.",
                Consequence = "Вы выйдете из всех аккаунтов во всех браузерах. Пароли останутся, но входить придётся заново.",
                Risk = RiskLevel.Aggressive,
                EnabledByDefault = false,
                Rules = () => BrowserProfiles.ChromiumCookieRules()
            },

            // ══════════════ Приложения ═══════════════════════════
            new()
            {
                Id = "app-cache", Group = GroupApps, Icon = "\uECAA",
                Name = "Кэш популярных приложений",
                Description = "Discord, Spotify, Telegram, Teams, Slack, Zoom, Steam, Epic, Adobe, Office — кэши и временные данные.",
                Consequence = "Приложения заново подгрузят аватарки и превью.",
                Risk = RiskLevel.Safe,
                Rules = () => AppCacheRules()
            },
            new()
            {
                Id = "store-cache", Group = GroupApps, Icon = "\uE8A1",
                Name = "Кэш Microsoft Store и UWP",
                Description = "INetCache пакетов, кэш доставки приложений Store.",
                Consequence = "Ничего.",
                Risk = RiskLevel.Safe,
                Rules = () => new[]
                {
                    new PathRule { Root = Path.Combine(l, "Packages", "Microsoft.Windows.Search_cw5n1h2txyewy", "LocalState", "AppIconCache") },
                    new PathRule { Root = Path.Combine(l, "Microsoft", "Windows", "INetCache") },
                    new PathRule { Root = Path.Combine(l, "Microsoft", "Windows", "WebCache"), MinAgeDays = 1 },
                    new PathRule { Root = Path.Combine(l, "Microsoft", "Windows", "Caches") },
                }
            },
            new()
            {
                Id = "crash-dumps", Group = GroupApps, Icon = "\uE7BA",
                Name = "Дампы и логи приложений",
                Description = "CrashDumps, Crashpad и папки логов сторонних программ.",
                Consequence = "Ничего.",
                Risk = RiskLevel.Safe,
                Rules = () => new[]
                {
                    new PathRule { Root = Path.Combine(l, "CrashDumps") },
                    new PathRule { Root = Path.Combine(l, "Crashpad") },
                    new PathRule { Root = Path.Combine(l, "Diagnostics") },
                    new PathRule { Root = Path.Combine(l, "ElevatedDiagnostics") },
                }
            },

            // ══════════════ Разработка ═══════════════════════════
            new()
            {
                Id = "dev-caches", Group = GroupDev, Icon = "\uE943",
                Name = "Кэши пакетных менеджеров",
                Description = "npm, yarn, pnpm, pip, NuGet, Gradle, Maven, Go, Cargo. На машине разработчика это десятки гигабайт.",
                Consequence = "Следующая установка зависимостей пойдёт из сети, а не из кэша.",
                Risk = RiskLevel.Moderate,
                EnabledByDefault = false,
                Rules = () => DevCacheRules()
            },
            new()
            {
                Id = "ide-caches", Group = GroupDev, Icon = "\uE943",
                Name = "Кэши IDE и сборки",
                Description = "Visual Studio, VS Code, JetBrains, Unity — индексы, теневые копии и временные сборки.",
                Consequence = "IDE переиндексирует проекты при следующем открытии.",
                Risk = RiskLevel.Moderate,
                EnabledByDefault = false,
                Rules = () => IdeCacheRules()
            },

            // ══════════════ Следы ════════════════════════════════
            new()
            {
                Id = "recent-items", Group = GroupPrivacy, Icon = "\uE81C",
                Name = "Недавние документы и списки переходов",
                Description = "Recent, AutomaticDestinations, CustomDestinations.",
                Consequence = "Пропадут списки последних файлов в проводнике и на панели задач.",
                Risk = RiskLevel.Moderate,
                EnabledByDefault = false,
                Rules = () => new[]
                {
                    new PathRule { Root = Path.Combine(r, "Microsoft", "Windows", "Recent") },
                }
            },
            new()
            {
                Id = "run-mru", Group = GroupPrivacy, Icon = "\uE81C",
                Name = "История диалога «Выполнить» и поиска",
                Description = "RunMRU, TypedPaths, WordWheelQuery и история поиска проводника.",
                Consequence = "Пропадут подсказки в Win+R и в поле поиска проводника.",
                Risk = RiskLevel.Moderate,
                EnabledByDefault = false,
                CustomClean = ClearMruKeysAsync
            },
        };

        foreach (var t in list) t.IsSelected = t.EnabledByDefault;
        return list;
    }

    // ══════════════ helpers ═══════════════════════════════════════

    private static void RegisterDiscoveredRoots()
    {
        // Steam and Epic live outside the profile; open just their cache folders.
        foreach (var steam in new[]
                 {
                     ReadReg(@"HKEY_CURRENT_USER\SOFTWARE\Valve\Steam", "SteamPath"),
                     ReadReg(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                 })
        {
            if (string.IsNullOrWhiteSpace(steam)) continue;
            var path = steam.Replace('/', '\\');
            PathGuard.RegisterRoot(Path.Combine(path, "steamapps", "shadercache"));
            PathGuard.RegisterRoot(Path.Combine(path, "appcache"));
            PathGuard.RegisterRoot(Path.Combine(path, "logs"));
        }
    }

    private static string? ReadReg(string key, string value)
    {
        try { return Registry.GetValue(key, value, null) as string; }
        catch { return null; }
    }

    private static IEnumerable<PathRule> GameCacheRules()
    {
        var l = Paths.LocalAppData;
        var candidates = new List<string>
        {
            Path.Combine(l, "EpicGamesLauncher", "Saved", "webcache"),
            Path.Combine(l, "EpicGamesLauncher", "Saved", "Logs"),
            Path.Combine(l, "Battle.net", "Cache"),
            Path.Combine(l, "Riot Games", "Riot Client", "Data"),
            Path.Combine(Paths.ProgramData, "Battle.net", "Agent", "data"),
        };

        foreach (var steam in new[]
                 {
                     ReadReg(@"HKEY_CURRENT_USER\SOFTWARE\Valve\Steam", "SteamPath"),
                     ReadReg(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
                 })
        {
            if (string.IsNullOrWhiteSpace(steam)) continue;
            var path = steam.Replace('/', '\\');
            candidates.Add(Path.Combine(path, "steamapps", "shadercache"));
            candidates.Add(Path.Combine(path, "appcache", "httpcache"));
            candidates.Add(Path.Combine(path, "logs"));
        }

        foreach (var c in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            if (Directory.Exists(c))
                yield return new PathRule { Root = c };
    }

    private static IEnumerable<PathRule> AppCacheRules()
    {
        var l = Paths.LocalAppData;
        var r = Paths.RoamingAppData;

        var dirs = new[]
        {
            Path.Combine(r, "discord", "Cache"),
            Path.Combine(r, "discord", "Code Cache"),
            Path.Combine(r, "discord", "GPUCache"),
            Path.Combine(r, "discordptb", "Cache"),
            Path.Combine(r, "discordcanary", "Cache"),
            Path.Combine(l, "Spotify", "Data"),
            Path.Combine(l, "Spotify", "Storage"),
            Path.Combine(l, "Spotify", "Browser", "Cache"),
            Path.Combine(r, "Slack", "Cache"),
            Path.Combine(r, "Slack", "Code Cache"),
            Path.Combine(r, "Slack", "GPUCache"),
            Path.Combine(r, "Slack", "logs"),
            Path.Combine(r, "Microsoft", "Teams", "Cache"),
            Path.Combine(r, "Microsoft", "Teams", "Code Cache"),
            Path.Combine(r, "Microsoft", "Teams", "GPUCache"),
            Path.Combine(r, "Microsoft", "Teams", "tmp"),
            Path.Combine(l, "Packages", "MSTeams_8wekyb3d8bbwe", "LocalCache", "Microsoft", "MSTeams", "Logs"),
            Path.Combine(r, "Zoom", "logs"),
            Path.Combine(l, "Zoom", "data"),
            Path.Combine(l, "Adobe", "Common", "Media Cache Files"),
            Path.Combine(l, "Adobe", "Common", "Media Cache"),
            Path.Combine(l, "Adobe", "OOBE"),
            Path.Combine(l, "Microsoft", "Office", "16.0", "OfficeFileCache"),
            Path.Combine(l, "Microsoft", "Terminal Server Client", "Cache"),
            Path.Combine(l, "Google", "DriveFS", "Logs"),
            Path.Combine(l, "obs-studio", "logs"),
            Path.Combine(l, "OBS Studio", "logs"),
            Path.Combine(r, "Telegram Desktop", "tdata", "emoji"),
            Path.Combine(l, "VirtualStore"),
            Path.Combine(l, "Steam", "htmlcache"),
        };

        foreach (var d in dirs)
            if (Directory.Exists(d))
                yield return new PathRule { Root = d };
    }

    private static IEnumerable<PathRule> DevCacheRules()
    {
        var u = Paths.UserProfile;
        var l = Paths.LocalAppData;
        var r = Paths.RoamingAppData;

        var dirs = new[]
        {
            Path.Combine(r, "npm-cache", "_cacache"),
            Path.Combine(l, "npm-cache", "_cacache"),
            Path.Combine(l, "Yarn", "Cache"),
            Path.Combine(l, "pnpm-store"),
            Path.Combine(l, "pip", "Cache"),
            Path.Combine(u, ".nuget", "packages"),
            Path.Combine(l, "NuGet", "v3-cache"),
            Path.Combine(l, "NuGet", "plugins-cache"),
            Path.Combine(u, ".gradle", "caches"),
            Path.Combine(u, ".m2", "repository"),
            Path.Combine(u, "go", "pkg", "mod", "cache", "download"),
            Path.Combine(u, ".cargo", "registry", "cache"),
            Path.Combine(l, "Temp", "chocolatey"),
            Path.Combine(l, "pip", "cache"),
        };

        foreach (var d in dirs)
            if (Directory.Exists(d))
            {
                PathGuard.RegisterRoot(d);
                yield return new PathRule { Root = d };
            }
    }

    private static IEnumerable<PathRule> IdeCacheRules()
    {
        var u = Paths.UserProfile;
        var l = Paths.LocalAppData;
        var r = Paths.RoamingAppData;

        var dirs = new List<string>
        {
            Path.Combine(l, "Microsoft", "VisualStudio"),
            Path.Combine(l, "Microsoft", "VSApplicationInsights"),
            Path.Combine(l, "Microsoft", "VSCommon"),
            Path.Combine(r, "Code", "Cache"),
            Path.Combine(r, "Code", "CachedData"),
            Path.Combine(r, "Code", "Code Cache"),
            Path.Combine(r, "Code", "logs"),
            Path.Combine(r, "Code - Insiders", "CachedData"),
            Path.Combine(r, "Cursor", "Cache"),
            Path.Combine(r, "Cursor", "CachedData"),
            Path.Combine(l, "Unity", "cache"),
            Path.Combine(l, "Temp", "Unity"),
        };

        var jetbrains = Path.Combine(l, "JetBrains");
        if (Directory.Exists(jetbrains))
        {
            try
            {
                foreach (var product in Directory.GetDirectories(jetbrains))
                {
                    foreach (var sub in new[] { "caches", "index", "log", "tmp" })
                    {
                        var p = Path.Combine(product, sub);
                        if (Directory.Exists(p)) dirs.Add(p);
                    }
                }
            }
            catch { /* ignore */ }
        }

        foreach (var d in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
            if (Directory.Exists(d))
            {
                PathGuard.RegisterRoot(d);
                yield return new PathRule { Root = d, MinAgeDays = 1 };
            }
    }

    // ── custom operations ─────────────────────────────────────────

    private static long RecycleBinSize()
    {
        try
        {
            var info = new Native.SHQUERYRBINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.SHQUERYRBINFO>() };
            return Native.SHQueryRecycleBin(null, ref info) == 0 ? info.i64Size : 0;
        }
        catch { return 0; }
    }

    internal static long DirSize(string path)
    {
        if (!Directory.Exists(path)) return 0;
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    private static async Task<long> ClearThumbnailCacheAsync(CancellationToken ct)
    {
        var dir = Path.Combine(Paths.LocalAppData, "Microsoft", "Windows", "Explorer");
        var before = DirSize(dir);

        Log.Info("Останавливаю проводник, чтобы освободить файлы кэша…");
        await Shell.RunAsync("taskkill.exe", "/f /im explorer.exe", 20_000, ct).ConfigureAwait(false);
        await Task.Delay(600, ct).ConfigureAwait(false);

        long freed = 0;
        try
        {
            foreach (var pattern in new[] { "thumbcache_*.db", "iconcache_*.db" })
            {
                foreach (var f in Directory.EnumerateFiles(dir, pattern))
                {
                    try
                    {
                        var size = new FileInfo(f).Length;
                        File.Delete(f);
                        freed += size;
                    }
                    catch { /* still locked */ }
                }
            }
        }
        catch (Exception ex) { Log.Warn("Кэш эскизов: " + ex.Message); }
        finally
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Paths.WinDir, "explorer.exe")) { UseShellExecute = true });
            Log.Info("Проводник перезапущен.");
        }

        return freed > 0 ? freed : before;
    }

    private static async Task<long> ClearFontCacheAsync(CancellationToken ct)
    {
        var dir = Path.Combine(Paths.WinDir, "ServiceProfiles", "LocalService", "AppData", "Local", "FontCache");
        var before = DirSize(dir);

        await Shell.RunAsync("net.exe", "stop FontCache /y", 60_000, ct).ConfigureAwait(false);
        await Shell.RunAsync("net.exe", "stop FontCache3.0.0.0 /y", 60_000, ct).ConfigureAwait(false);

        long freed = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { var s = new FileInfo(f).Length; File.Delete(f); freed += s; } catch { }
            }
            var systemCache = Path.Combine(Paths.WinDir, "System32", "FNTCACHE.DAT");
            if (File.Exists(systemCache))
            {
                try { var s = new FileInfo(systemCache).Length; File.Delete(systemCache); freed += s; } catch { }
            }
        }
        catch (Exception ex) { Log.Warn("Кэш шрифтов: " + ex.Message); }
        finally
        {
            await Shell.RunAsync("net.exe", "start FontCache", 60_000, ct).ConfigureAwait(false);
        }

        return freed > 0 ? freed : before;
    }

    private static async Task<long> ClearUpdateCacheAsync(CancellationToken ct)
    {
        var dir = Path.Combine(Paths.WinDir, "SoftwareDistribution", "Download");
        var before = DirSize(dir);

        Log.Info("Останавливаю службы обновления…");
        foreach (var svc in new[] { "wuauserv", "bits", "dosvc" })
            await Shell.RunAsync("net.exe", $"stop {svc} /y", 60_000, ct).ConfigureAwait(false);

        long freed = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { var s = new FileInfo(f).Length; File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); freed += s; }
                catch { }
            }
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                try { Directory.Delete(d, true); } catch { }
            }
        }
        catch (Exception ex) { Log.Warn("Кэш обновлений: " + ex.Message); }
        finally
        {
            foreach (var svc in new[] { "wuauserv", "bits" })
                await Shell.RunAsync("net.exe", $"start {svc}", 60_000, ct).ConfigureAwait(false);
            Log.Info("Службы обновления запущены обратно.");
        }

        return freed > 0 ? freed : before;
    }

    private static async Task<long> ClearDeliveryOptimizationAsync(CancellationToken ct)
    {
        // Files under DeliveryOptimization / Network\Downloader are held open by BITS
        // and Delivery Optimization services — plain file deletes always fail.
        var doDir = Path.Combine(Paths.WinDir, "SoftwareDistribution", "DeliveryOptimization");
        var dlDir = Path.Combine(Paths.ProgramData, "Microsoft", "Network", "Downloader");
        var before = DirSize(doDir) + DirSize(dlDir);

        Log.Info("Останавливаю службы доставки обновлений…");
        foreach (var svc in new[] { "dosvc", "bits" })
            await Shell.RunAsync("net.exe", $"stop {svc} /y", 60_000, ct).ConfigureAwait(false);

        long freed = 0;
        try
        {
            foreach (var dir in new[] { doDir, dlDir })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var s = new FileInfo(f).Length;
                        File.SetAttributes(f, FileAttributes.Normal);
                        File.Delete(f);
                        freed += s;
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex) { Log.Warn("Кэш доставки: " + ex.Message); }
        finally
        {
            foreach (var svc in new[] { "bits", "dosvc" })
                await Shell.RunAsync("net.exe", $"start {svc}", 60_000, ct).ConfigureAwait(false);
        }

        return freed > 0 ? freed : Math.Max(0, before - DirSize(doDir) - DirSize(dlDir));
    }

    private static async Task<long> ClearEventLogsAsync(CancellationToken ct)
    {
        var dir = Path.Combine(Paths.WinDir, "System32", "winevt", "Logs");
        var before = DirSize(dir);

        var list = await Shell.RunAsync("wevtutil.exe", "el", 60_000, ct).ConfigureAwait(false);
        var channels = list.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                  .Select(s => s.Trim())
                                  .Where(s => s.Length > 0)
                                  .ToArray();

        var cleared = 0;
        foreach (var channel in channels)
        {
            ct.ThrowIfCancellationRequested();
            var r = await Shell.RunAsync("wevtutil.exe", $"cl \"{channel}\"", 15_000, ct).ConfigureAwait(false);
            if (r.Ok) cleared++;
        }

        Log.Info($"Очищено каналов журнала: {cleared} из {channels.Length}.");
        return Math.Max(0, before - DirSize(dir));
    }

    private static async Task<long> ComponentCleanupAsync(CancellationToken ct)
    {
        var winsxs = Path.Combine(Paths.WinDir, "WinSxS");
        var before = DirSize(winsxs);

        Log.Info("DISM: анализ хранилища компонентов. Это надолго, окно останется отзывчивым.");
        var analyze = await Shell.RunAsync("dism.exe", "/Online /Cleanup-Image /AnalyzeComponentStore", 900_000, ct)
                                 .ConfigureAwait(false);
        foreach (var line in analyze.StdOut.Split('\n').Where(x => x.Trim().Length > 0).TakeLast(12))
            Log.Trace(line.Trim());

        Log.Info("DISM: сжатие хранилища компонентов…");
        var clean = await Shell.RunAsync("dism.exe",
            "/Online /Cleanup-Image /StartComponentCleanup /ResetBase", 1_800_000, ct).ConfigureAwait(false);

        if (!clean.Ok)
        {
            Log.Warn("DISM завершился с кодом " + clean.ExitCode);
            return 0;
        }

        var after = DirSize(winsxs);
        Log.Good("Хранилище компонентов сжато.");
        return Math.Max(0, before - after);
    }

    private static async Task<long> ClearMruKeysAsync(CancellationToken ct)
    {
        var keys = new[]
        {
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\RunMRU",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\TypedPaths",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\WordWheelQuery",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\RecentDocs",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\ComDlg32\LastVisitedPidlMRU",
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\ComDlg32\OpenSavePidlMRU",
        };

        await BackupManager.ExportRegistryAsync(
            @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer", "explorer-mru", ct).ConfigureAwait(false);

        var removed = 0;
        foreach (var k in keys)
        {
            try
            {
                using var parent = Registry.CurrentUser.OpenSubKey(Path.GetDirectoryName(k)!.Replace('/', '\\'), true);
                if (parent is null) continue;
                var leaf = Path.GetFileName(k);
                if (parent.GetSubKeyNames().Contains(leaf, StringComparer.OrdinalIgnoreCase))
                {
                    parent.DeleteSubKeyTree(leaf, false);
                    removed++;
                }
            }
            catch (Exception ex) { Log.Trace($"MRU {k}: {ex.Message}"); }
        }

        Log.Info($"Очищено веток истории: {removed}.");
        return 0;
    }
}
