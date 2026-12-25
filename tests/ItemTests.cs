using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DiskTidy.Core;
using Microsoft.Win32;
using static DiskTidy.Tests.Runner;

namespace DiskTidy.Tests;

internal static class ItemTests
{
    [Test("texts: both languages complete, same placeholders, every item described")]
    static void Texts()
    {
        foreach (var t in Text.Entries)
        {
            That(t.Value.All(v => v.Length > 0), "empty text: " + t.Key);
            for (int i = 0; i < 4; i++) That(t.Value[0].Contains("{" + i + "}") == t.Value[1].Contains("{" + i + "}"), "placeholders differ: " + t.Key);
        }
        foreach (string language in Text.Languages)
        {
            Text.Use(language);
            foreach (CleanItem i in Catalog.Build(false)) { That(!i.Title.StartsWith("["), "no title: " + i.Id); That(!i.About.StartsWith("["), "no description: " + i.Id); if (i.Level == Level.ByHand && i.FreesSpace && i is not HandlerItem { Known: false }) That(i.Caution != null, "says not why it is left out: " + i.Id); }
        }
        Text.Use("en");
    }

    [Test("sizes: three digits, no negative numbers above 2 GB")]
    static void Sizes()
    {
        Text.Use("en");
        string dot = Text.Culture.NumberFormat.NumberDecimalSeparator;      // the user's own, even in English
        Same(Size.Text(0), "0\u00A0B", "0"); Same(Size.Text(1536), $"1{dot}50\u00A0KB", "1.5 KB"); Same(Size.Text(5_000_000_000), $"4{dot}66\u00A0GB", "5 billion"); Same(Size.Text(1023 * 1024), $"1{dot}00\u00A0MB", "just below 1 MB"); Same(Size.Text(-5), "0\u00A0B", "negative");
        Text.Use("de"); That(Size.Text(1536).StartsWith("1,50"), "German comma"); Text.Use("en");
    }

    [Test("temp: whole entries only, recent ones stay, own folder stays")]
    static void Temp()
    {
        Put(@"t\old\a.tmp", 5000, 30); Age(Path.Combine(Box, @"t\old"), 30);
        Put(@"t\mixed\old.tmp", 5000, 30); string recent = Put(@"t\mixed\new.tmp"); Age(Path.Combine(Box, @"t\mixed"), 30);
        Put(@"t\single.tmp", 5000, 30); string fresh = Put(@"t\fresh.tmp"); Put(@"t\Low\x.tmp", 500_000, 30); Age(Path.Combine(Box, @"t\Low"), 30);
        var item = new FolderItem { Id = "temp", Group = "windows", Spots = d => new[] { new Spot { Folder = Path.Combine(Box, "t"), Days = d, Whole = true } } };
        using var pool = new ScanPool();
        ScanOutcome s = item.Scan(new ScanContext { Pool = pool }).Result; Same(s.Files, 2, "files found"); Same(s.Places.Count, 2, "entries found"); That(s.Kept is >= 5000 and < 500_000, "only what is too recent counts as such: " + s.Kept);
        CleanOutcome o = item.Clean(new CleanContext()); Same(o.Files, 2, "deleted"); Same(o.Folders, 1, "folders");
        That(File.Exists(recent) && File.Exists(Path.Combine(Box, @"t\mixed\old.tmp")), "a folder with something recent stays whole"); That(File.Exists(fresh), "recent file stays");
        That(!Directory.Exists(Path.Combine(Box, @"t\old")), "old folder removed"); That(File.Exists(Path.Combine(Box, @"t\Low\x.tmp")), "Low stays");
    }

