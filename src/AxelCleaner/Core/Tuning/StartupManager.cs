using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using AxelCleaner.Core.Cleaning;
using AxelCleaner.Core.Infrastructure;
using AxelCleaner.Core.Safety;
using Microsoft.Win32;

namespace AxelCleaner.Core.Tuning;

public enum StartupSource { RunHklm, RunHklm32, RunHkcu, RunHkcu32, FolderUser, FolderCommon }

public sealed class StartupEntry : ObservableObject
{
    public required string Name { get; init; }
    public required string Command { get; init; }
    public required StartupSource Source { get; init; }
    public string ExecutablePath { get; init; } = "";
    public string Publisher { get; init; } = "";
    public bool FileMissing { get; init; }

    private bool _isEnabled;
    public bool IsEnabled { get => _isEnabled; set => Set(ref _isEnabled, value); }

    private bool _busy;
    public bool IsBusy { get => _busy; set => Set(ref _busy, value); }

    public string SourceText => Source switch
    {
        StartupSource.RunHklm => "Р’СЃРµ РїРѕР»СЊР·РѕРІР°С‚РµР»Рё (64-Р±РёС‚)",
        StartupSource.RunHklm32 => "Р’СЃРµ РїРѕР»СЊР·РѕРІР°С‚РµР»Рё (32-Р±РёС‚)",
        StartupSource.RunHkcu => "РўРµРєСѓС‰РёР№ РїРѕР»СЊР·РѕРІР°С‚РµР»СЊ",
        StartupSource.RunHkcu32 => "РўРµРєСѓС‰РёР№ РїРѕР»СЊР·РѕРІР°С‚РµР»СЊ (32-Р±РёС‚)",
        StartupSource.FolderUser => "РџР°РїРєР° В«РђРІС‚РѕР·Р°РіСЂСѓР·РєР°В»",
        _ => "РџР°РїРєР° В«РђРІС‚РѕР·Р°РіСЂСѓР·РєР°В» (РѕР±С‰Р°СЏ)"
    };

    /// <summary>Rough boot-cost hint so the list can be sorted by what actually matters.</summary>
    public string ImpactText => Impact switch
    {
        >= 3 => "РІС‹СЃРѕРєРѕРµ РІР»РёСЏРЅРёРµ",
        2 => "СЃСЂРµРґРЅРµРµ РІР»РёСЏРЅРёРµ",
        _ => "РЅРёР·РєРѕРµ РІР»РёСЏРЅРёРµ"
    };

    public int Impact { get; init; } = 1;
}

/// <summary>
/// Reads and toggles auto-start entries the same way Task Manager does вЂ” through
/// the StartupApproved flags вЂ” so nothing is destroyed and everything is reversible.
/// </summary>
public static class StartupManager
{
    private const string RunPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string Run32Path = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedRun = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ApprovedRun32 = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
    private const string ApprovedFolder = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

