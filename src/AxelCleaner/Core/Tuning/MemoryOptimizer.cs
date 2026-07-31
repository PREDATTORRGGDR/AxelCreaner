using System.Diagnostics;
using AxelCleaner.Core.Infrastructure;

namespace AxelCleaner.Core.Tuning;

public sealed record MemoryReleaseResult(long Freed, int ProcessesTrimmed, bool StandbyPurged);

/// <summary>
/// The one "optimiser" feature that is not a placebo: dropping the standby list and
/// trimming oversized working sets. Useful right before launching a game or a VM on a
/// machine that has been up for days. It is not a substitute for having enough RAM.
/// </summary>
public static class MemoryOptimizer
{
    /// <summary>Processes that must not be trimmed — trimming them causes visible stalls.</summary>
    private static readonly string[] SkipProcesses =
    {
        "System", "Idle", "Registry", "Memory Compression", "csrss", "wininit", "services",
        "lsass", "smss", "winlogon", "dwm", "MsMpEng", "SecurityHealthService", "AxelCleaner",
    };

    public static async Task<MemoryReleaseResult> ReleaseAsync(
        bool purgeStandby, bool trimWorkingSets, CancellationToken ct = default)
    {
        var before = SystemProbe.Memory();
        var trimmed = 0;
        var purged = false;

        if (trimWorkingSets)
        {
            Native.EnablePrivilege("SeIncreaseQuotaPrivilege");
            trimmed = await Task.Run(() => TrimAll(ct), ct).ConfigureAwait(false);
            Log.Info($"Рабочие наборы сжаты у {trimmed} процессов.");
        }

        if (purgeStandby)
        {
            purged = await Task.Run(PurgeStandbyList, ct).ConfigureAwait(false);
            if (purged) Log.Info("Список ожидания (standby list) очищен.");
            else Log.Warn("Очистить список ожидания не удалось — требуются права администратора.");
        }

        await Task.Delay(500, ct).ConfigureAwait(false);

        var after = SystemProbe.Memory();
        var freed = (long)after.Available - (long)before.Available;

        if (freed > 0) Log.Good($"Освобождено оперативной памяти: {Humanize.Bytes(freed)}.");
        else Log.Info("Освобождать было нечего — память уже используется эффективно.");

        return new MemoryReleaseResult(Math.Max(0, freed), trimmed, purged);
    }

    private static int TrimAll(CancellationToken ct)
    {
        var count = 0;
        var self = Environment.ProcessId;

        foreach (var p in Process.GetProcesses())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (p.Id == self || p.Id <= 4) continue;
                if (SkipProcesses.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase)) continue;
                if (p.WorkingSet64 < 32L * 1024 * 1024) continue; // not worth the page faults

                var handle = Native.OpenProcess(Native.PROCESS_SET_QUOTA, false, p.Id);
                if (handle == IntPtr.Zero) continue;

                try
                {
                    if (Native.SetProcessWorkingSetSizeEx(handle, -1, -1, 0)) count++;
                }
                finally { Native.CloseHandle(handle); }
            }
            catch { /* process exited or access denied */ }
            finally { p.Dispose(); }
        }

        return count;
    }

    private static bool PurgeStandbyList()
    {
        if (!Native.EnablePrivilege("SeProfileSingleProcessPrivilege")) return false;

        var command = Native.MemoryPurgeStandbyList;
        var status = Native.NtSetSystemInformation(
            Native.SystemMemoryListInformation, ref command, sizeof(int));

        if (status != 0)
        {
            // Fall back to the low-priority list, which needs fewer rights.
            command = Native.MemoryPurgeLowPriorityStandbyList;
            status = Native.NtSetSystemInformation(
                Native.SystemMemoryListInformation, ref command, sizeof(int));
        }

        return status == 0;
    }
}
