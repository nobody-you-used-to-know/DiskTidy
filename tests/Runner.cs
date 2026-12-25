using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

namespace DiskTidy.Tests;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class TestAttribute : Attribute { public string Name; public TestAttribute(string name) { Name = name; } }

/// <summary>Small test runner without packages. Every test gets its own throwaway folder below TEMP and nothing else.</summary>
internal static class Runner
{
    public static string Box;

    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "/helper") return DiskTidy.Core.Helper.Run(args[1]);
        if (args.Length == 2 && args[0] == "/hold") return Hold(args[1]);
        int failed = 0, passed = 0;
        string root = Path.Combine(Path.GetTempPath(), "disktidy-test-" + Process.GetCurrentProcess().Id);
        var tests = typeof(Runner).Assembly.GetTypes().SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
            .Select(m => (m, a: m.GetCustomAttribute<TestAttribute>())).Where(x => x.a != null && (args.Length == 0 || args.Any(s => x.a.Name.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0))).ToList();
        int n = 0;
        foreach (var (m, a) in tests)
        {
            Box = Path.Combine(root, (++n).ToString());
            Directory.CreateDirectory(Box);
            var clock = Stopwatch.StartNew();
            try { m.Invoke(null, null); passed++; Console.WriteLine($"  ok    {a.Name} ({clock.ElapsedMilliseconds} ms)"); }
            catch (Exception e) { failed++; e = e is TargetInvocationException ? e.InnerException : e; Console.WriteLine($"  FAIL  {a.Name}\n        {e.Message}\n        {e.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("Tests."))?.Trim()}"); }
        }
        Console.WriteLine($"{passed} passed, {failed} failed");
        try { Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c rd /s /q \"{root}\"") { CreateNoWindow = true, UseShellExecute = false }).WaitForExit(20000); } catch { }
        return failed;
    }

    /// <summary>A small program with a window that keeps a file open, like a browser does with its lock file.</summary>
    static int Hold(string file)
    {
        using var f = new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        System.Windows.Forms.Application.Run(new System.Windows.Forms.Form { ShowInTaskbar = false, WindowState = System.Windows.Forms.FormWindowState.Minimized, Text = "DiskTidy test" });
        return 0;
    }

    public static void That(bool ok, string what) { if (!ok) throw new Exception(what); }
    public static void Same<T>(T actual, T expected, string what) { if (!EqualityComparer<T>.Default.Equals(actual, expected)) throw new Exception($"{what}: expected {expected}, got {actual}"); }

    public static string Put(string path, int size = 100, int daysOld = 0)
    {
        path = Path.Combine(Box, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path, new byte[size]);
        if (daysOld > 0) Age(path, daysOld);
        return path;
    }

    public static void Age(string path, int days)
    {
        var t = DateTime.Now.AddDays(-days);
        if (Directory.Exists(path)) { Directory.SetCreationTime(path, t); Directory.SetLastWriteTime(path, t); Directory.SetLastAccessTime(path, t); }
        else { File.SetCreationTime(path, t); File.SetLastWriteTime(path, t); File.SetLastAccessTime(path, t); }
    }

    public static void Junction(string link, string target)
    {
        var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
        p.WaitForExit();
        That(p.ExitCode == 0, "could not create the test junction");
    }
}