    /// <summary>Known heavy start-up agents: these are the ones worth turning off.</summary>
    private static readonly Dictionary<string, int> KnownImpact = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Adobe"] = 3, ["AdobeAAMUpdater"] = 3, ["AdobeGCInvoker"] = 3, ["CCXProcess"] = 3,
        ["Steam"] = 3, ["EpicGamesLauncher"] = 3, ["Discord"] = 3, ["Spotify"] = 2,
        ["Skype"] = 3, ["Teams"] = 3, ["MicrosoftEdgeAutoLaunch"] = 2, ["OneDrive"] = 2,
        ["iTunesHelper"] = 2, ["Dropbox"] = 3, ["GoogleDriveFS"] = 3, ["Origin"] = 3,
        ["EADM"] = 3, ["Battle.net"] = 3, ["uTorrent"] = 2, ["qBittorrent"] = 2,
        ["NVIDIA"] = 2, ["RTSS"] = 2, ["MSIAfterburner"] = 2, ["Razer"] = 3, ["Logitech"] = 2,
        ["CorsairIcue"] = 3, ["Wallpaper Engine"] = 3, ["Telegram"] = 2, ["WhatsApp"] = 2,
    };

    public static List<StartupEntry> Enumerate()
    {
        var result = new List<StartupEntry>();

        ReadRunKey(result, Registry.LocalMachine, RunPath, StartupSource.RunHklm, ApprovedRun, Registry.LocalMachine);
        ReadRunKey(result, Registry.LocalMachine, Run32Path, StartupSource.RunHklm32, ApprovedRun32, Registry.LocalMachine);
        ReadRunKey(result, Registry.CurrentUser, RunPath, StartupSource.RunHkcu, ApprovedRun, Registry.CurrentUser);
        ReadRunKey(result, Registry.CurrentUser, Run32Path, StartupSource.RunHkcu32, ApprovedRun32, Registry.CurrentUser);

        ReadFolder(result, Environment.GetFolderPath(Environment.SpecialFolder.Startup), StartupSource.FolderUser);
        ReadFolder(result, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), StartupSource.FolderCommon);

        return result
            .OrderByDescending(e => e.IsEnabled)
            .ThenByDescending(e => e.Impact)
            .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static void ReadRunKey(
        List<StartupEntry> sink, RegistryKey hive, string path,
        StartupSource source, string approvedPath, RegistryKey approvedHive)
    {
        using var key = hive.OpenSubKey(path);
        if (key is null) return;

        using var approved = approvedHive.OpenSubKey(approvedPath);

        foreach (var name in key.GetValueNames())
        {
            var command = key.GetValue(name)?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(command)) continue;

            var exe = RegistryCleaner.ExtractExecutable(command);
            var expanded = Expand(exe);

            sink.Add(new StartupEntry
            {
                Name = name,
                Command = command,
                Source = source,
                ExecutablePath = expanded,
                Publisher = DescribeFile(expanded),
                FileMissing = expanded.Length > 0 && !File.Exists(expanded),
                IsEnabled = IsApproved(approved, name),
                Impact = GuessImpact(name, expanded)
            });
        }
    }

    private static void ReadFolder(List<StartupEntry> sink, string folder, StartupSource source)
    {
        if (!Directory.Exists(folder)) return;

        using var approved = (source == StartupSource.FolderUser ? Registry.CurrentUser : Registry.LocalMachine)
            .OpenSubKey(ApprovedFolder);

        foreach (var file in Directory.EnumerateFiles(folder))
        {
            var name = Path.GetFileName(file);
            if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;

            var target = file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ResolveShortcut(file) : file;

            sink.Add(new StartupEntry
            {
                Name = Path.GetFileNameWithoutExtension(file),
                Command = target,
                Source = source,
                ExecutablePath = target,
                Publisher = DescribeFile(target),
                FileMissing = target.Length > 0 && !File.Exists(target),
                IsEnabled = IsApproved(approved, name),
                Impact = GuessImpact(name, target)
            });
        }
    }

    // в”Ђв”Ђ enable / disable в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

    /// <summary>
    /// Flips the StartupApproved flag. Byte 0 is 0x02 when enabled and 0x03 when
    /// disabled; the following eight bytes hold the disable timestamp.
    /// </summary>
    public static bool SetEnabled(StartupEntry entry, bool enabled)
    {
        try
        {
            var (hive, approvedPath, keyName) = entry.Source switch
            {
                StartupSource.RunHklm => (Registry.LocalMachine, ApprovedRun, entry.Name),
                StartupSource.RunHklm32 => (Registry.LocalMachine, ApprovedRun32, entry.Name),
                StartupSource.RunHkcu => (Registry.CurrentUser, ApprovedRun, entry.Name),
                StartupSource.RunHkcu32 => (Registry.CurrentUser, ApprovedRun32, entry.Name),
                StartupSource.FolderUser => (Registry.CurrentUser, ApprovedFolder, ShortcutFileName(entry)),
                _ => (Registry.LocalMachine, ApprovedFolder, ShortcutFileName(entry)),
            };

            using var key = hive.CreateSubKey(approvedPath, writable: true);
            if (key is null) return false;

            var blob = new byte[12];
            blob[0] = enabled ? (byte)0x02 : (byte)0x03;

            if (!enabled)
            {
                var stamp = BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc());
                Array.Copy(stamp, 0, blob, 4, 8);
            }

            key.SetValue(keyName, blob, RegistryValueKind.Binary);
            entry.IsEnabled = enabled;

            Log.Good($"РђРІС‚РѕР·Р°РіСЂСѓР·РєР°: В«{entry.Name}В» {(enabled ? "РІРєР»СЋС‡РµРЅР°" : "РѕС‚РєР»СЋС‡РµРЅР°")}.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"РќРµ СѓРґР°Р»РѕСЃСЊ РёР·РјРµРЅРёС‚СЊ Р°РІС‚РѕР·Р°РіСЂСѓР·РєСѓ В«{entry.Name}В»: {ex.Message}");
            return false;
        }
    }

    /// <summary>Saves the current enabled/disabled state of every entry so it can be restored.</summary>
    public static void Snapshot(IEnumerable<StartupEntry> entries)
    {
        var payload = entries
            .Select(e => new { e.Name, Source = e.Source.ToString(), e.Command, e.IsEnabled })
            .ToList();
        BackupManager.SaveSnapshot("startup", "РЎРѕСЃС‚РѕСЏРЅРёРµ Р°РІС‚РѕР·Р°РіСЂСѓР·РєРё", payload);
    }

    // в”Ђв”Ђ helpers в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

    private static string ShortcutFileName(StartupEntry e)
    {
        var folder = e.Source == StartupSource.FolderUser
            ? Environment.GetFolderPath(Environment.SpecialFolder.Startup)
            : Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);

        try
        {
            var match = Directory.EnumerateFiles(folder)
                .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f)
                    .Equals(e.Name, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return Path.GetFileName(match);
        }
        catch { }

        return e.Name + ".lnk";
    }

    private static bool IsApproved(RegistryKey? approved, string name)
    {
        if (approved?.GetValue(name) is not byte[] blob || blob.Length == 0) return true;
        return (blob[0] & 0x01) == 0; // 0x02 enabled, 0x03 disabled
    }

    private static string Expand(string raw)
    {
        try { return Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"')); }
        catch { return raw; }
    }

    private static string DescribeFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "";
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return info.CompanyName?.Trim() ?? "";
        }
        catch { return ""; }
    }

    private static int GuessImpact(string name, string path)
    {
        foreach (var kv in KnownImpact)
            if (name.Contains(kv.Key, StringComparison.OrdinalIgnoreCase)
                || path.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
                return kv.Value;

        try
        {
            if (File.Exists(path))
            {
                var mb = new FileInfo(path).Length / (1024.0 * 1024.0);
                if (mb > 40) return 3;
                if (mb > 8) return 2;
            }
        }
        catch { }

        return 1;
    }

    /// <summary>Reads a .lnk target without a COM reference, by parsing the shell link header.</summary>
    private static string ResolveShortcut(string lnkPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(lnkPath);
            if (bytes.Length < 76) return lnkPath;

            var flags = BitConverter.ToUInt32(bytes, 20);
            var offset = 76;

            // HasLinkTargetIDList
            if ((flags & 0x01) != 0)
            {
                var idListSize = BitConverter.ToUInt16(bytes, offset);
                offset += 2 + idListSize;
            }

            if ((flags & 0x02) == 0 || offset + 4 > bytes.Length) return lnkPath; // no LinkInfo

            var linkInfoStart = offset;
            var linkInfoSize = BitConverter.ToUInt32(bytes, linkInfoStart);
            if (linkInfoSize == 0 || linkInfoStart + linkInfoSize > bytes.Length) return lnkPath;

            var basePathOffset = BitConverter.ToUInt32(bytes, linkInfoStart + 16);
            var suffixOffset = BitConverter.ToUInt32(bytes, linkInfoStart + 24);
            if (basePathOffset == 0) return lnkPath;

            var basePath = ReadAnsiZ(bytes, linkInfoStart + (int)basePathOffset);
            var suffix = suffixOffset == 0 ? "" : ReadAnsiZ(bytes, linkInfoStart + (int)suffixOffset);
            var full = basePath + suffix;

            return full.Length > 2 ? full : lnkPath;
        }
        catch { return lnkPath; }
    }

    private static string ReadAnsiZ(byte[] bytes, int start)
    {
        if (start < 0 || start >= bytes.Length) return "";
        var end = start;
        while (end < bytes.Length && bytes[end] != 0) end++;
        return System.Text.Encoding.Default.GetString(bytes, start, end - start);
    }
}

