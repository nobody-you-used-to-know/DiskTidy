using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace DiskTidy.Core;

/// <summary>A program and the folders in which it keeps things it can fetch or build again.</summary>
internal sealed class AppCache
{
    public string Id, Name;
    public readonly List<string> Folders = new();
    /// <summary>Files the program keeps open while it runs.</summary>
    public readonly List<string> LockFiles = new();
    public bool Running => LockFiles.Any(Locks.Busy);
}

/// <summary>
/// Finds web caches by their structure instead of a list of apps. Chrome, Edge, Electron apps, WebView2 apps and CEF
/// launchers all use Chromium's folder names, so apps that didn't exist when this was written are found as well.
/// Only caches: cookies, logins, history, site data and settings live in other folders that are never touched.
/// </summary>
internal static class AppCaches
{
    static readonly HashSet<string> CacheNames = new(StringComparer.OrdinalIgnoreCase)
        { "GPUCache", "Code Cache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "GrShaderCache", "GraphiteDawnCache" };

    static readonly HashSet<string> DontEnter = new(StringComparer.OrdinalIgnoreCase)
        { "Temp", "Packages", "Programs", "Application", "node_modules", "Service Worker", "IndexedDB", "Local Storage", "Extensions", "blob_storage", "WindowsApps", "Package Cache", ".git" };

    static readonly (string id, string name, string folder)[] Chromium =
    {
        ("chrome", "Google Chrome", @"Google\Chrome\User Data"), ("chromebeta", "Google Chrome Beta", @"Google\Chrome Beta\User Data"), ("chromedev", "Google Chrome Dev", @"Google\Chrome Dev\User Data"),
        ("edge", "Microsoft Edge", @"Microsoft\Edge\User Data"), ("edgebeta", "Microsoft Edge Beta", @"Microsoft\Edge Beta\User Data"), ("edgedev", "Microsoft Edge Dev", @"Microsoft\Edge Dev\User Data"),
        ("brave", "Brave", @"BraveSoftware\Brave-Browser\User Data"), ("vivaldi", "Vivaldi", @"Vivaldi\User Data"), ("opera", "Opera", @"Opera Software\Opera Stable"), ("operagx", "Opera GX", @"Opera Software\Opera GX Stable"),
        ("chromium", "Chromium", @"Chromium\User Data"), ("helium", "Helium", @"imput\Helium\User Data"), ("thorium", "Thorium", @"Thorium\User Data"), ("yandex", "Yandex Browser", @"Yandex\YandexBrowser\User Data")
    };

    static readonly (string id, string name, string folder)[] Gecko =
    {
        ("firefox", "Mozilla Firefox", @"Mozilla\Firefox"), ("waterfox", "Waterfox", "Waterfox"), ("librewolf", "LibreWolf", "librewolf"), ("floorp", "Floorp", "Floorp"), ("zen", "Zen Browser", "zen"), ("thunderbird", "Mozilla Thunderbird", "Thunderbird")
    };

    /// <summary>The browsers on this PC. Fast; looks at a handful of fixed places.</summary>
    public static List<(string id, string name)> Browsers() =>
        Chromium.Where(b => Roots(b.folder).Any()).Select(b => (b.id, b.name)).Concat(Gecko.Where(b => Native.FolderExists(Path.Combine(Where.Local, b.folder, "Profiles"))).Select(b => (b.id, b.name))).ToList();

    static IEnumerable<string> Roots(string folder) => new[] { Where.Local, Where.Roaming }.Select(r => Path.Combine(r, folder)).Where(Native.FolderExists);

    public static AppCache Browser(string id)
    {
        foreach (var b in Chromium.Where(b => b.id == id))
        {
            var cache = new AppCache { Id = id, Name = b.name };
            foreach (string root in Roots(b.folder)) { cache.LockFiles.Add(Path.Combine(root, "lockfile")); Search(root, 3, (f, _) => cache.Folders.Add(f)); }
            return cache;
        }
        foreach (var b in Gecko.Where(b => b.id == id))
        {
            var cache = new AppCache { Id = id, Name = b.name };
            string profiles = Path.Combine(Where.Local, b.folder, "Profiles");
            foreach (Entry p in DirReader.List(profiles).Where(p => p.IsDirectory && !p.IsLink))
            {
                cache.LockFiles.Add(Path.Combine(Where.Roaming, b.folder, "Profiles", p.Name, "parent.lock"));
                foreach (string name in new[] { "cache2", "startupCache", "thumbnails", "jumpListCache", "shader-cache", "OfflineCache" })
                    if (Path.Combine(profiles, p.Name, name) is var f && Native.FolderExists(f)) cache.Folders.Add(f);
            }
            return cache;
        }
        return null;
    }

    /// <summary>Every other program with a Chromium-style cache in the user's profile.</summary>
    public static List<AppCache> Apps(string local = null, string roaming = null)
    {
        local ??= Where.Local; roaming ??= Where.Roaming;
        var browsers = new HashSet<string>(Chromium.SelectMany(b => new[] { Path.Combine(local, b.folder), Path.Combine(roaming, b.folder) }), StringComparer.OrdinalIgnoreCase);
        var starts = new List<(string root, string folder)>();
        foreach (string root in new[] { local, roaming })
            starts.AddRange(DirReader.List(root).Where(e => e.IsDirectory && !e.IsLink && !DontEnter.Contains(e.Name)).Select(e => (root, Path.Combine(root, e.Name))));
        string packages = Path.Combine(local, "Packages");
        starts.AddRange(DirReader.List(packages).Where(e => e.IsDirectory && !e.IsLink).Select(e => (packages, Path.Combine(packages, e.Name, "LocalCache"))));

        var found = new ConcurrentBag<(string app, string folder, string parent, string root)>();
        Parallel.ForEach(starts, new ParallelOptions { MaxDegreeOfParallelism = 8 }, s =>
            Search(s.folder, 6, (f, parent) => found.Add((Label(f.Substring(s.root.Length + 1).Split('\\'), s.root == packages), f, parent, s.root)), browsers));

        return found.GroupBy(f => f.app, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase).Select(g =>
        {
            var cache = new AppCache { Id = g.Key, Name = g.Key };
            cache.Folders.AddRange(g.Select(f => f.folder).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
            foreach (string file in g.SelectMany(f => Probes(f.folder, f.parent, f.root)).Distinct(StringComparer.OrdinalIgnoreCase)) if (Native.FileExists(file)) cache.LockFiles.Add(file);
            return cache;
        }).ToList();
    }

    /// <summary>Files that are open while the app runs: Chromium's lock file in a parent folder, and the cache's own index.</summary>
    static IEnumerable<string> Probes(string folder, string parent, string root)
    {
        for (string p = parent; p != null && p.Length > root.Length; p = Path.GetDirectoryName(p)) yield return Path.Combine(p, "lockfile");
        yield return Path.Combine(folder, "index");
        yield return Path.Combine(folder, "data_0");
        yield return Path.Combine(folder, "data_1");
    }

    static string Label(string[] path, bool package)
    {
        string name = Folder(path, package);
        return name.Any(char.IsUpper) ? name : char.ToUpperInvariant(name[0]) + name.Substring(1);     // "discord" is Discord
    }

    static string Folder(string[] path, bool package)
    {
        int i = Array.FindIndex(path, p => p.Equals("User Data", StringComparison.OrdinalIgnoreCase) || p.Equals("EBWebView", StringComparison.OrdinalIgnoreCase));
        if (package) { string n = path[0].Split('_')[0]; int dot = n.IndexOf('.'); return dot > 0 ? n.Substring(dot + 1) : n; }
        if (i > 0) return path[i - 1];
        return path[0].Equals("Microsoft", StringComparison.OrdinalIgnoreCase) && path.Length > 2 ? path[1] : path[0];
    }

    static void Search(string folder, int depth, Action<string, string> found, HashSet<string> skip = null)
    {
        if (skip != null && skip.Contains(folder)) return;
        List<Entry> list = DirReader.List(folder);
        foreach (Entry e in list)
        {
            if (!e.IsDirectory || e.IsLink || e.IsSpecial) continue;
            string path = Path.Combine(folder, e.Name);
            if (CacheNames.Contains(e.Name)) found(path, folder);
            else if (e.Name.Equals("Cache", StringComparison.OrdinalIgnoreCase) && Native.FolderExists(Path.Combine(path, "Cache_Data"))) found(Path.Combine(path, "Cache_Data"), folder);
            else if (depth > 0 && !DontEnter.Contains(e.Name)) Search(path, depth - 1, found, skip);
        }
    }
}
