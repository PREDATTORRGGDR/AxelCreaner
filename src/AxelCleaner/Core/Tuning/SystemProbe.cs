using System.Collections.Generic;
using System.IO;
using AxelCleaner.Core.Infrastructure;
using Microsoft.Win32;

namespace AxelCleaner.Core.Tuning;

public sealed record DriveSnapshot(string Name, string Label, long Total, long Free, bool IsSystem)
{
    public long Used => Total - Free;
    public double UsedFraction => Total > 0 ? (double)Used / Total : 0;
    public string UsedText => $"{Humanize.Bytes(Used)} из {Humanize.Bytes(Total)}";
    public string FreeText => Humanize.Bytes(Free) + " свободно";
}

public sealed record MemorySnapshot(ulong Total, ulong Available, uint LoadPercent)
{
    public ulong Used => Total - Available;
    public string UsedText => $"{Humanize.Bytes((long)Used)} из {Humanize.Bytes((long)Total)}";
}

/// <summary>Read-only view of the machine: OS, CPU, memory, disks, uptime.</summary>
public static class SystemProbe
{
    private static ulong _prevIdle, _prevKernel, _prevUser;

    public static string OsName { get; } = ReadOsName();
    public static string CpuName { get; } = ReadCpuName();
    public static int CpuCores { get; } = Environment.ProcessorCount;

    public static TimeSpan Uptime => TimeSpan.FromMilliseconds(Environment.TickCount64);

    public static MemorySnapshot Memory()
    {
        var m = new Native.MEMORYSTATUSEX { dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.MEMORYSTATUSEX>() };
        if (!Native.GlobalMemoryStatusEx(ref m)) return new MemorySnapshot(0, 0, 0);
        return new MemorySnapshot(m.ullTotalPhys, m.ullAvailPhys, m.dwMemoryLoad);
    }

    /// <summary>CPU load since the previous call. The first call returns 0.</summary>
    public static double CpuLoad()
    {
        if (!Native.GetSystemTimes(out var idle, out var kernel, out var user)) return 0;

        var i = idle.Value;
        var k = kernel.Value;
        var u = user.Value;

        if (_prevKernel == 0) { _prevIdle = i; _prevKernel = k; _prevUser = u; return 0; }

        var idleDelta = i - _prevIdle;
        var totalDelta = (k - _prevKernel) + (u - _prevUser);

        _prevIdle = i; _prevKernel = k; _prevUser = u;

        if (totalDelta == 0) return 0;
        return Math.Clamp(100.0 * (totalDelta - idleDelta) / totalDelta, 0, 100);
    }

    public static List<DriveSnapshot> Drives()
    {
        var list = new List<DriveSnapshot>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
                list.Add(new DriveSnapshot(
                    d.Name.TrimEnd('\\'),
                    string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Локальный диск" : d.VolumeLabel,
                    d.TotalSize,
                    d.AvailableFreeSpace,
                    string.Equals(d.Name, Paths.SystemDrive, StringComparison.OrdinalIgnoreCase)));
            }
            catch { /* not ready */ }
        }
        return list;
    }

    public static DriveSnapshot? SystemDrive() => Drives().FirstOrDefault(d => d.IsSystem) ?? Drives().FirstOrDefault();

    /// <summary>
    /// True when the system drive reports as a solid-state device. Assumed true until
    /// <see cref="DetectSsdAsync"/> has run, so nothing blocks on start-up.
    /// </summary>
    public static bool SystemDriveIsSsd { get; private set; } = true;

    /// <summary>Raised once the real media type of the system drive is known.</summary>
    public static event Action? StorageDetected;

    public static async Task DetectSsdAsync(CancellationToken ct = default)
    {
        try
        {
            // Resolve the physical disk that actually backs the system volume,
            // then read MSFT_PhysicalDisk.MediaType (3 = HDD, 4 = SSD).
            var letter = Paths.SystemDrive.TrimEnd('\\', ':');
            var script = $$"""
                $ErrorActionPreference = 'SilentlyContinue'
                $n = (Get-Partition -DriveLetter '{{letter}}' | Get-Disk).Number
                if ($null -eq $n) { exit }
                (Get-PhysicalDisk | Where-Object DeviceId -eq $n | Select-Object -First 1 -ExpandProperty MediaType)
                """;

            var r = await Shell.PowerShellAsync(script, 30_000, ct).ConfigureAwait(false);
            var text = r.StdOut.Trim();
            if (text.Length == 0) return;

            SystemDriveIsSsd = !text.Contains("HDD", StringComparison.OrdinalIgnoreCase);
            Log.Trace($"Тип системного накопителя ({Paths.SystemDrive}): {text}");
            StorageDetected?.Invoke();
        }
        catch { /* keep the optimistic default */ }
    }

    private static string ReadOsName()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            var product = k?.GetValue("ProductName")?.ToString() ?? "Windows";
            var display = k?.GetValue("DisplayVersion")?.ToString();
            var build = k?.GetValue("CurrentBuild")?.ToString();
            var ubr = k?.GetValue("UBR");

            // Windows 11 still reports "Windows 10 …" in ProductName on some builds.
            if (int.TryParse(build, out var b) && b >= 22000 && product.Contains("Windows 10"))
                product = product.Replace("Windows 10", "Windows 11");

            var version = display is null ? "" : " " + display;
            var full = ubr is null ? build : $"{build}.{ubr}";
            return $"{product}{version} (сборка {full})";
        }
        catch { return Environment.OSVersion.VersionString; }
    }

    private static string ReadCpuName()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return k?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? "Неизвестный процессор";
        }
        catch { return "Неизвестный процессор"; }
    }

}
