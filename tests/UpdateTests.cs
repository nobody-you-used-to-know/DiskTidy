using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using DiskTidy.Core;
using Microsoft.Win32;
using static DiskTidy.Tests.Runner;

namespace DiskTidy.Tests;

/// <summary>Old updates, with a made-up list of updates and a stand-in for Windows' servicing tool. Windows itself is only read.</summary>
internal static class UpdateTests
{
    const string Token = "~31bf3856ad364e35~amd64~~", Net = "Package_for_DotNetRollup_481" + Token, Monthly = "Package_for_RollupFix" + Token, Features = "Microsoft-Windows-FodMetadataServicing-Desktop-Metadata-Package" + Token;
    const string OldNet = Net + "10.0.9339.2", NewNet = Net + "10.0.9347.1", Checkpoint = Monthly + "26100.1742.1.10";

    /// <summary>A list like the one Windows keeps, but in a registry key and a folder of the test's own.</summary>
    sealed class Fake : IDisposable
    {
        readonly string _key = @"Software\DiskTidyTest\Servicing-" + Guid.NewGuid().ToString("N"), _manifests = Path.Combine(Box, "Packages");
        public readonly List<string> Commands = new(); public long Free = 50L << 30; public Func<string, int> Answer = _ => 0; public int PluginRuns;

        public Fake() { Directory.CreateDirectory(_manifests); Registry.CurrentUser.CreateSubKey(_key + @"\Packages").Dispose(); }

        public Fake Add(string name, int state, string kb = "KB5000001", string kind = "Update", bool permanent = false, bool basis = false, int? visible = 1)
        {
            using RegistryKey k = Registry.CurrentUser.CreateSubKey(_key + @"\Packages\" + name); k.SetValue("CurrentState", state, RegistryValueKind.DWord);
            if (visible is int v) k.SetValue("Visibility", v, RegistryValueKind.DWord); if (basis) k.SetValue("Baseline", 1, RegistryValueKind.DWord);
            using (RegistryKey o = k.CreateSubKey("Owners")) o.SetValue(name, permanent ? 0x20080 : 0x20070, RegistryValueKind.DWord);
            File.WriteAllText(Path.Combine(_manifests, name + ".mum"), $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<assembly xmlns=\"urn:schemas-microsoft-com:asm.v3\" manifestVersion=\"1.0\">\r\n  <assemblyIdentity name=\"x\" version=\"1.0.0.0\" />\r\n  <package identifier=\"{kb}\" applicabilityEvaluation=\"deep\" releaseType=\"{kind}\" restart=\"possible\">\r\n  </package>\r\n</assembly>");
            return this;
        }
        public void Remove(string name) { using RegistryKey k = Registry.CurrentUser.OpenSubKey(_key + @"\Packages", true); k.DeleteSubKeyTree(name, false); }
        public Fake Restart() { Registry.CurrentUser.CreateSubKey(_key + @"\RebootPending").Dispose(); return this; }
        public UpdateList Read() { using RegistryKey k = Registry.CurrentUser.OpenSubKey(_key); return Updates.Read(k, _manifests); }

        /// <summary>
        /// Does what Windows' tool would do: takes the update out of the list, and the normal cleanup takes the old ones that aren't permanent.
        /// While a restart is waiting, it refuses everything.
        /// </summary>
        public RunResult Dism(string arguments, Action<string> line)
        {
            Commands.Add(arguments); int code = Read().Restart ? unchecked((int)0x800F0806) : Answer(arguments); line("[=====  12.5%   ]"); line("[===== 100.0% =====]");
            if (code is 0 or 3010) { Free += 100L << 20; if (arguments.Contains("/packagename:")) Remove(arguments.Substring(arguments.IndexOf(':') + 1)); else foreach (OldUpdate u in Read().Old.Where(u => !u.Permanent && !u.Base)) Remove(u.Package); }
            return new RunResult { ExitCode = code, Output = "Deployment Image Servicing and Management tool\r\n\r\n" + (code is 0 or 3010 ? "The operation completed successfully." : "Error: " + code + "\r\n\r\nThe package can't be removed.\r\n") };
        }

        public CleanOutcome Clean(out List<string> log, CancellationToken token = default, Action<string> progress = null)
        {
            var said = log = new List<string>();
            return new UpdateCleanup
            {
                Look = Read, Dism = Dism, Free = () => Free,
                Plugin = _ => { PluginRuns++; var o = new CleanOutcome(); var go = Read().Old.Where(u => !u.Permanent && !u.Base).ToList(); if (Read().Old.Count == 0) return o; foreach (OldUpdate u in go) Remove(u.Package); Free += go.Count * (150L << 20); o.Commands = 1; return o; }
            }.Run(new CleanContext { Token = token, Log = said.Add, Progress = (_, _, s) => progress?.Invoke(s) });
        }

        public void Dispose() { Registry.CurrentUser.DeleteSubKeyTree(_key, false); using RegistryKey rest = Registry.CurrentUser.OpenSubKey(@"Software\DiskTidyTest"); if (rest is { SubKeyCount: 0 }) { rest.Close(); Registry.CurrentUser.DeleteSubKey(@"Software\DiskTidyTest", false); } }
    }

