using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using DiskTidy.Core;
using DiskTidy.Ui;
using Text = DiskTidy.Core.Text;
using Size = DiskTidy.Core.Size;

namespace DiskTidy;

/// <summary>Unattended use, for example from Task Scheduler.</summary>
internal static class Cli
{
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int process);
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);

    const string Help = """
        DiskTidy /scan  [options]     Show what could be cleaned. Deletes nothing.
        DiskTidy /clean [options]     Clean without opening the window.
        DiskTidy /list                Show all item names for /items.

          /preset:recommended         Items to use. Without an option: your ticks from the window.
          /preset:thorough
          /items:temp;browser:chrome  Exactly these items.
          /profile:FILE               Settings and ticks from a copy of DiskTidy.ini.
          /yes                        Also clean items that normally ask first.
          /quiet                      No output and no question for administrator rights.
                                      System files are then only cleaned if this already runs as administrator.
          /log:FILE                   Write what happened to a file.

        Exit codes: 0 done, 1 wrong option, 2 something could not be cleaned, 3 administrator rights missing.
        From Cleanmgr+: /auto works like /clean, /nowindow like /quiet, /cp FILE like /clean /profile:FILE.
        In a console window, use "start /wait DiskTidy /clean" to wait until it has finished.
        """;

    public static int Run(string[] args)
    {
        // A program with a window has no console of its own. Use the one it was started from, unless output goes to a file.
        if (GetStdHandle(-11) == IntPtr.Zero || GetStdHandle(-11) == new IntPtr(-1)) AttachConsole(-1);
        string verb = null, preset = null, items = null, profile = null, logFile = null; bool yes = false, quiet = false;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i].TrimStart('/', '-'); int c = a.IndexOf(':'); string name = (c < 0 ? a : a.Substring(0, c)).ToLowerInvariant(), value = c < 0 ? null : a.Substring(c + 1).Trim('"');
            switch (name)
            {
                case "scan" or "clean" or "list": verb = name; break;
                case "auto": verb = "clean"; break;
                case "cp": verb = "clean"; profile = value ?? (i + 1 < args.Length ? args[++i] : ""); break;
                case "preset": preset = value; break;
                case "items": items = value; break;
                case "profile": profile = value; break;
                case "log": logFile = value; break;
                case "yes": yes = true; break;
                case "quiet" or "nowindow": quiet = true; break;
                case "?" or "help" or "h": Console.WriteLine(Help); return 0;
                default: Console.Error.WriteLine("Unknown option: " + args[i] + "\n\n" + Help); return 1;
            }
        }
        if (verb == null && quiet) verb = "clean";
        if (verb == null || (preset != null && preset is not ("recommended" or "thorough"))) { Console.Error.WriteLine(Help); return 1; }
        if (profile != null)
        {
            if (!File.Exists(profile)) { Console.Error.WriteLine("Not found: " + profile); return 1; }
            string text;
            try { text = File.ReadAllText(profile); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine(e.Message); return 1; }
            // An exported Cleanmgr+ profile looks similar. Reading nothing from it would quietly clean the wrong things.
            if (text.IndexOf("[DiskTidy]", StringComparison.OrdinalIgnoreCase) < 0) { Console.Error.WriteLine("Not a DiskTidy profile: " + profile + "\nTake over a Cleanmgr+ selection once in the window, under Scripts, and use a copy of DiskTidy.ini here."); return 1; }
            Settings.Read(text); Settings.Borrowed = true; Text.Use(Settings.Language);
        }

        var log = new List<string>();
        void Say(string s) { lock (log) { log.Add(s); if (!quiet) Console.WriteLine(s); } }
        using var engine = new Engine(); using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        if (verb == "list") { foreach (CleanItem i in engine.Items) Console.WriteLine($"{i.Id,-44} {i.Title}{(i.Admin ? " *" : "")}"); Console.WriteLine("\n* needs administrator rights"); return 0; }

        HashSet<string> pick = items != null ? new HashSet<string>(items.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()), StringComparer.OrdinalIgnoreCase)
            : preset != null ? Catalog.Preset(engine.Items, preset == "thorough" ? Level.Thorough : Level.Recommended) : Settings.Selection ?? Catalog.Preset(engine.Items, Level.Recommended);
        string[] unknown = items == null ? new string[0] : pick.Where(p => !engine.Items.Any(i => i.Id.Equals(p, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (unknown.Length > 0) { Console.Error.WriteLine("Unknown item: " + string.Join(", ", unknown)); return 1; }
        var chosen = engine.Items.Where(i => pick.Contains(i.Id)).ToList(); int code = 0;

        try
        {
            bool admin = chosen.Any(i => i.Admin);
            if (admin && !engine.Unlocked && (quiet || verb == "scan" || !engine.Unlock().GetAwaiter().GetResult()))
            {
                if (verb == "clean") code = 3;
                Say(Text.Get(verb == "clean" ? "result.declined" : "unlock.title"));
                chosen.RemoveAll(i => i.Admin);
            }
            var found = new Dictionary<CleanItem, ScanOutcome>();
            engine.Scan(chosen, (i, o) => { lock (found) found[i] = o; }, stop.Token).GetAwaiter().GetResult();
            var ready = chosen.Where(i => found.TryGetValue(i, out var o) && o.State == ScanState.Ready).ToList();
            if (verb == "scan" || !quiet) foreach (CleanItem i in ready) Say($"{(!i.FreesSpace ? "-" : found[i].Size < 0 ? "?" : Size.Text(found[i].Size)),10}  {i.Title}{(found[i].Open.Count > 0 ? "  (" + Text.Format(found[i].Open.Count == 1 ? "row.open" : "row.opens", string.Join(", ", found[i].Open)) + ")" : "")}");
            if (verb == "scan" || !quiet) foreach (CleanItem i in chosen.Where(i => found.TryGetValue(i, out var o) && (o.Waits || o.Why != null))) Say($"{"-",10}  {i.Title}  ({found[i].KeptText})");
            Say($"{Size.Text(ready.Where(i => i.FreesSpace && !i.ViaBin).Sum(i => Math.Max(0, found[i].Size))),10}  {Text.Get("hero.ready")}");
            if (verb == "clean")
            {
                foreach (CleanItem i in ready.Where(i => i.Confirm && !yes)) Say(Text.Format("log.refused", i.Title, "/yes"));
                ready.RemoveAll(i => i.Confirm && !yes);
                CleanReport r = engine.Clean(ready, new HashSet<string>(ready.Where(i => i.Confirm).Select(i => i.Id), StringComparer.OrdinalIgnoreCase), null, null, Say, stop.Token).GetAwaiter().GetResult();
                Say(""); Say(Text.Format("result.title", Size.Text(r.Bytes)) + ". " + CleanPage.Gain(r));
                if (code == 0 && r.Items.Any(x => x.outcome.Problem != null || x.outcome.Skipped > 0)) code = 2;
                if (!r.Cancelled && Settings.After.Trim().Length > 0) CleanPage.RunAfter();
            }
        }
        catch (OperationCanceledException) { Say(Text.Get("result.cancelled")); code = 2; }
        if (logFile != null) try { File.WriteAllLines(logFile, log, new UTF8Encoding(true)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { Console.Error.WriteLine(e.Message); return 1; }
        return code;
    }
}
