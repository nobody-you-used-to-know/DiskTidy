using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiskTidy.Core;
using static DiskTidy.Tests.Runner;

namespace DiskTidy.Tests;

internal static class EngineTests
{
    static DeleteTally Wipe(string folder, DeleteRules rules = null) { var t = new DeleteTally(); SafeDelete.Contents(folder, rules ?? new DeleteRules(), t); return t; }
    static long Ago(int days) => DateTime.UtcNow.AddDays(-days).ToFileTimeUtc();

    [Test("scan: same count and bytes as .NET on a real folder")]
    static void ScanMatches()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"dotnet\shared");
        if (!Directory.Exists(dir)) dir = Environment.SystemDirectory + @"\DriverStore\en-US";
        var files = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).ToList();
        using var pool = new ScanPool();
        var t = pool.Measure(dir).Completion.Result;
        Same(t.Files, files.Count, "files"); Same(t.Bytes, files.Sum(f => f.Length), "bytes");
        That(t.OnDisk > 0, "size on disk");
    }

    [Test("scan: pattern, age and non-recursive filters")]
    static void ScanFilters()
    {
        Put(@"a\one.log"); Put(@"a\two.txt"); Put(@"a\sub\three.LOG"); Put(@"a\old.log", daysOld: 30);
        using var pool = new ScanPool(); string a = Path.Combine(Box, "a");
        Same(pool.Measure(a, new Wildcard("*.log")).Completion.Result.Files, 3, "*.log");
        Same(pool.Measure(a, new Wildcard("*.log"), recurse: false).Completion.Result.Files, 2, "top folder only");
        Same(pool.Measure(a, cutoff: Ago(7)).Completion.Result.Files, 1, "older than 7 days");
        Same(pool.Measure(a, new Wildcard("o?e.log|two.*")).Completion.Result.Files, 2, "two patterns");
        Same(pool.Measure(Path.Combine(Box, "missing")).Completion.Result.Files, 0, "missing folder");
    }

    [Test("delete: hidden, read-only, odd names and very long paths")]
    static void DeleteAwkward()
    {
        string f = Put(@"d\ro.bin"); File.SetAttributes(f, FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System);
        Put("d\\übergrößé \u4F60\u597D ç.txt");
        string dir = Path.Combine(Box, "d");
        foreach (string odd in new[] { "trailing.", "trailing ", "nul", "con.txt" })
            using (new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(Native.CreateFileW(@"\\?\" + dir + "\\" + odd, 0x40000000, 7, IntPtr.Zero, 2, 0x80, IntPtr.Zero), true), FileAccess.Write)) { }
        string deep = @"\\?\" + dir;
        for (int i = 0; i < 12; i++) { deep += "\\" + new string((char)('a' + i), 60); That(CreateDirectoryW(deep, IntPtr.Zero), "create long folder"); }
        IntPtr h = Native.CreateFileW(deep + @"\deep.bin", 0x40000000, 7, IntPtr.Zero, 2, 0x80, IntPtr.Zero); That(Native.Valid(h), "create long file"); Native.CloseHandle(h);
        var t = Wipe(dir);
        Same(Directory.GetFileSystemEntries(dir).Length, 0, "entries left"); Same(t.Files, 7, "files"); Same(t.Folders, 12, "folders"); Same(t.Skipped, 0, "skipped");
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern bool CreateDirectoryW(string p, IntPtr s);

    [Test("delete: a file in use stays, the rest goes")]
    static void DeleteLocked()
    {
        Put(@"d\1.tmp"); string busy = Put(@"d\2.tmp"); Put(@"d\sub\3.tmp");
        using (new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var t = Wipe(Path.Combine(Box, "d"));
            Same(t.InUse, 1, "in use"); Same(t.Files, 2, "deleted"); That(File.Exists(busy), "busy file must survive");
        }
    }

    [Test("delete: junctions are removed, their targets are not touched")]
    static void DeleteJunction()
    {
        string precious = Put(@"precious\photo.jpg"); Put(@"cache\x.tmp"); Directory.CreateDirectory(Path.Combine(Box, @"cache\sub"));
        Junction(Path.Combine(Box, @"cache\link"), Path.Combine(Box, "precious")); Junction(Path.Combine(Box, @"cache\sub\link2"), Path.Combine(Box, "precious"));
        using (var pool = new ScanPool()) Same(pool.Measure(Path.Combine(Box, "cache")).Completion.Result.Files, 1, "scan must not follow links");
        var t = Wipe(Path.Combine(Box, "cache"));
        That(File.Exists(precious), "target of the junction was deleted"); Same(t.Links, 2, "links removed");
        Same(Directory.GetFileSystemEntries(Path.Combine(Box, "cache")).Length, 0, "cache not empty");
    }

    [Test("delete: swapping folders for junctions mid-run never reaches the target")]
    static void DeleteRace()
    {
        string precious = Path.Combine(Box, "precious"); for (int i = 0; i < 40; i++) Put($@"precious\f{i}.doc");
        string cache = Path.Combine(Box, "cache"); Directory.CreateDirectory(cache);
        using var stop = new CancellationTokenSource(3000); int swaps = 0;
        var attacker = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                string d = Path.Combine(cache, "d" + (swaps % 4));
                try { Directory.CreateDirectory(d); File.WriteAllText(Path.Combine(d, "f1.doc"), "x"); Directory.Move(d, d + "_" + swaps); if (MakeJunction(d, precious)) swaps++; } catch { }
            }
        });
        int runs = 0; long links = 0; while (!stop.IsCancellationRequested) { links += Wipe(cache).Links; runs++; }
        attacker.Wait();
        Console.WriteLine($"        {runs} runs against {swaps} swaps, {links} planted links met");
        That(swaps > 50 && links > 0, "the attack did not run"); Same(Directory.GetFiles(precious).Length, 40, "precious files left");
    }

    // Junction straight through the file system API, fast enough to race with.
    static bool MakeJunction(string link, string target)
    {
        Directory.CreateDirectory(link);
        IntPtr h = Native.CreateFileW(link, 0x40000000, 7, IntPtr.Zero, 3, Native.FLAG_BACKUP | Native.FLAG_OPEN_REPARSE, IntPtr.Zero);
        byte[] sub = System.Text.Encoding.Unicode.GetBytes(@"\??\" + target), buf = new byte[20 + sub.Length];
        BitConverter.GetBytes(0xA0000003).CopyTo(buf, 0); BitConverter.GetBytes((ushort)(buf.Length - 8)).CopyTo(buf, 4);
        BitConverter.GetBytes((ushort)sub.Length).CopyTo(buf, 10); BitConverter.GetBytes((ushort)(sub.Length + 2)).CopyTo(buf, 12); sub.CopyTo(buf, 16);
        bool ok = DeviceIoControl(h, 0x900A4, buf, buf.Length, IntPtr.Zero, 0, out _, IntPtr.Zero); Native.CloseHandle(h); return ok;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool DeviceIoControl(IntPtr h, uint c, byte[] i, int il, IntPtr o, int ol, out int r, IntPtr ov);

    [Test("delete: elevated mode refuses a path that goes through a link")]
    static void Strict()
    {
        string f = Put(@"real\Temp\a.tmp"); Junction(Path.Combine(Box, "via"), Path.Combine(Box, "real"));
        var t = Wipe(Path.Combine(Box, @"via\Temp"), new DeleteRules { Strict = true });
        Same(t.Problem, "problem.link", "problem"); That(File.Exists(f), "file must survive");
        Same(Wipe(Path.Combine(Box, @"real\Temp"), new DeleteRules { Strict = true }).Files, 1, "direct path works");
    }

    [Test("delete: age rule keeps recent files and their folders")]
    static void AgeRule()
    {
        Put(@"d\old.tmp", daysOld: 20); string fresh = Put(@"d\sub\new.tmp"); Put(@"d\sub\old2.tmp", daysOld: 20);
        var t = Wipe(Path.Combine(Box, "d"), new DeleteRules { Cutoff = Ago(7) });
        Same(t.Files, 2, "files"); That(File.Exists(fresh), "recent file must survive");
    }

    [Test("delete: a folder holding a running program is left whole")]
    static void RunningProgram()
    {
        string exe = Path.Combine(Box, @"t\app\bin\ping-copy.exe"); Directory.CreateDirectory(Path.GetDirectoryName(exe)); File.Copy(Environment.SystemDirectory + @"\PING.EXE", exe);
        string data = Put(@"t\app\data.bin"); Put(@"t\junk\x.tmp");
        using var p = Process.Start(new ProcessStartInfo(exe, "-n 20 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false });
        try
        {
            var t = new DeleteTally(); SafeDelete.Entries(Path.Combine(Box, "t"), new[] { "app", "junk" }, new DeleteRules(), t, skipRunning: true);
            That(File.Exists(data), "data next to a running program must survive"); That(!Directory.Exists(Path.Combine(Box, @"t\junk")), "junk must go"); Same(t.InUse, 1, "in use");
        }
        finally { p.Kill(); p.WaitForExit(); }
    }

    [Test("delete: in Windows' log folders the files go and every folder stays")]
    static void KeepFolders()
    {
        Put(@"d\a.log"); Put(@"d\sub\b.log"); Directory.CreateDirectory(Path.Combine(Box, @"d\empty\deeper")); string precious = Put(@"precious\x.doc"); Junction(Path.Combine(Box, @"d\link"), Path.Combine(Box, "precious"));
        var t = Wipe(Path.Combine(Box, "d"), new DeleteRules { KeepFolders = true });
        Same(t.Files, 2, "files"); Same(t.Folders, 0, "folders removed"); That(Directory.Exists(Path.Combine(Box, @"d\empty\deeper")) && Directory.Exists(Path.Combine(Box, @"d\sub")), "folders stay"); That(File.Exists(precious) && Directory.Exists(Path.Combine(Box, @"d\link")), "links and their targets stay");
        SafeDelete.EmptyFolder(Path.Combine(Box, @"d\sub"), new DeleteRules { KeepFolders = true }); That(Directory.Exists(Path.Combine(Box, @"d\sub")), "an emptied folder stays");
    }

    [Test("delete: cancelling stops quickly")]
    static void Cancel()
    {
        for (int i = 0; i < 2000; i++) Put($@"d\{i % 20}\{i}.tmp", 1);
        using var c = new CancellationTokenSource(); c.Cancel();
        Same(Wipe(Path.Combine(Box, "d"), new DeleteRules { Token = c.Token }).Files, 0, "files deleted after cancel");
    }

    [Test("guard: refuses system, program and profile folders")]
    static void GuardRefuses()
    {
        string W = Environment.GetFolderPath(Environment.SpecialFolder.Windows), U = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), D = W.Substring(0, 3);
        foreach (string p in new[] { D, D + @"Windows\..", W, W + @"\System32", W + @"\System32\drivers", W + @"\System32\catroot2", W + @"\WinSxS", W + @"\WinSxS\Temp", W + @"\Installer", W + @"\servicing", W + @"\Fonts",
            W + @"\SoftwareDistribution", W + @"\SoftwareDistribution\DataStore", W + @"\Logs\MeasuredBoot", W + @"\SomethingNew", D + "Users", U, U + @"\AppData", U + @"\AppData\Local", U + @"\AppData\Roaming\Microsoft", U + @"\AppData\Local\Packages",
            U + @"\AppData\Local\Programs\SomeApp", U + @"\AppData\Roaming\Microsoft\Protect", D + "inetpub", D + @"inetpub\logs", D + "Recovery", D + @"Program Files", D + @"Program Files\App", D + @"Program Files\App\bin", D + "PROGRA~1",
            D + "ProgramData", D + @"ProgramData\Package Cache\x", D + @"ProgramData\Microsoft\Network\Downloader", "", "   ", @"%NoSuchVar%\Cache", @"\Cache", "Cache", @"C:", @"\\server\share\x", @"C:\Temp\*" })
            Same(Guard.Check(p, null, true, out _), Verdict.Refused, $"'{p}'");
    }

    [Test("guard: allows real junk folders, asks for personal ones")]
    static void GuardAllows()
    {
        string W = Environment.GetFolderPath(Environment.SpecialFolder.Windows), U = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), D = W.Substring(0, 3);
        foreach (string p in new[] { W + @"\Temp", W + @"\Logs\CBS", W + @"\System32\LogFiles\Scm", W + @"\SoftwareDistribution\Download", W + @"\Installer\$PatchCache$\Managed", U + @"\AppData\Local\Temp",
            U + @"\AppData\Local\Google\Chrome\User Data\Default\Cache", D + @"Program Files\UNP\Logs", D + @"ProgramData\Microsoft\Windows\WER\ReportQueue", U + @"\AppData\Local\CrashDumps", U + @"\AppData\Local\Mozilla\Firefox\Profiles\ab.default\cache2" })
            Same(Guard.Check(p, null, true, out _), Verdict.Allowed, $"'{p}'");
        foreach (string p in new[] { U + @"\Downloads", U + @"\Documents\x", U + @"\AppData\Roaming\SomeApp", U + @"\AppData\Roaming\SomeApp\Reports", U + @"\AppData\Local\Google\Chrome\User Data", U + @"\AppData\Local\Google\Chrome", U + @"\AppData\Roaming\Microsoft\Templates", U + @"\AppData\Local\Packages\Some.App", D + @"ProgramData\Vendor\Database", @"D:\Backup" })
            Same(Guard.Check(p, null, true, out _), Verdict.Ask, $"'{p}'");
        Same(Guard.Check(W, new Wildcard("*.log"), false, out _), Verdict.Allowed, @"Windows\*.log"); Same(Guard.Check(D, new Wildcard("*.log"), false, out _), Verdict.Allowed, @"C:\*.log");
        Same(Guard.Check(U + @"\AppData\Local", new Wildcard("IconCache.db"), false, out _), Verdict.Allowed, "IconCache.db"); Same(Guard.Check(U + @"\AppData\Local", new Wildcard("IconCache.db"), true, out _), Verdict.Refused, "IconCache.db everywhere"); Same(Guard.Check(W + @"\System32", new Wildcard("*cache*"), false, out _), Verdict.Refused, @"System32\*cache*");
        Same(Guard.Check(W, new Wildcard("*.log"), true, out _), Verdict.Refused, @"Windows\*.log with subfolders"); Same(Guard.Check(W, new Wildcard("*.dll"), false, out _), Verdict.Refused, @"Windows\*.dll");
        Same(Guard.Check(W + @"\System32", new Wildcard("*.log"), false, out _), Verdict.Refused, @"System32\*.log");
    }

    [Test("guard: the engine itself refuses, not just the callers")]
    static void GuardInEngine()
    {
        string f = Put(@"x\a.tmp"); var t = Wipe(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "disktidy-does-not-exist"));
        Same(t.Problem, "guard.personal", "personal folder without consent"); Same(Wipe(@"C:\inetpub").Problem, "guard.system", "inetpub"); That(File.Exists(f), "unrelated file");
    }
}