    /// <summary>What a Windows 11 24H2 looks like after a full cleanup and one later .NET update.</summary>
    static Fake StuckPc() => new Fake().Add(OldNet, 80, "KB5101001", permanent: true).Add(NewNet, 112, "KB5126052").Add("Package_7_for_KB5101001" + Token + "10.0.9339.2", 80, "KB5101001", visible: 2)
        .Add(Checkpoint, 64, "KB5043080", "Security Update", basis: true).Add(Monthly + "26100.9445.1.26", 112, "KB5126053", "Security Update", permanent: true).Add(Features + "10.0.26100.1742", 80, "Feature", "Feature Pack", basis: true);

    static long Mb(long n) => n << 20;

    [Test("updates: finds the one that is stuck, and nothing else")]
    static void Finds()
    {
        Text.Use("en"); using Fake pc = StuckPc(); UpdateList list = pc.Read();
        Same(list.Old.Count, 1, "counted like Windows does"); OldUpdate u = list.Old[0]; That(u.Stuck && !u.Stays && !u.Base, "stuck"); Same(u.Line, "KB5101001 (.NET Framework), replaced by KB5126052", "its name"); That(!list.Restart, "no restart is waiting");
        ulong before = list.Print; Same(pc.Read().Print, before, "same list, same print"); pc.Add(NewNet, 80); That(pc.Read().Print != before, "a changed state changes the print");
        // Without a newer version of the very same update, a permanent one is in use or unknown to us, and stays.
        That(!pc.Read().Old.Single(x => x.Package == OldNet).Stuck, "not without its successor");
        pc.Add(NewNet, 112).Add(OldNet, 80, "KB5101001", permanent: true, basis: true); That(pc.Read().Old.Single() is { Stuck: false, Stays: true }, "never one that later updates build on");
        pc.Add(OldNet, 80, "KB5101001", permanent: true).Add(Monthly + "26100.8875.1.20", 80, "KB5100000", "Security Update", permanent: true); OldUpdate month = pc.Read().Old.Single(x => x.Kb == "KB5100000"); That(!month.Stuck && !month.Stays, "monthly updates are left to Windows, which can do that itself");
        pc.Add(Checkpoint, 80, "KB5043080", "Security Update", permanent: true, basis: true); That(pc.Read().Old.Single(x => x.Kb == "KB5043080") is { Stuck: false, Stays: true }, "never the base of all monthly updates");
        pc.Add("Package & del x" + Token + "1.0.0.0", 80, permanent: true); That(!pc.Read().Old.Any(x => x.Package.Contains("&")), "names that aren't plain never get into a command");
        pc.Add(OldNet, 80, "not a number", permanent: true, visible: null); Same(pc.Read().Old.Single(x => x.Package == OldNet).Name, "DotNetRollup_481 (.NET Framework)", "without a number it goes by its name");
    }

    [Test("updates: only what can go is offered, the rest is explained")]
    static void Explains()
    {
        Text.Use("en"); var none = new HashSet<string>(); long one = Updates.Flat;
        using Fake pc = StuckPc(); ScanOutcome o = Updates.Explain(one, pc.Read(), none);
        That(o.State == ScanState.Ready && o.Size == one && o.Files == 1 && o.Kept == 0 && o.Places.Single().Path.StartsWith("KB5101001"), "the stuck one is offered");
        o = Updates.Explain(one, pc.Read(), new HashSet<string> { OldNet }); That(o.State == ScanState.Nothing && o.Kept == one && o.Why == "row.keeps" && !o.Waits, "but not if Windows didn't let go of it before");
        Same(Updates.Explain(0, pc.Read(), none).Size, one, "a plug-in that is too busy to answer hides nothing");
        pc.Add(Checkpoint, 80, "KB5043080", "Security Update", basis: true); o = Updates.Explain(2 * one, pc.Read(), none); That(o.Size == one && o.Kept == one && o.State == ScanState.Ready, "the base isn't offered");
        o = Updates.Explain(Mb(100), pc.Read(), none); That(o.Size == Mb(50) && o.Kept == Mb(50), "a Windows that counts in another way: equal shares");
        o = Updates.Explain(3 * one, pc.Read(), none); That(o.Size == 2 * one, "what only Windows knows about is still offered");
        pc.Remove(OldNet); o = Updates.Explain(one, pc.Read(), none); That(o.State == ScanState.Nothing && o.Size == 0, "only the base left: nothing to clean"); o = Updates.Explain(Mb(100) + 1, pc.Read(), none); That(o.State == ScanState.Nothing, "not even a leftover byte");
        pc.Add(OldNet, 80, "KB5101001", permanent: true).Restart(); o = Updates.Explain(2 * one, pc.Read(), none); That(o.State == ScanState.Nothing && o.Why == "row.restart" && o.Waits && o.KeptText.Contains("after a restart"), "a waiting restart is named");
        That(Updates.Explain(0, new UpdateList(), none).State == ScanState.Nothing && Updates.Explain(-1, new UpdateList(), none).State == ScanState.Ready, "without a list the plug-in's word counts");
    }

