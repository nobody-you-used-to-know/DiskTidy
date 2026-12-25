using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DiskTidy.Core;

/// <summary>Everything this program knows how to clean on this PC.</summary>
internal static class Catalog
{
    public static readonly string[] Groups = { "windows", "browsers", "apps", "system", "privacy", "personal", "scripts" };

    /// <summary>Windows' plug-ins with our own wording. Any other plug-in Windows registers is listed with Windows' own text.</summary>
    static readonly (string key, string group, bool admin, Level level, bool confirm)[] Handlers =
    {
        ("Internet Cache Files", "windows", false, Level.Recommended, false), ("Offline Pages Files", "windows", false, Level.Thorough, false),
        ("Thumbnail Cache", "windows", false, Level.Thorough, false), ("D3D Shader Cache", "windows", false, Level.Thorough, false),
        ("Temporary Sync Files", "windows", false, Level.Thorough, false), ("Feedback Hub Archive log files", "windows", false, Level.Recommended, false),
        ("Update Cleanup", "system", true, Level.Recommended, false), ("Delivery Optimization Files", "system", true, Level.Recommended, false),
        ("Windows Error Reporting Files", "system", true, Level.Recommended, false), ("Windows Defender", "system", true, Level.Recommended, false),
        ("Setup Log Files", "system", true, Level.Recommended, false), ("Active Setup Temp Folders", "system", true, Level.Recommended, false),
        ("Content Indexer Cleaner", "system", true, Level.Recommended, false), ("Downloaded Program Files", "system", true, Level.Recommended, false),
        ("RetailDemo Offline Content", "system", true, Level.Recommended, false),
        ("System error memory dump files", "system", true, Level.Thorough, false), ("System error minidump files", "system", true, Level.Thorough, false),
        ("Windows Upgrade Log Files", "system", true, Level.Thorough, false), ("Windows Reset Log Files", "system", true, Level.Thorough, false),
        ("Diagnostic Data Viewer database files", "system", true, Level.Thorough, false), ("BranchCache", "system", true, Level.Thorough, false),
        ("Language Pack", "system", true, Level.ByHand, false), ("Device Driver Packages", "system", true, Level.ByHand, true),
        ("Previous Installations", "system", true, Level.ByHand, true), ("Temporary Setup Files", "system", true, Level.ByHand, true),
        ("Upgrade Discarded Files", "system", true, Level.ByHand, true), ("Windows ESD installation files", "system", true, Level.ByHand, true),
        ("Old ChkDsk Files", "system", true, Level.ByHand, true), ("User file versions", "personal", false, Level.ByHand, true),
    };

    /// <summary>Covered by our own items: they keep recent files, skip running programs, or use the Recycle Bin.</summary>
    static readonly string[] Replaced = { "Temporary Files", "Recycle Bin", "DownloadsFolder" };

    static IEnumerable<Spot> Whole(int days, params string[] folders) => folders.Where(f => f != null).Distinct(StringComparer.OrdinalIgnoreCase).Select(f => new Spot { Folder = f, Days = days, Whole = true });
    static IEnumerable<Spot> Files(int days, params string[] folders) => folders.Select(f => new Spot { Folder = f, Days = days });
    static string W(string p) => Path.Combine(Where.Windows, p);
    static string L(string p) => Path.Combine(Where.Local, p);

