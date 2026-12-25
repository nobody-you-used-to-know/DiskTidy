using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DiskTidy.Core;

namespace DiskTidy.Bench;

/// <summary>
/// "Bench FOLDER [rounds]" measures how long it takes to add up a folder, in three ways, and only reads.
/// "Bench /delete [files]" does the same for deleting, with sample files that it makes itself in a new folder below TEMP.
/// "One by one" is FindFirstFile/FindNextFile on a single thread and "shell" is SHFileOperation, the kinds of calls found in Cleanmgr+.
/// </summary>
internal static class Bench
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Found { public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME A, B, C; public uint High, Low, R0, R1; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string Short; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindFirstFileW(string path, out Found f);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool FindNextFileW(IntPtr h, out Found f);
    [DllImport("kernel32.dll")] static extern bool FindClose(IntPtr h);

    static void OneByOne(string folder, ref long files, ref long bytes)
    {
        IntPtr h = FindFirstFileW(folder + "\\*", out Found f);
        if (h == new IntPtr(-1)) return;
        do
        {
            if (f.Name is "." or "..") continue;
            if ((f.Attributes & 16) == 0) { files++; bytes += ((long)f.High << 32) + f.Low; }
            else if ((f.Attributes & 0x400) == 0) OneByOne(folder + "\\" + f.Name, ref files, ref bytes);
        }
        while (FindNextFileW(h, out f));
        FindClose(h);
    }

    static void DotNet(DirectoryInfo d, ref long files, ref long bytes)
    {
        try
        {
            foreach (FileInfo f in d.GetFiles()) { files++; bytes += f.Length; }
            foreach (DirectoryInfo s in d.GetDirectories()) if ((s.Attributes & FileAttributes.ReparsePoint) == 0) DotNet(s, ref files, ref bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileOperation { public IntPtr Window; public uint What; public string From, To; public ushort Flags; [MarshalAs(UnmanagedType.Bool)] public bool Aborted; public IntPtr Map; public string Title; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperationW(ref FileOperation o);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool DeleteFileW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool RemoveDirectoryW(string path);

    static void DeleteOneByOne(string folder)
    {
        IntPtr h = FindFirstFileW(folder + "\\*", out Found f);
        if (h == new IntPtr(-1)) return;
        do
        {
            if (f.Name is "." or "..") continue;
            string path = folder + "\\" + f.Name;
            if ((f.Attributes & 16) == 0) DeleteFileW(path);
            else if ((f.Attributes & 0x400) == 0) { DeleteOneByOne(path); RemoveDirectoryW(path); }
        }
        while (FindNextFileW(h, out f));
        FindClose(h);
    }

    /// <summary>Deletes, with each way in turn, a fresh set of sample files. Everything it touches was made here a moment before.</summary>
    static int Deleting(int files)
    {
        const int rounds = 4, perFolder = 100; byte[] data = new byte[4096];
        string root = Path.Combine(Path.GetTempPath(), "disktidy-bench-" + Process.GetCurrentProcess().Id), folder = Path.Combine(root, "samples");
        if (Directory.Exists(root)) { Console.WriteLine(root + " already exists"); return 1; }
        void Make(int count) { Directory.CreateDirectory(folder); Parallel.For(0, count / perFolder, d => { string sub = Path.Combine(folder, "d" + d); Directory.CreateDirectory(sub); for (int i = 0; i < perFolder; i++) File.WriteAllBytes(Path.Combine(sub, "f" + i + ".tmp"), data); }); Thread.Sleep(300); }
        var ways = new (string name, Action run)[]
        {
            ("DiskTidy", () => SafeDelete.Contents(folder, new DeleteRules(), new DeleteTally())),
            ("shell", () => { var o = new FileOperation { What = 3, From = folder + "\\*\0", Flags = 0x4 | 0x10 | 0x400 }; SHFileOperationW(ref o); }),   // no questions, no messages, no Recycle Bin
            ("one by one", () => DeleteOneByOne(folder)),
        };
        var times = ways.ToDictionary(w => w.name, _ => new List<double>());
        for (int r = 0; r <= rounds; r++)                                      // round 0 is a short one to warm up and isn't counted
            foreach (var w in r % 2 == 0 ? ways : ways.Reverse().ToArray())
            {
                Make(r == 0 ? perFolder : files);
                var clock = Stopwatch.StartNew(); w.run(); double ms = clock.Elapsed.TotalMilliseconds;
                int left = Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Count();
                if (left > 0) { Console.WriteLine($"{w.name} left {left} of its sample files in {folder}"); return 1; }
                if (r > 0) times[w.name].Add(ms);
            }
        Directory.Delete(folder); Directory.Delete(root);                      // both are empty by now, or this fails
        Console.WriteLine($"deleting {files:N0} files of 4 KB in {files / perFolder} folders, {rounds} rounds, {Environment.ProcessorCount} logical processors");
        foreach (var w in ways) Console.WriteLine($"  {w.name,-20} {Middle(times[w.name]),8:0} ms  (from {times[w.name].Min():0} to {times[w.name].Max():0})   {Middle(times[w.name]) / Middle(times["DiskTidy"]):0.0}x");
        return 0;
    }

    static double Middle(List<double> times) { var t = times.OrderBy(x => x).ToList(); return (t[t.Count / 2] + t[(t.Count - 1) / 2]) / 2; }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("/delete", StringComparison.OrdinalIgnoreCase)) return Deleting(args.Length > 1 ? int.Parse(args[1]) : 5000);
        string folder = args.Length > 0 ? args[0] : Path.Combine(Where.Windows, "WinSxS"); int rounds = args.Length > 1 ? int.Parse(args[1]) : 4;
        var ways = new (string name, Func<(long files, long bytes)> run)[]
        {
            ("DiskTidy", () => { using var pool = new ScanPool(); ScanTotals t = pool.Measure(folder).Completion.Result; return (t.Files, t.Bytes); }),
            ("one by one", () => { long f = 0, b = 0; OneByOne(folder, ref f, ref b); return (f, b); }),
            (".NET DirectoryInfo", () => { long f = 0, b = 0; DotNet(new DirectoryInfo(folder), ref f, ref b); return (f, b); }),
        };
        var times = ways.ToDictionary(w => w.name, _ => new List<double>()); var counts = new Dictionary<string, (long files, long bytes)>();
        ways[1].run();                                                         // fill Windows' cache first, so the order doesn't matter
        for (int r = 0; r < rounds; r++)
            foreach (var w in r % 2 == 0 ? ways : ways.Reverse().ToArray()) { var clock = Stopwatch.StartNew(); counts[w.name] = w.run(); times[w.name].Add(clock.Elapsed.TotalMilliseconds); }
        Console.WriteLine($"{folder}, {rounds} rounds, {Environment.ProcessorCount} logical processors");
        foreach (var w in ways) Console.WriteLine($"  {w.name,-20} {Middle(times[w.name]),8:0} ms  (from {times[w.name].Min():0} to {times[w.name].Max():0})  {counts[w.name].files,9:N0} files  {counts[w.name].bytes / 1e9,7:0.00} GB   {Middle(times[w.name]) / Middle(times["DiskTidy"]):0.0}x");
        return 0;
    }
}
