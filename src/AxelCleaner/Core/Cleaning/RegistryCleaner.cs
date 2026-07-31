using System.Collections.Generic;
using System.IO;
using System.Text;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;
using Microsoft.Win32;

namespace AxelCleaner.Core.Cleaning;

public enum RegistryIssueKind
{
    MissingSharedDll,
    InvalidAppPath,
    OrphanUninstall,
    InvalidFileExtension,
    OrphanMuiCache,
    DeadStartupEntry,
    InvalidComServer,
    DeadFirewallRule,
    OrphanInstallerFolder,
    DeadHelpFile,
}

public sealed class RegistryIssue : ObservableObject
{
    public required RegistryIssueKind Kind { get; init; }
    public required string HiveName { get; init; }
    public required string KeyPath { get; init; }
    public string? ValueName { get; init; }
    public required string Detail { get; init; }
    public required string Reason { get; init; }

    private bool _isSelected = true;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    public string KindText => Kind switch
    {
        RegistryIssueKind.MissingSharedDll => "Отсутствующая общая библиотека",
        RegistryIssueKind.InvalidAppPath => "Неверный путь приложения",
        RegistryIssueKind.OrphanUninstall => "Запись удалённой программы",
        RegistryIssueKind.InvalidFileExtension => "Битая ассоциация файлов",
        RegistryIssueKind.OrphanMuiCache => "Мусор в MUICache",
        RegistryIssueKind.DeadStartupEntry => "Автозагрузка без файла",
        RegistryIssueKind.InvalidComServer => "COM-сервер без библиотеки",
        RegistryIssueKind.DeadFirewallRule => "Правило брандмауэра без программы",
        RegistryIssueKind.OrphanInstallerFolder => "Каталог установщика не существует",
        RegistryIssueKind.DeadHelpFile => "Ссылка на несуществующую справку",
        _ => "Проблема"
    };

    public string Location => ValueName is null
        ? $@"{HiveName}\{KeyPath}"
        : $@"{HiveName}\{KeyPath}  →  {ValueName}";

    internal RegistryKey OpenHive() => HiveName switch
    {
        "HKLM" => Registry.LocalMachine,
        "HKCU" => Registry.CurrentUser,
        "HKCR" => Registry.ClassesRoot,
        "HKU" => Registry.Users,
        _ => Registry.CurrentUser
    };

    internal string FullKey => $@"{HiveName switch
    {
        "HKLM" => "HKEY_LOCAL_MACHINE",
        "HKCU" => "HKEY_CURRENT_USER",
        "HKCR" => "HKEY_CLASSES_ROOT",
        "HKU" => "HKEY_USERS",
        _ => "HKEY_CURRENT_USER"
    }}\{KeyPath}";
}

/// <summary>
/// A conservative registry scanner. Every rule only fires when a referenced file
/// is provably absent, and nothing is written without a .reg export first.
/// </summary>
public sealed class RegistryCleaner
{
    /// <summary>Keys that are never reported, whatever the heuristics say.</summary>
    private static readonly string[] Untouchable =
    {
        @"software\microsoft\windows\currentversion\run\onedrive",
        @"software\microsoft\windows\currentversion\run\securityhealth",
        @"software\microsoft\windows nt\currentversion\winlogon",
        @"system\currentcontrolset\control",
        @"system\currentcontrolset\services\bam",
    };

    public async Task<List<RegistryIssue>> ScanAsync(
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var issues = new List<RegistryIssue>();

        var steps = new (string Label, Action<List<RegistryIssue>, CancellationToken> Run)[]
        {
            ("общие библиотеки (SharedDLLs)", ScanSharedDlls),
            ("пути приложений (App Paths)", ScanAppPaths),
            ("записи установленных программ", ScanUninstall),
            ("ассоциации типов файлов", ScanFileExtensions),
            ("MUICache", ScanMuiCache),
            ("элементы автозагрузки", ScanStartupEntries),
            ("COM-серверы", ScanComServers),
            ("правила брандмауэра", ScanFirewallRules),
            ("каталоги установщика Windows", ScanInstallerFolders),
        };

        foreach (var (label, run) in steps)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(label);
            Log.Trace("Проверка: " + label);
            try
            {
                await Task.Run(() => run(issues, ct), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Log.Warn($"Проверка «{label}» прервана: {ex.Message}"); }
        }

        Log.Info($"Реестр просканирован: найдено проблем — {issues.Count}.");
        return issues;
    }

