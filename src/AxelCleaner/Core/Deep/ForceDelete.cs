using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using AxelCleaner.Core.Infrastructure;

namespace AxelCleaner.Core.Deep;

public enum ForceResult { Deleted, ScheduledForReboot, Blocked }

public sealed record ForceOutcome(ForceResult Result, string Detail, long Bytes, IReadOnlyList<string> Holders);

/// <summary>
/// Removes files that ordinary deletion refuses to touch: paths over 260 characters,
/// reserved device names, read-only or system attributes, broken ACLs, and files held
/// open by a running process.
/// </summary>
public static class ForceDelete
{
    /// <summary>Prefix that bypasses Win32 path parsing entirely — long paths and CON/LPT1 included.</summary>
    private static string Extended(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path[2..];
        return @"\\?\" + path;
    }

    public static ForceOutcome DeleteFile(string path, bool allowReboot = true)
    {
        long size = 0;
        try { size = new FileInfo(path).Length; } catch { }

        // 1 — plain delete.
        if (TryDelete(path)) return new ForceOutcome(ForceResult.Deleted, "обычное удаление", size, Array.Empty<string>());

        // 2 — strip attributes that block removal.
        try
        {
            File.SetAttributes(Extended(path), FileAttributes.Normal);
            if (TryDelete(path)) return new ForceOutcome(ForceResult.Deleted, "после сброса атрибутов", size, Array.Empty<string>());
        }
        catch { }

        // 3 — take ownership and grant ourselves full control.
        if (TakeOwnership(path))
        {
            try { File.SetAttributes(Extended(path), FileAttributes.Normal); } catch { }
            if (TryDelete(path))
                return new ForceOutcome(ForceResult.Deleted, "после взятия владения", size, Array.Empty<string>());
        }

        // 4 — someone is holding it open. Say who.
        var holders = Native.ProcessesLocking(path);

        if (allowReboot && Native.DeleteOnReboot(Extended(path)))
            return new ForceOutcome(ForceResult.ScheduledForReboot,
                holders.Count > 0 ? "занят: " + string.Join(", ", holders.Take(3)) : "занят системой",
                size, holders);

        return new ForceOutcome(ForceResult.Blocked,
            holders.Count > 0 ? "держат: " + string.Join(", ", holders.Take(3)) : "доступ запрещён",
            size, holders);
    }

    public static ForceOutcome DeleteDirectory(string path, bool allowReboot = true)
    {
        long size = 0;
        var blocked = 0;
        var scheduled = 0;
        var holders = new List<string>();

        // Files first, deepest last — a directory only goes when it is empty.
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                var r = DeleteFile(file, allowReboot);
                size += r.Bytes;
                if (r.Result == ForceResult.Blocked) blocked++;
                if (r.Result == ForceResult.ScheduledForReboot) scheduled++;
                foreach (var h in r.Holders) if (!holders.Contains(h)) holders.Add(h);
            }
        }
        catch (Exception ex) { Log.Trace($"{path}: {ex.Message}"); }

        // Deepest directories first.
        try
        {
            var dirs = Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories)
                                .OrderByDescending(d => d.Length)
                                .ToList();

            foreach (var d in dirs)
            {
                try { Directory.Delete(Extended(d), false); }
                catch { TakeOwnership(d); try { Directory.Delete(Extended(d), false); } catch { } }
            }

            Directory.Delete(Extended(path), true);
        }
        catch { /* leftovers stay */ }

        if (Directory.Exists(path))
        {
            return blocked > 0 || scheduled > 0
                ? new ForceOutcome(scheduled > 0 ? ForceResult.ScheduledForReboot : ForceResult.Blocked,
                    $"осталось файлов: {blocked}, отложено до перезагрузки: {scheduled}", size, holders)
                : new ForceOutcome(ForceResult.Blocked, "каталог не удалось удалить", size, holders);
        }

        return new ForceOutcome(ForceResult.Deleted, $"удалено, {Humanize.Bytes(size)}", size, holders);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(Extended(path));
            return !File.Exists(Extended(path));
        }
        catch { return false; }
    }

    /// <summary>
    /// Grants the Administrators group ownership and full control. Needed for files whose
    /// ACL denies everyone, which is how a lot of malware leftovers and broken installers behave.
    /// </summary>
    private static bool TakeOwnership(string path)
    {
        if (!Native.EnablePrivilege("SeTakeOwnershipPrivilege")) return false;
        Native.EnablePrivilege("SeRestorePrivilege");

        try
        {
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var isDirectory = Directory.Exists(path);

            if (isDirectory)
            {
                var di = new DirectoryInfo(Extended(path));
                var sec = new DirectorySecurity();
                sec.SetOwner(admins);
                di.SetAccessControl(sec);

                sec = di.GetAccessControl();
                sec.AddAccessRule(new FileSystemAccessRule(
                    admins, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                di.SetAccessControl(sec);
            }
            else
            {
                var fi = new FileInfo(Extended(path));
                var sec = new FileSecurity();
                sec.SetOwner(admins);
                fi.SetAccessControl(sec);

                sec = fi.GetAccessControl();
                sec.AddAccessRule(new FileSystemAccessRule(
                    admins, FileSystemRights.FullControl, AccessControlType.Allow));
                fi.SetAccessControl(sec);
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Trace($"Взятие владения {path}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Creates a hard link, used by the duplicate finder instead of deleting.</summary>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string linkName, string existingFileName, IntPtr securityAttributes);

    public static bool CreateHardLink(string linkPath, string targetPath)
    {
        try { return CreateHardLinkW(Extended(linkPath), Extended(targetPath), IntPtr.Zero); }
        catch { return false; }
    }
}