    /// <summary>One by one, so the details show which log is the big one, and without those that stay.</summary>
    static string[] LogFolders() { HashSet<string> stays = Guard.Stays(W("Logs")); return DirReader.List(W("Logs")).Where(e => e.IsDirectory && !e.IsLink && !stays.Contains(e.Name)).Select(e => W(@"Logs\" + e.Name)).ToArray(); }

    public static List<CleanItem> Build(bool withScripts = true)
    {
        var items = new List<CleanItem>
        {
            new FolderItem { Id = "temp", Group = "windows", Spots = d => Whole(d, Where.Temp, Native.FolderExists(L("Temp")) ? L("Temp") : null) },
            new FolderItem { Id = "crash", Group = "windows", Spots = d => Files(d, L("CrashDumps"), L(@"Microsoft\Windows\WER\ReportArchive"), L(@"Microsoft\Windows\WER\ReportQueue"), L(@"Microsoft\Windows\WER\Temp")) },
            new FolderItem { Id = "store", Group = "windows", Spots = d => DirReader.List(L("Packages")).Where(e => e.IsDirectory && !e.IsLink).SelectMany(e => Files(d, L($@"Packages\{e.Name}\TempState"), L($@"Packages\{e.Name}\AC\Temp"), L($@"Packages\{e.Name}\AC\INetCache"))) },
            new ActionItem { Id = "bin", Group = "windows", Level = Level.ByHand, Confirm = true, Look = Actions.BinSize, Do = Actions.EmptyBin },
        };
        items.AddRange(AppCaches.Browsers().Select(b => new AppCacheItem { Id = "browser:" + b.id, Group = "browsers", Name = b.name, Find = () => new List<AppCache> { AppCaches.Browser(b.id) } }));
        items.Add(new AppCacheItem { Id = "apps", Group = "apps", Find = () => AppCaches.Apps() });
        items.Add(new FolderItem { Id = "shader", Group = "apps", Level = Level.Thorough, Spots = _ => Files(0, L(@"NVIDIA\DXCache"), L(@"NVIDIA\GLCache"), L(@"AMD\DxCache"), L(@"AMD\DxcCache"), L(@"AMD\VkCache"), L(@"AMD\GLCache"), L(@"Intel\ShaderCache"), Path.Combine(Where.Profile, @"AppData\LocalLow\Intel\ShaderCache"), Path.Combine(Where.Profile, @"AppData\LocalLow\NVIDIA\PerDriverVersion\DXCache")) });
        items.Add(new FolderItem { Id = "dev", Group = "apps", Level = Level.Thorough, Spots = _ => Files(0, L(@"npm-cache\_cacache"), L(@"pip\Cache"), L(@"NuGet\v3-cache"), L(@"NuGet\plugins-cache"), L(@"Yarn\Cache")).Append(new Spot { Folder = L(@"uv\cache"), RunsPrograms = true }) });

        items.Add(new FolderItem { Id = "systemp", Group = "system", Admin = true, Spots = d => Whole(d, W("Temp"), W("SystemTemp"), W(@"System32\config\systemprofile\AppData\Local\Temp"), W(@"ServiceProfiles\LocalService\AppData\Local\Temp"), W(@"ServiceProfiles\NetworkService\AppData\Local\Temp")) });
        items.Add(new FolderItem { Id = "syslogs", Group = "system", Admin = true, Spots = d => Files(d, W(@"System32\LogFiles"), W("Debug")).Concat(Files(d, LogFolders()))
            .Concat(new[] { new Spot { Folder = W("Logs"), Recurse = false, Days = d }, new Spot { Folder = Where.Windows.TrimEnd('\\'), Pattern = new Wildcard("*.log"), Recurse = false, Days = d } }) });
        items.Add(new FolderItem { Id = "kerneldumps", Group = "system", Admin = true, Level = Level.Thorough, Spots = _ => Files(0, W("LiveKernelReports")) });
        items.Add(new FolderItem { Id = "wudownload", Group = "system", Admin = true, Level = Level.Thorough, Services = new[] { "wuauserv", "bits", "dosvc" }, Spots = _ => Files(0, W(@"SoftwareDistribution\Download")) });

        var installed = new HashSet<string>(WindowsHandler.Installed(), StringComparer.OrdinalIgnoreCase);
        foreach (var h in Handlers.Where(h => installed.Remove(h.key)))
            items.Add(new HandlerItem { Id = "win:" + h.key, Key = h.key, Known = true, Group = h.group, Admin = h.admin, Hosted = true, Level = h.level, Confirm = h.confirm, Slow = h.key == Updates.Key });
        foreach (string key in installed.Except(Replaced, StringComparer.OrdinalIgnoreCase).OrderBy(k => k))
            items.Add(new HandlerItem { Id = "win:" + key, Key = key, Group = "system", Admin = true, Hosted = true, Level = Level.ByHand, Confirm = true });

        items.Add(new FolderItem { Id = "prefetch", Group = "system", Admin = true, Level = Level.ByHand, Spots = _ => new[] { new Spot { Folder = W("Prefetch"), Pattern = new Wildcard("*.pf"), Recurse = false } } });
        items.Add(new FolderItem { Id = "print", Group = "system", Admin = true, Level = Level.ByHand, Services = new[] { "Spooler" }, Spots = _ => Files(0, W(@"System32\spool\PRINTERS")) });

        items.Add(new FolderItem { Id = "recent", Group = "privacy", Level = Level.ByHand, FreesSpace = false, Spots = _ => new[] { new Spot { Folder = Path.Combine(Where.Roaming, @"Microsoft\Windows\Recent"), Pattern = new Wildcard("*.lnk"), Recurse = false } } });
        items.Add(new ActionItem { Id = "run", Group = "privacy", Level = Level.ByHand, FreesSpace = false, Look = Actions.RunHistory, Do = Actions.ClearRunHistory });
        items.Add(new ActionItem { Id = "clipboard", Group = "privacy", Level = Level.ByHand, FreesSpace = false, Look = Actions.ClipboardFilled, Do = Actions.ClearClipboard });
        items.Add(new ActionItem { Id = "dns", Group = "privacy", Level = Level.ByHand, FreesSpace = false, Look = _ => new ScanOutcome { State = ScanState.Ready, Files = 1 }, Do = Actions.FlushDns });
        items.Add(new ActionItem { Id = "downloads", Group = "personal", Level = Level.ByHand, Confirm = true, ViaBin = true, Look = Actions.OldDownloads, Do = Actions.RecycleDownloads });

        if (withScripts) items.AddRange(Scripts());
        return items.OrderBy(i => Array.IndexOf(Groups, i.Group)).ToList();
    }

    public static IEnumerable<ScriptItem> Scripts()
    {
        if (!Directory.Exists(Settings.ScriptFolder)) yield break;
        foreach (string file in Directory.GetFiles(Settings.ScriptFolder, "*.csc").OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase))
        {
            CleanScript s = null;
            try { s = CleanScript.Load(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (s != null) yield return new ScriptItem(s);
        }
    }

    /// <summary>The ids a preset ticks.</summary>
    public static HashSet<string> Preset(IEnumerable<CleanItem> items, Level upTo) => new(items.Where(i => i.Level <= upTo && i.Level != Level.ByHand).Select(i => i.Id), StringComparer.OrdinalIgnoreCase);
}
