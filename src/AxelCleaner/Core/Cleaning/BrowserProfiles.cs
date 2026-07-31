using System.IO;
using AxelCleaner.Core.Infrastructure;

namespace AxelCleaner.Core.Cleaning;

/// <summary>Locates installed browsers and expands their per-profile cache folders.</summary>
public static class BrowserProfiles
{
    /// <summary>Every Chromium "User Data" root present on the machine.</summary>
    public static IEnumerable<(string Browser, string Root)> ChromiumRoots()
    {
        var l = Paths.LocalAppData;
        var r = Paths.RoamingAppData;

        var candidates = new (string Name, string Path)[]
        {
            ("Google Chrome",     Path.Combine(l, "Google", "Chrome", "User Data")),
            ("Chrome Beta",       Path.Combine(l, "Google", "Chrome Beta", "User Data")),
            ("Chrome Dev",        Path.Combine(l, "Google", "Chrome Dev", "User Data")),
            ("Chrome Canary",     Path.Combine(l, "Google", "Chrome SxS", "User Data")),
            ("Microsoft Edge",    Path.Combine(l, "Microsoft", "Edge", "User Data")),
            ("Edge Beta",         Path.Combine(l, "Microsoft", "Edge Beta", "User Data")),
            ("Edge Dev",          Path.Combine(l, "Microsoft", "Edge Dev", "User Data")),
            ("Brave",             Path.Combine(l, "BraveSoftware", "Brave-Browser", "User Data")),
            ("Vivaldi",           Path.Combine(l, "Vivaldi", "User Data")),
            ("Yandex Browser",    Path.Combine(l, "Yandex", "YandexBrowser", "User Data")),
            ("Chromium",          Path.Combine(l, "Chromium", "User Data")),
            ("Thorium",           Path.Combine(l, "Thorium", "User Data")),
            ("Opera",             Path.Combine(r, "Opera Software", "Opera Stable")),
            ("Opera GX",          Path.Combine(r, "Opera Software", "Opera GX Stable")),
            ("Opera Crypto",      Path.Combine(r, "Opera Software", "Opera Crypto Stable")),
        };

        foreach (var c in candidates)
            if (Directory.Exists(c.Path))
                yield return (c.Name, c.Path);
    }

