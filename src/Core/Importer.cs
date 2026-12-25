using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DiskTidy.Core;

/// <summary>Takes over the scripts and the selection of an existing Cleanmgr+. Only reads from its folder.</summary>
internal static class Importer
{
    public sealed class Outcome { public int Copied; public bool Selection; public readonly List<string> Risky = new(), Own = new(); }

    /// <summary>The 27 entries of the "Windows=" setting in the order in which Cleanmgr+ stores them, and what does that job here.</summary>
    static readonly string[][] WindowsItems =
    {
        new[] { "win:Update Cleanup" }, new[] { "win:Update Cleanup" }, new[] { "win:Downloaded Program Files" }, new[] { "win:Internet Cache Files" }, new[] { "win:D3D Shader Cache", "shader" },
        new[] { "win:Delivery Optimization Files" }, new[] { "bin" }, new[] { "temp", "store", "systemp", "syslogs" }, new[] { "win:Thumbnail Cache" }, new string[0], new[] { "win:Offline Pages Files" }, new string[0],
        new[] { "clipboard" }, new[] { "prefetch" }, new[] { "recent" }, new[] { "run" }, new string[0], new[] { "dns" }, new[] { "win:BranchCache" }, new[] { "print" }, new[] { "win:Active Setup Temp Folders" },
        new[] { "win:Windows Upgrade Log Files", "win:Setup Log Files" }, new[] { "win:System error memory dump files", "win:System error minidump files" }, new[] { "win:Windows Error Reporting Files", "crash" }, new[] { "win:Windows Error Reporting Files", "crash" },
        new string[0], new string[0]                                           // hibernation file and compression are on the "Save more space" page
    };

    /// <summary>Scripts for which there is an item of our own that does the same with fewer side effects.</summary>
    static readonly Dictionary<string, string> Replaced = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Google Chrome Cache"] = "browser:chrome", ["Microsoft Edge Cache"] = "browser:edge", ["Mozilla Firefox Cache"] = "browser:firefox", ["Opera Cache"] = "browser:opera", ["Vivaldi Cache"] = "browser:vivaldi", ["Waterfox Cache"] = "browser:waterfox",
        ["Windows Error Reporting"] = "win:Windows Error Reporting Files", ["Windows Defender"] = "win:Windows Defender"
    };

    /// <summary>Scripts that remove restore points, personal files, logins or history. A tick from long ago isn't enough for those.</summary>
    static bool Risky(CleanScript s) => s.Steps.Any(x => x.Verdict != Verdict.Refused &&
        ((x.Folder != null && Where.Personal.Any(p => x.Folder.Equals(p.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))) || (x.Verb == Verb.Exec && x.Argument.IndexOf("delete shadows", StringComparison.OrdinalIgnoreCase) >= 0)
        || (x.Deletes && x.Pattern != null && new[] { "Cookies", "Web Data", "Login Data", "History" }.Any(n => x.Pattern.Text.StartsWith(n, StringComparison.OrdinalIgnoreCase)))));

    public static int Copy(IEnumerable<string> files)
    {
        Directory.CreateDirectory(Settings.ScriptFolder); int n = 0;
        foreach (string f in files) { string to = Path.Combine(Settings.ScriptFolder, Path.GetFileName(f)); if (!Path.GetFullPath(f).Equals(Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase)) File.Copy(f, to, true); n++; }
        return n;
    }

    /// <summary><paramref name="file"/> is Cleanmgr+.exe or its ini. Null if there are no scripts or settings near it.</summary>
    public static Outcome TakeOver(string file, IEnumerable<CleanItem> items)
    {
        string root = Path.GetDirectoryName(Path.GetFullPath(file));
        if (Path.GetFileName(root).Equals("bin", StringComparison.OrdinalIgnoreCase)) root = Path.GetDirectoryName(root);
        string folder = Path.Combine(root, "scripts"), ini = Path.Combine(root, "bin", "cleanmgr+.ini");
        string[] files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.csc").OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).ToArray() : new string[0];
        if (files.Length == 0 && !File.Exists(ini)) return null;

        var o = new Outcome { Copied = Copy(files) }; int[] scripts = null, windows = null;
        if (File.Exists(ini))
            foreach (string line in CleanScript.Decode(File.ReadAllBytes(ini)).Split('\n'))
            {
                int eq = line.IndexOf('='); if (eq < 0) continue;
                string key = line.Substring(0, eq).Trim(); if (key is not ("Scripts" or "Windows")) continue;
                int[] ticks = line.Substring(eq + 1).Split(new[] { ',', ';', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(v => int.TryParse(v.Trim(), out int n) ? n : 0).ToArray();
                if (key == "Scripts") scripts = ticks; else windows = ticks;
            }
        // If the lists don't have the known length, we can't tell which tick belongs to what, so nothing is guessed.
        if (scripts?.Length != files.Length) scripts = null;
        if (windows?.Length != WindowsItems.Length) windows = null;
        if (scripts == null && windows == null) return o;

        o.Selection = true; var known = new HashSet<string>(items.Select(i => i.Id), StringComparer.OrdinalIgnoreCase); var pick = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; windows != null && i < windows.Length; i++) if (windows[i] != 0) pick.UnionWith(WindowsItems[i].Where(known.Contains));
        if (windows == null) pick.UnionWith(Settings.Selection ?? Catalog.Preset(items, Level.Recommended));
        for (int i = 0; scripts != null && i < files.Length; i++)
        {
            if (scripts[i] == 0) continue;
            string name = Path.GetFileNameWithoutExtension(files[i]); CleanScript s = CleanScript.Load(files[i]);
            if (Risky(s)) o.Risky.Add(s.Title);
            else if (Replaced.TryGetValue(name, out string own)) { o.Own.Add(s.Title); if (known.Contains(own)) pick.Add(own); }
            else pick.Add("script:" + Path.GetFileName(files[i]));
        }
        Settings.Selection = pick; Settings.Save();
        return o;
    }
}