    [Test("updates: the stuck one is removed, then Windows cleans up, and it is really gone")]
    static void Removes()
    {
        Text.Use("en"); using Fake pc = StuckPc(); var said = new List<string>(); CleanOutcome o = pc.Clean(out List<string> log, progress: said.Add);
        That(pc.Commands.SequenceEqual(new[] { "/norestart /remove-package /packagename:" + OldNet, "/cleanup-image /startcomponentcleanup" }), "commands: " + string.Join(" | ", pc.Commands));
        Same(pc.PluginRuns, 0, "Windows' plug-in would do nothing any more"); Same(o.Bytes, Mb(200), "the space that was really gained counts"); That(o.Problem == null && o.Skipped == 0 && o.Commands == 2, "no problem");
        That(pc.Read().Old.Count == 0 && Updates.Explain(0, pc.Read(), new HashSet<string>()).State == ScanState.Nothing, "nothing is offered afterwards"); That(log.Any(l => l.Contains("KB5101001")) && said.Any(s => s.Contains("KB5101001")), "the log and the progress name it");
    }

    [Test("updates: normal old updates are left to Windows' own cleanup")]
    static void Normal()
    {
        using var pc = new Fake().Add(OldNet, 80).Add(NewNet, 112); CleanOutcome o = pc.Clean(out _);
        That(pc.PluginRuns == 1 && pc.Commands.Count == 0 && o.Problem == null && o.Bytes == Mb(150), "the plug-in does it");
        using var mixed = StuckPc().Add(Monthly + "26100.8875.1.20", 80, "KB5100000", "Security Update"); o = mixed.Clean(out _); That(mixed.Commands.Count == 2 && mixed.PluginRuns == 0 && o.Problem == null && mixed.Read().Old.Count == 0, "both kinds in one go");
        using var none = new Fake().Add(NewNet, 112); o = none.Clean(out _); That(none.Commands.Count == 0 && o.Bytes == 0 && o.Problem == null, "nothing there, nothing done");
    }

    [Test("updates: a refusal, an error, a waiting restart and Cancel are told as they are")]
    static void Honest()
    {
        Text.Use("en"); using (Fake pc = StuckPc()) { pc.Answer = _ => unchecked((int)0x800F0825); CleanOutcome o = pc.Clean(out List<string> log); That(o.Problem == "problem.kept" && o.Bytes == 0 && pc.Commands.Count == 1, "refused: said so, and no needless cleanup: " + o.Problem); That(log.Any(l => l.Contains("0x800F0825")) && log.Any(l => l.Contains("can't be removed")), "with Windows' own words in the log"); }
        using (Fake pc = StuckPc()) { pc.Answer = _ => 5; CleanOutcome o = pc.Clean(out _); That(o.Problem.Contains("code 5") && pc.Read().Old.Count == 1, "another error: " + o.Problem); }
        using (Fake pc = StuckPc()) { pc.Answer = a => { if (a.Contains("/packagename:")) { pc.Restart(); return 3010; } return 0; }; CleanOutcome o = pc.Clean(out _); That(o.Problem == "problem.finish" && o.Commands == 1 && pc.Commands.Count == 1, $"a restart has to finish it, and until then nothing else is started: {o.Problem}, {pc.Commands.Count}"); }
        using (Fake pc = StuckPc()) { pc.Answer = _ => unchecked((int)0x800F0806); CleanOutcome o = pc.Clean(out _); That(o.Problem == "problem.restart" && pc.Commands.Count == 1, "Windows is busy with another update: " + o.Problem); }
        using (Fake pc = StuckPc().Restart()) { CleanOutcome o = pc.Clean(out _); That(o.Problem == "problem.restart" && pc.Commands.Count + pc.PluginRuns == 0, "while a restart is waiting, nothing is started"); }
        using (Fake pc = StuckPc()) { using var stop = new CancellationTokenSource(); pc.Answer = _ => { stop.Cancel(); return 0; }; CleanOutcome o = pc.Clean(out _, stop.Token); That(pc.Commands.Count == 1 && o.Problem == null && o.Bytes == Mb(100), "Cancel lets the running step finish and starts no other"); }
        using (Fake pc = StuckPc().Add(OldNet, 80, "KB5101001", permanent: true, basis: true)) { CleanOutcome o = pc.Clean(out _); That(!pc.Commands.Any(c => c.Contains("remove-package")) && o.Problem == null, "one that has to stay is never touched, and no reason to complain"); }
    }