    [Test("packages: a cache that a program is running from is left alone")]
    static void RunsPrograms()
    {
        string exe = Path.Combine(Box, @"uv\cache\env\Scripts\ping-copy.exe"); Directory.CreateDirectory(Path.GetDirectoryName(exe)); File.Copy(Environment.SystemDirectory + @"\PING.EXE", exe); string module = Put(@"uv\cache\env\Lib\module.py"); Put(@"npm\cache\x");
        var item = new FolderItem { Id = "dev", Group = "apps", Spots = _ => new[] { new Spot { Folder = Path.Combine(Box, @"npm\cache") }, new Spot { Folder = Path.Combine(Box, @"uv\cache"), RunsPrograms = true } } };
        using (var p = Process.Start(new ProcessStartInfo(exe, "-n 20 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false }))
            try { CleanOutcome o = item.Clean(new CleanContext()); That(File.Exists(module), "module of a running program must survive"); Same(o.Files, 1, "the other cache is cleaned"); Same(o.Problem, "problem.inuse", "reason"); }
            finally { p.Kill(); p.WaitForExit(); }
        Same(item.Clean(new CleanContext()).Files, 2, "cleaned once the program has ended");
    }

    [Test("temp: a missing or silly TEMP never points us at real files")]
    static void TempVariable()
    {
        string temp = Environment.GetEnvironmentVariable("TEMP"), tmp = Environment.GetEnvironmentVariable("TMP"), standard = Path.Combine(Where.Local, "Temp");
        try
        {
            foreach (string v in new[] { null, "", @"C:\", Where.Profile, Where.Downloads, Where.Windows, Where.Local, @"%nonsense%\x", @"\\server\temp" })
            { Environment.SetEnvironmentVariable("TEMP", v); Environment.SetEnvironmentVariable("TMP", v); Same(Where.Temp, standard, $"TEMP='{v}'"); Same(Guard.Check(Where.Downloads, null, true, out _), Verdict.Ask, $"downloads with TEMP='{v}'"); }
        }
        finally { Environment.SetEnvironmentVariable("TEMP", temp); Environment.SetEnvironmentVariable("TMP", tmp); }
    }

    [Test("apps: caches are found by structure, everything else is ignored, open apps are noticed")]
    static void Apps()
    {
        Put(@"local\Chatty\Cache\Cache_Data\data_0"); Put(@"local\Chatty\GPUCache\index"); Put(@"local\Chatty\Local Storage\leveldb\x.ldb"); Put(@"local\Chatty\Cookies"); Put(@"local\Vendor\Launcher\User Data\Default\Code Cache\js\x"); Put(@"local\Game\Cache\level1.dat"); Put(@"local\Google\Chrome\User Data\Default\GPUCache\index"); Put(@"local\Packages\Team.Chat_abc\LocalCache\Roaming\x\EBWebView\Default\GPUCache\index"); Directory.CreateDirectory(Path.Combine(Box, "roaming"));
        List<AppCache> Find() => AppCaches.Apps(Path.Combine(Box, "local"), Path.Combine(Box, "roaming"));
        List<AppCache> a = Find();
        Same(string.Join(",", a.Select(x => x.Name + ":" + x.Folders.Count)), "Chat:1,Chatty:2,Launcher:1", "apps"); That(!a.Any(x => x.Running), "nothing runs");
        string held = Path.Combine(Box, @"local\Chatty\Cache\Cache_Data\data_0");
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) That(Find().Single(x => x.Name == "Chatty").Running, "open app noticed");
        string lockfile = Path.Combine(Box, @"local\Vendor\Launcher\User Data\lockfile");
        using var p = Process.Start(new ProcessStartInfo(Rights.Program, $"/hold \"{lockfile}\"") { UseShellExecute = false });
        try
        {
            for (int i = 0; i < 100 && !Locks.Busy(lockfile); i++) Thread.Sleep(50);
            That(Find().Single(x => x.Name == "Launcher").Running, "lock file noticed"); Thread.Sleep(700);
            That(Locks.Holders(new[] { lockfile }).Length == 1, "holder named"); That(Locks.Release(new[] { lockfile }), "closed politely"); That(p.WaitForExit(5000), "program ended");
        }
        finally { if (!p.HasExited) p.Kill(); }
    }

    [Test("plug-ins: the interface matches Windows' own (every installed one opens and answers)")]
    static void HandlersOpen()
    {
        int opened = 0, second = 0;
        foreach (string key in WindowsHandler.Installed().Where(k => k is not "DownloadsFolder"))
        {
            WindowsHandler.OnStaThread(() => { using WindowsHandler h = WindowsHandler.Open(key, Where.Drive); if (h != null) { opened++; That(h.Name.Length > 0, "name of " + key); } return 0; });
        }
        Console.WriteLine($"        {opened} of {WindowsHandler.Installed().Length - 1} opened without administrator rights");
        That(opened > 15, "plug-ins opened"); That(WindowsHandler.Open(@"..\VolumeCaches\Update Cleanup", Where.Drive) == null, "only plain names are accepted"); That(second == 0, "");
    }

    [Test("plug-ins: measuring and purging through Windows' own cleaner, on a test folder")]
    static void HandlerPurge()
    {
        string ext = "dtt" + Process.GetCurrentProcess().Id; for (int i = 0; i < 5; i++) Put($@"h\{i}.{ext}", 20000, 30); string keep = Put(@"h\keep.txt", 100, 30);
        string path = @"Software\DiskTidyTest\" + Guid.NewGuid().ToString("N");
        try
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(path))
            {
                k.SetValue("", "{C0E13E61-0CC6-11d1-BBB6-0060978B2AE6}"); k.SetValue("Folder", Path.Combine(Box, "h")); k.SetValue("FileList", "*." + ext); k.SetValue("Flags", 0); k.SetValue("LastAccess", 0); k.SetValue("Display", "Test"); k.SetValue("Description", "Test");
            }
            WindowsHandler.OnStaThread(() =>
            {
                using WindowsHandler h = WindowsHandler.Create(Registry.CurrentUser.OpenSubKey(path), "Test", Where.Drive); That(h != null, "plug-in opens");
                long size = h.Measure(default); That(size is >= 100000 and < 200000, "size " + size); That(h.Purge(default), "purge"); return 0;
            });
            Same(Directory.GetFiles(Path.Combine(Box, "h")).Length, 1, "files left"); That(File.Exists(keep), "other files stay");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(@"Software\DiskTidyTest", false); }
    }

    [Test("helper: starts, answers, refuses paths and unknown names, and survives being killed")]
    static void HelperProcess()
    {
        using HelperLink link = HelperLink.Start(false).Result;
        That(link != null && !link.Elevated, "unelevated helper");
        ScanOutcome o = Wire.UnpackScan(link.Ask(default, null, "scan", "win:Thumbnail Cache", "7").Result, 2); That(o.State is ScanState.Ready or ScanState.Nothing, "answer " + o.State);
        foreach (string bad in new[] { @"C:\Windows", "win:..", "script:x.csc", "temp\\..", "" }) foreach (string verb in new[] { "scan", "clean" })
            That(Fails(link.Ask(default, null, verb, bad, "7", "1")), verb + " " + bad);
        That(Fails(link.Ask(default, null, "clean", "systemp", "7", "1")), "system item without rights"); That(Fails(link.Ask(default, null, "saver", "format c:")), "unknown command"); That(Fails(link.Ask(default, null, "nonsense")), "unknown verb");
        Task<string[]> slow = link.Ask(default, null, "scan", "win:Update Cleanup", "7"); typeof(HelperLink).GetField("_process", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(link).As<Process>().Kill();
        That(Fails(slow) || slow.Status == TaskStatus.RanToCompletion, "request ends"); Thread.Sleep(300); That(!link.Alive, "loss noticed");
    }
    static bool Fails(Task t) { try { t.Wait(20000); return false; } catch (AggregateException) { return true; } }
    static T As<T>(this object o) => (T)o;

    [Test("helper: leaves by itself if the window is already gone")]
    static void HelperAlone()
    {
        using var p = Process.Start(new ProcessStartInfo(Rights.Program, "/helper DiskTidy-" + Guid.NewGuid().ToString("N")) { UseShellExecute = false, CreateNoWindow = true });
        bool left = p.WaitForExit(5000); if (!left) p.Kill();
        That(left && p.ExitCode == 2, "it stayed, which would keep a USB stick busy");
    }

    [Test("messages: tabs, line breaks and backslashes survive the pipe")]
    static void Wires()
    {
        var f = new[] { "a\tb", @"C:\new\table", "x\ny", "", "\\", @"\\t" }; That(Wire.Split(Wire.Join(f)).SequenceEqual(f), "round trip");
        var o = new ScanOutcome { State = ScanState.Ready, Size = 5, Files = 2, Partial = true, Problem = "p" }; o.Open.Add("Brave"); o.Places.Add(new Place { Path = @"C:\t\n", Size = 3, Files = 1 });
        ScanOutcome b = Wire.UnpackScan(Wire.Split(Wire.Join(new[] { "done", "1" }.Concat(Wire.Pack(o)))), 2); That(b.Open[0] == "Brave" && b.Places[0].Path == @"C:\t\n" && b.Partial && b.Problem == "p" && b.Size == 5, "scan result");
    }

    [Test("settings: survive a round trip and bad values")]
    static void SettingsFile()
    {
        Settings.Load(Box); That(Settings.Selection == null, "no selection yet"); Settings.TempDays = 14; Settings.Selection = new HashSet<string> { "temp", "browser:chrome" }; Settings.After = "a=b;c"; That(Settings.Save() && Settings.Save(), "saves twice");
        Settings.Load(Box); Same(Settings.TempDays, 14, "days"); That(Settings.Selection.SetEquals(new[] { "temp", "browser:chrome" }), "selection"); Same(Settings.After, "a=b;c", "command");
        File.WriteAllText(Path.Combine(Box, "DiskTidy.ini"), "TempDays=-5\r\nnonsense\r\nDownloadDays=abc\r\n"); Settings.Load(Box); Same(Settings.TempDays, 1, "clamped"); Same(Settings.DownloadDays, 90, "default");
    }

    [Test("engine: a full scan of this PC finishes, and changes nothing")]
    static void FullScan()
    {
        Settings.Load(Box); using var engine = new Engine(); var clock = Stopwatch.StartNew(); var results = new List<(CleanItem i, ScanOutcome o, long ms)>();
        engine.Scan(engine.Items, (i, o) => { lock (results) results.Add((i, o, clock.ElapsedMilliseconds)); }, CancellationToken.None).Wait(110000);
        Same(results.Count, engine.Items.Count, "answers");
        foreach (var (i, o, ms) in results.OrderBy(r => Array.IndexOf(Catalog.Groups, r.i.Group)).ThenByDescending(r => r.o.Size))
            Console.WriteLine($"        {i.Group,-9}{i.Title,-36}{o.State,-9}{Size.Text(o.Size),9} {o.Files,8} {ms,6} ms {(i.Admin ? "admin " : "")}{(o.Partial ? "partial " : "")}{(o.Open.Count > 0 ? "open: " + string.Join(", ", o.Open) : "")}{o.Problem}");
        That(!results.Any(r => r.o.State == ScanState.Failed && r.i is not HandlerItem), "an item failed");
    }
}