    /// <summary>Backs up affected keys, then removes the selected entries.</summary>
    public async Task<int> RepairAsync(
        IReadOnlyList<RegistryIssue> issues, CancellationToken ct = default)
    {
        if (issues.Count == 0) return 0;

        Log.Info("Сохраняю резервную копию затрагиваемых веток реестра…");
        var backupFile = WriteBackup(issues);
        if (backupFile is null)
        {
            Log.Error("Резервная копия не создана — операция отменена.");
            return 0;
        }
        Log.Good("Резервная копия: " + backupFile);

        var fixedCount = 0;

        await Task.Run(() =>
        {
            foreach (var issue in issues)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (issue.ValueName is not null)
                    {
                        using var key = issue.OpenHive().OpenSubKey(issue.KeyPath, writable: true);
                        if (key is null) continue;
                        key.DeleteValue(issue.ValueName, throwOnMissingValue: false);
                    }
                    else
                    {
                        var parentPath = Path.GetDirectoryName(issue.KeyPath);
                        var leaf = Path.GetFileName(issue.KeyPath);
                        if (string.IsNullOrEmpty(leaf)) continue;

                        // Keys directly under a hive (HKCR\.ext) have no parent path.
                        if (string.IsNullOrEmpty(parentPath))
                        {
                            issue.OpenHive().DeleteSubKeyTree(leaf, throwOnMissingSubKey: false);
                        }
                        else
                        {
                            using var parent = issue.OpenHive().OpenSubKey(parentPath, writable: true);
                            if (parent is null) continue;
                            parent.DeleteSubKeyTree(leaf, throwOnMissingSubKey: false);
                        }
                    }
                    fixedCount++;
                }
                catch (Exception ex)
                {
                    Log.Trace($"Не удалось исправить {issue.Location}: {ex.Message}");
                }
            }
        }, ct).ConfigureAwait(false);

        Log.Good($"Исправлено записей реестра: {fixedCount} из {issues.Count}.");
        return fixedCount;
    }

    // ── backup ────────────────────────────────────────────────────
    private static string? WriteBackup(IReadOnlyList<RegistryIssue> issues)
    {
        var lines = new List<string>();

        foreach (var group in issues.GroupBy(i => i.FullKey, StringComparer.OrdinalIgnoreCase))
        {
            var sample = group.First();
            using var key = TryOpen(sample);
            if (key is null) continue;

            // A whole-key deletion takes its subkeys with it, so the backup has to
            // walk the entire subtree — otherwise the .reg file cannot put it back.
            if (group.Any(i => i.ValueName is null))
            {
                DumpKeyTree(key, group.Key, lines, depth: 0);
            }
            else
            {
                lines.Add($"[{group.Key}]");
                foreach (var issue in group)
                    lines.Add(FormatValue(key, issue.ValueName!));
                lines.Add("");
            }
        }

        return BackupManager.WriteRegSnippet("registry-repair", lines);
    }

    private static void DumpKeyTree(RegistryKey key, string fullPath, List<string> lines, int depth)
    {
        if (depth > 12) return; // pathological nesting; the caller already has the top levels

        lines.Add($"[{fullPath}]");
        foreach (var name in SafeValueNames(key))
            lines.Add(FormatValue(key, name));
        lines.Add("");

        string[] subs;
        try { subs = key.GetSubKeyNames(); } catch { return; }

        foreach (var sub in subs)
        {
            RegistryKey? child = null;
            try { child = key.OpenSubKey(sub); } catch { }
            if (child is null) continue;

            using (child) DumpKeyTree(child, fullPath + "\\" + sub, lines, depth + 1);
        }
    }

    private static RegistryKey? TryOpen(RegistryIssue issue)
    {
        try { return issue.OpenHive().OpenSubKey(issue.KeyPath); }
        catch { return null; }
    }

    private static string[] SafeValueNames(RegistryKey key)
    {
        try { return key.GetValueNames(); } catch { return Array.Empty<string>(); }
    }

    private static string FormatValue(RegistryKey key, string name)
    {
        var display = name.Length == 0 ? "@" : "\"" + Escape(name) + "\"";
        try
        {
            var kind = key.GetValueKind(name);
            var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);

            return kind switch
            {
                RegistryValueKind.String => $"{display}=\"{Escape(value?.ToString() ?? "")}\"",
                RegistryValueKind.ExpandString => $"{display}=hex(2):{HexOf(Encoding.Unicode.GetBytes((value?.ToString() ?? "") + "\0"))}",
                RegistryValueKind.DWord => $"{display}=dword:{Convert.ToUInt32(value):x8}",
                RegistryValueKind.QWord => $"{display}=hex(b):{HexOf(BitConverter.GetBytes(Convert.ToUInt64(value)))}",
                RegistryValueKind.Binary => $"{display}=hex:{HexOf((byte[])value!)}",
                RegistryValueKind.MultiString => $"{display}=hex(7):{HexOf(MultiStringBytes((string[])value!))}",
                _ => $"; {display} — тип {kind} не сохранён"
            };
        }
        catch (Exception ex)
        {
            return $"; {display} — не удалось прочитать ({ex.GetType().Name})";
        }
    }

    private static byte[] MultiStringBytes(string[] values)
    {
        var sb = new StringBuilder();
        foreach (var v in values) { sb.Append(v); sb.Append('\0'); }
        sb.Append('\0');
        return Encoding.Unicode.GetBytes(sb.ToString());
    }

    private static string HexOf(byte[] bytes) => string.Join(",", bytes.Select(b => b.ToString("x2")));

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

    // ── scanners ──────────────────────────────────────────────────

    private static void ScanSharedDlls(List<RegistryIssue> issues, CancellationToken ct)
    {
        const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs";
        using var key = Registry.LocalMachine.OpenSubKey(path);
        if (key is null) return;

        foreach (var name in key.GetValueNames())
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (FileExists(name)) continue;

            issues.Add(new RegistryIssue
            {
                Kind = RegistryIssueKind.MissingSharedDll,
                HiveName = "HKLM",
                KeyPath = path,
                ValueName = name,
                Detail = name,
                Reason = "файл не найден на диске"
            });
        }
    }

    private static void ScanAppPaths(List<RegistryIssue> issues, CancellationToken ct)
    {
        foreach (var (hive, hiveName, root) in new[]
                 {
                     (Registry.LocalMachine, "HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"),
                     (Registry.LocalMachine, "HKLM", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths"),
                     (Registry.CurrentUser,  "HKCU", @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"),
                 })
        {
            using var parent = hive.OpenSubKey(root);
            if (parent is null) continue;

            foreach (var sub in parent.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                using var k = parent.OpenSubKey(sub);
                var target = k?.GetValue(null) as string;
                if (string.IsNullOrWhiteSpace(target)) continue;
                if (FileExists(target)) continue;

                var keyPath = root + "\\" + sub;
                if (IsUntouchable(keyPath)) continue;

                issues.Add(new RegistryIssue
                {
                    Kind = RegistryIssueKind.InvalidAppPath,
                    HiveName = hiveName,
                    KeyPath = keyPath,
                    Detail = $"{sub} → {target}",
                    Reason = "исполняемый файл отсутствует"
                });
            }
        }
    }

    private static void ScanUninstall(List<RegistryIssue> issues, CancellationToken ct)
    {
        foreach (var (hive, hiveName, root) in new[]
                 {
                     (Registry.LocalMachine, "HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                     (Registry.LocalMachine, "HKLM", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
                     (Registry.CurrentUser,  "HKCU", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                 })
        {
            using var parent = hive.OpenSubKey(root);
            if (parent is null) continue;

            foreach (var sub in parent.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                using var k = parent.OpenSubKey(sub);
                if (k is null) continue;

                // MSI-registered products are managed by Windows Installer; leave them alone.
                if (sub.StartsWith("{") && k.GetValue("WindowsInstaller") is int wi && wi == 1) continue;

                var display = k.GetValue("DisplayName") as string;
                if (string.IsNullOrWhiteSpace(display)) continue;

                var install = k.GetValue("InstallLocation") as string;
                var uninstall = k.GetValue("UninstallString") as string;

                var installMissing = !string.IsNullOrWhiteSpace(install) && !DirExists(install!);
                var uninstallMissing = !string.IsNullOrWhiteSpace(uninstall)
                                       && !uninstall!.Contains("msiexec", StringComparison.OrdinalIgnoreCase)
                                       && !FileExists(ExtractExecutable(uninstall));

                if (!installMissing || !uninstallMissing) continue;

                issues.Add(new RegistryIssue
                {
                    Kind = RegistryIssueKind.OrphanUninstall,
                    HiveName = hiveName,
                    KeyPath = root + "\\" + sub,
                    Detail = display!,
                    Reason = "каталог установки и деинсталлятор отсутствуют"
                });
            }
        }
    }

    private static void ScanFileExtensions(List<RegistryIssue> issues, CancellationToken ct)
    {
        using var root = Registry.ClassesRoot;
        string[] names;
        try { names = root.GetSubKeyNames(); } catch { return; }

        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            if (!name.StartsWith('.')) continue;

            using var ext = root.OpenSubKey(name);
            var progId = ext?.GetValue(null) as string;
            if (string.IsNullOrWhiteSpace(progId)) continue;

            using var target = root.OpenSubKey(progId);
            if (target is not null) continue;

            issues.Add(new RegistryIssue
            {
                Kind = RegistryIssueKind.InvalidFileExtension,
                HiveName = "HKCR",
                KeyPath = name,
                Detail = $"{name} → {progId}",
                Reason = "класс-обработчик не зарегистрирован"
            });
        }
    }

    private static void ScanMuiCache(List<RegistryIssue> issues, CancellationToken ct)
    {
        const string path = @"SOFTWARE\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
        using var key = Registry.CurrentUser.OpenSubKey(path);
        if (key is null) return;

        foreach (var name in key.GetValueNames())
        {
            ct.ThrowIfCancellationRequested();
            var file = name;
            var marker = file.LastIndexOf('.');
            if (marker < 0) continue;

            // Values look like "C:\app\x.exe.FriendlyAppName"
            var cut = file.LastIndexOf(".exe.", StringComparison.OrdinalIgnoreCase);
            if (cut >= 0) file = file[..(cut + 4)];
            else if (file.EndsWith(".ApplicationCompany", StringComparison.OrdinalIgnoreCase)) file = file[..^19];
            else if (file.EndsWith(".FriendlyAppName", StringComparison.OrdinalIgnoreCase)) file = file[..^16];
            else continue;

            if (FileExists(file)) continue;

            issues.Add(new RegistryIssue
            {
                Kind = RegistryIssueKind.OrphanMuiCache,
                HiveName = "HKCU",
                KeyPath = path,
                ValueName = name,
                Detail = file,
                Reason = "программа удалена"
            });
        }
    }

    private static void ScanStartupEntries(List<RegistryIssue> issues, CancellationToken ct)
    {
        foreach (var (hive, hiveName, path) in new[]
                 {
                     (Registry.LocalMachine, "HKLM", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
                     (Registry.LocalMachine, "HKLM", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"),
                     (Registry.CurrentUser,  "HKCU", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
                     (Registry.CurrentUser,  "HKCU", @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce"),
                 })
        {
            using var key = hive.OpenSubKey(path);
            if (key is null) continue;

            foreach (var name in key.GetValueNames())
            {
                ct.ThrowIfCancellationRequested();
                var cmd = key.GetValue(name) as string;
                if (string.IsNullOrWhiteSpace(cmd)) continue;

                var exe = ExtractExecutable(cmd);
                if (string.IsNullOrWhiteSpace(exe) || FileExists(exe)) continue;
                if (IsUntouchable(path + "\\" + name)) continue;

                issues.Add(new RegistryIssue
                {
                    Kind = RegistryIssueKind.DeadStartupEntry,
                    HiveName = hiveName,
                    KeyPath = path,
                    ValueName = name,
                    Detail = $"{name} → {exe}",
                    Reason = "файл автозапуска отсутствует"
                });
            }
        }
    }

    private static void ScanComServers(List<RegistryIssue> issues, CancellationToken ct)
    {
        const string clsidRoot = @"SOFTWARE\Classes\CLSID";
        using var parent = Registry.LocalMachine.OpenSubKey(clsidRoot);
        if (parent is null) return;

        string[] clsids;
        try { clsids = parent.GetSubKeyNames(); } catch { return; }

        var checkedCount = 0;
        foreach (var clsid in clsids)
        {
            ct.ThrowIfCancellationRequested();
            if (++checkedCount > 20_000) break; // stay bounded on huge machines

            foreach (var server in new[] { "InprocServer32", "LocalServer32" })
            {
                using var k = parent.OpenSubKey(clsid + "\\" + server);
                var raw = k?.GetValue(null) as string;
                if (string.IsNullOrWhiteSpace(raw)) continue;

                var file = ExtractExecutable(raw);
                if (string.IsNullOrWhiteSpace(file)) continue;

                // Bare module names are resolved through the loader search path — not our business.
                if (!file.Contains('\\')) continue;
                if (FileExists(file)) continue;

                issues.Add(new RegistryIssue
                {
                    Kind = RegistryIssueKind.InvalidComServer,
                    HiveName = "HKLM",
                    KeyPath = $@"{clsidRoot}\{clsid}",
                    Detail = $"{clsid} → {file}",
                    Reason = "модуль COM-сервера отсутствует"
                });
                break;
            }
        }
    }

    private static void ScanFirewallRules(List<RegistryIssue> issues, CancellationToken ct)
    {
        const string path = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
        using var key = Registry.LocalMachine.OpenSubKey(path);
        if (key is null) return;

        foreach (var name in key.GetValueNames())
        {
            ct.ThrowIfCancellationRequested();
            if (key.GetValue(name) is not string rule) continue;

            var appPart = rule.Split('|').FirstOrDefault(p => p.StartsWith("App=", StringComparison.OrdinalIgnoreCase));
            if (appPart is null) continue;

            var file = appPart[4..];
            if (file.StartsWith("%", StringComparison.Ordinal)) file = Environment.ExpandEnvironmentVariables(file);
            if (string.IsNullOrWhiteSpace(file) || FileExists(file)) continue;

            issues.Add(new RegistryIssue
            {
                Kind = RegistryIssueKind.DeadFirewallRule,
                HiveName = "HKLM",
                KeyPath = path,
                ValueName = name,
                Detail = file,
                Reason = "программа, для которой создано правило, удалена"
            });
        }
    }

    private static void ScanInstallerFolders(List<RegistryIssue> issues, CancellationToken ct)
    {
        const string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\Folders";
        using var key = Registry.LocalMachine.OpenSubKey(path);
        if (key is null) return;

        foreach (var name in key.GetValueNames())
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(name) || DirExists(name)) continue;

            issues.Add(new RegistryIssue
            {
                Kind = RegistryIssueKind.OrphanInstallerFolder,
                HiveName = "HKLM",
                KeyPath = path,
                ValueName = name,
                Detail = name,
                Reason = "каталог не существует"
            });
        }
    }

    // ── helpers ───────────────────────────────────────────────────

    private static bool IsUntouchable(string keyPath)
    {
        var lower = keyPath.ToLowerInvariant();
        return Untouchable.Any(u => lower.Contains(u, StringComparison.Ordinal));
    }

    private static bool FileExists(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        try
        {
            var p = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
            if (p.Length == 0) return false;
            if (File.Exists(p)) return true;

            // Unqualified module names live somewhere on PATH.
            if (!p.Contains('\\'))
                return File.Exists(Path.Combine(Paths.WinDir, "System32", p))
                    || File.Exists(Path.Combine(Paths.WinDir, "SysWOW64", p));

            return false;
        }
        catch { return false; }
    }

    private static bool DirExists(string raw)
    {
        try { return Directory.Exists(Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'))); }
        catch { return false; }
    }

    /// <summary>Pulls the executable out of a command line, quoted or not.</summary>
    internal static string ExtractExecutable(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return "";
        var s = commandLine.Trim();

        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            return end > 1 ? s[1..end] : s.Trim('"');
        }

        // rundll32.exe C:\path\lib.dll,Entry → the DLL is what matters.
        if (s.StartsWith("rundll32", StringComparison.OrdinalIgnoreCase))
        {
            var rest = s[(s.IndexOf(' ') + 1)..];
            var comma = rest.IndexOf(',');
            return (comma > 0 ? rest[..comma] : rest).Trim();
        }

        var exeIndex = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIndex > 0) return s[..(exeIndex + 4)];

        var space = s.IndexOf(' ');
        return space > 0 ? s[..space] : s;
    }
}