    [Test("updates: this PC's own list is read quickly, and the engine agrees with it")]
    static void ThisPc()
    {
        var clock = Stopwatch.StartNew(); UpdateList list = Updates.Read(); long ms = clock.ElapsedMilliseconds; That(ms < 3000, "took " + ms + " ms");
        Console.WriteLine($"        {list.Old.Count} old, {list.Old.Count(u => u.Stuck)} stuck, {list.Old.Count(u => u.Stays)} that stay{(list.Restart ? ", restart waiting" : "")}, {ms} ms" + string.Concat(list.Old.Select(u => "\n          " + u.Line)));
        // A helper without administrator rights takes the place of the elevated one. It may only look, and Windows' plug-in says "nothing" there.
        CleanItem item = Catalog.Build(false).FirstOrDefault(i => i.Id == "win:" + Updates.Key); if (item == null || Rights.Elevated) return;
        using var engine = new Engine(new List<CleanItem> { item }); typeof(Engine).GetField("_system", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(engine, HelperLink.Start(false).Result);
        ScanOutcome Ask(bool quick) { ScanOutcome found = null; engine.Scan(engine.Items, (_, o) => found = o, default, quick).Wait(); return found; }
        ScanOutcome first = Ask(false), expected = Updates.Explain(0, list, Settings.KeptUpdates); That(first.State == expected.State && first.Size == expected.Size && first.Places.Count == list.Old.Count, $"{first.State} {first.Size}, expected {expected.State} {expected.Size}");
        clock.Restart(); ScanOutcome second = Ask(true); That(second.Size == first.Size && clock.ElapsedMilliseconds < 2500, "asked again without need: " + clock.ElapsedMilliseconds + " ms");
    }

    [Test("plug-ins: an error isn't taken for \"nothing to clean\", and what is reported as freed is really gone")]
    static void Errors()
    {
        // Windows' own cleaner for simple folders, pointed at a folder of this test.
        string folder = Path.Combine(Box, "junk"), key = @"Software\DiskTidyTest\Plugin-" + Guid.NewGuid().ToString("N"); Put(@"junk\a.tmp", 300_000, 30); Put(@"junk\b.tmp", 300_000, 30); string held = Put(@"junk\c.tmp", 300_000, 30);
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(key)) { k.SetValue("", "{C0E13E61-0CC6-11d1-BBB6-0060978B2AE6}"); k.SetValue("Folder", folder); k.SetValue("FileList", "*.tmp"); k.SetValue("Flags", 0x01, RegistryValueKind.DWord); }
        try
        {
            int asked = 0; WindowsHandler Open() => WindowsHandler.Create(Registry.CurrentUser.OpenSubKey(key), "Test", Where.Drive);
            var item = new HandlerItem { Id = "win:Test", Key = "Test", Opener = () => ++asked == 1 ? null : Open() };
            ScanOutcome s = item.Scan(new ScanContext()).Result; That(asked == 2 && s.State == ScanState.Ready && s.Size >= 900_000, $"asked again after an error: {asked}, {s.State}, {s.Size}");
            asked = 0; That(new HandlerItem { Id = "win:Test", Key = "Test", Opener = () => { asked++; return null; } }.Scan(new ScanContext()).Result.State == ScanState.Failed && asked == 2, "an error that stays is an error");
            item.Opener = Open; CleanOutcome o;
            using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None)) o = item.Clean(new CleanContext());
            That(o.Bytes is >= 600_000 and < 900_000 && o.Problem == null && File.Exists(held), $"a file in use isn't counted as freed: {o.Bytes}, {o.Problem}");
            o = item.Clean(new CleanContext()); That(o.Bytes is >= 300_000 and < 600_000 && !File.Exists(held), $"the rest goes later: {o.Bytes}"); Same(item.Scan(new ScanContext()).Result.State, ScanState.Nothing, "then there is nothing left");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(key, false); using RegistryKey rest = Registry.CurrentUser.OpenSubKey(@"Software\DiskTidyTest"); if (rest is { SubKeyCount: 0 }) { rest.Close(); Registry.CurrentUser.DeleteSubKey(@"Software\DiskTidyTest", false); } }
    }
}