    /// <summary>
    /// Profile directories inside a Chromium root. Opera keeps its profile at the root
    /// itself; Chrome/Edge use Default, Profile 1, Profile 2…
    /// </summary>
    public static IEnumerable<string> ProfileDirs(string root)
    {
        var any = false;

        foreach (var dir in SafeDirs(root))
        {
            var name = Path.GetFileName(dir);
            if (name.Equals("Default", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Guest Profile", StringComparison.OrdinalIgnoreCase)
                || name.Equals("System Profile", StringComparison.OrdinalIgnoreCase))
            {
                any = true;
                yield return dir;
            }
        }

        // Opera-style single-profile layout.
        if (!any && File.Exists(Path.Combine(root, "Preferences")))
            yield return root;
    }

    private static readonly string[] CacheFolders =
    {
        "Cache", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache",
        "GrShaderCache", "ShaderCache", "Media Cache", "Application Cache", "File System",
        Path.Combine("Service Worker", "CacheStorage"),
        Path.Combine("Service Worker", "ScriptCache"),
        Path.Combine("Storage", "ext"),
        "GPUCache_Data", "Crashpad",
    };

    /// <summary>Cache directories across every installed Chromium browser and profile.</summary>
    public static IEnumerable<PathRule> ChromiumCacheRules()
    {
        foreach (var (_, root) in ChromiumRoots())
        {
            foreach (var folder in new[] { "ShaderCache", "GrShaderCache", "GraphiteDawnCache", "component_crx_cache" })
            {
                var p = Path.Combine(root, folder);
                if (Directory.Exists(p)) yield return new PathRule { Root = p };
            }

            foreach (var profile in ProfileDirs(root))
            {
                foreach (var folder in CacheFolders)
                {
                    var p = Path.Combine(profile, folder);
                    if (Directory.Exists(p)) yield return new PathRule { Root = p };
                }
            }
        }
    }

    /// <summary>Browsing history, download lists and site databases. Destructive on purpose.</summary>
    public static IEnumerable<PathRule> ChromiumHistoryRules()
    {
        var names = new[]
        {
            "History", "History-journal", "Visited Links", "Top Sites", "Top Sites-journal",
            "Shortcuts", "Shortcuts-journal", "Favicons", "Favicons-journal",
            "Network Action Predictor", "Network Persistent State"
        };

        foreach (var (_, root) in ChromiumRoots())
            foreach (var profile in ProfileDirs(root))
                foreach (var n in names)
                    if (File.Exists(Path.Combine(profile, n)))
                        yield return new PathRule { Root = profile, Pattern = n, Recursive = false, PruneEmptyDirectories = false };
    }

    /// <summary>Cookies and site storage — logs you out everywhere.</summary>
    public static IEnumerable<PathRule> ChromiumCookieRules()
    {
        foreach (var (_, root) in ChromiumRoots())
        {
            foreach (var profile in ProfileDirs(root))
            {
                var network = Path.Combine(profile, "Network");
                if (Directory.Exists(network))
                {
                    foreach (var n in new[] { "Cookies", "Cookies-journal" })
                        if (File.Exists(Path.Combine(network, n)))
                            yield return new PathRule { Root = network, Pattern = n, Recursive = false, PruneEmptyDirectories = false };
                }

                foreach (var folder in new[] { "Local Storage", "Session Storage", "IndexedDB", "Sessions" })
                {
                    var p = Path.Combine(profile, folder);
                    if (Directory.Exists(p)) yield return new PathRule { Root = p };
                }
            }
        }
    }

    // ── Firefox family ────────────────────────────────────────────
    public static IEnumerable<(string Browser, string ProfileRoot, string LocalRoot)> GeckoRoots()
    {
        var candidates = new (string Name, string Roaming, string Local)[]
        {
            ("Mozilla Firefox", Path.Combine(Paths.RoamingAppData, "Mozilla", "Firefox", "Profiles"),
                                Path.Combine(Paths.LocalAppData, "Mozilla", "Firefox", "Profiles")),
            ("Waterfox",        Path.Combine(Paths.RoamingAppData, "Waterfox", "Profiles"),
                                Path.Combine(Paths.LocalAppData, "Waterfox", "Profiles")),
            ("LibreWolf",       Path.Combine(Paths.RoamingAppData, "librewolf", "Profiles"),
                                Path.Combine(Paths.LocalAppData, "librewolf", "Profiles")),
            ("Tor Browser",     Path.Combine(Paths.RoamingAppData, "TorProject", "Firefox", "Profiles"),
                                Path.Combine(Paths.LocalAppData, "TorProject", "Firefox", "Profiles")),
        };

        foreach (var c in candidates)
            if (Directory.Exists(c.Roaming) || Directory.Exists(c.Local))
                yield return (c.Name, c.Roaming, c.Local);
    }

    public static IEnumerable<PathRule> GeckoCacheRules()
    {
        foreach (var (_, roaming, local) in GeckoRoots())
        {
            foreach (var profile in SafeDirs(local))
            {
                foreach (var folder in new[] { "cache2", "startupCache", "thumbnails", "shader-cache", "jumpListCache", "OfflineCache" })
                {
                    var p = Path.Combine(profile, folder);
                    if (Directory.Exists(p)) yield return new PathRule { Root = p };
                }
            }

            foreach (var profile in SafeDirs(roaming))
            {
                foreach (var folder in new[] { "minidumps", "crashes", "datareporting" })
                {
                    var p = Path.Combine(profile, folder);
                    if (Directory.Exists(p)) yield return new PathRule { Root = p };
                }
            }
        }
    }

    public static IEnumerable<PathRule> GeckoHistoryRules()
    {
        foreach (var (_, roaming, _) in GeckoRoots())
            foreach (var profile in SafeDirs(roaming))
                foreach (var n in new[] { "places.sqlite-wal", "places.sqlite-shm", "sessionstore.jsonlz4", "recovery.jsonlz4" })
                    if (File.Exists(Path.Combine(profile, n)))
                        yield return new PathRule { Root = profile, Pattern = n, Recursive = false, PruneEmptyDirectories = false };
    }

    private static IEnumerable<string> SafeDirs(string root)
    {
        if (!Directory.Exists(root)) yield break;
        string[] dirs;
        try { dirs = Directory.GetDirectories(root); } catch { yield break; }
        foreach (var d in dirs) yield return d;
    }
}
