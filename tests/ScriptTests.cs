using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using DiskTidy.Core;
using Microsoft.Win32;
using static DiskTidy.Tests.Runner;

namespace DiskTidy.Tests;

internal static class ScriptTests
{
    static CleanScript Parse(string body, string info = "Title=Test") => CleanScript.Parse("[Info]\r\n" + info + "\r\n[Files]\r\n" + body.Replace("\n", "\r\n"), Path.Combine(Box, "scripts", "t.csc"));

    [Test("script: every real Cleanmgr+ script parses, is guarded, and previews without running anything")]
    static void RealScripts()
    {
        string dir = Environment.GetEnvironmentVariable("DISKTIDY_CSC");
        if (dir == null || !Directory.Exists(dir)) { Console.WriteLine("        skipped, DISKTIDY_CSC is not set"); return; }
        using var pool = new ScanPool(); int unknown = 0;
        foreach (string f in Directory.GetFiles(dir, "*.csc"))
        {
            CleanScript s = CleanScript.Load(f); ScanOutcome o = s.Preview(pool).Result;
            unknown += s.Steps.Count(x => x.Verb == Verb.Unknown);
            Console.WriteLine($"        {s.Title,-34} {o.State,-8} {Size.Text(o.Size),9}  admin:{(s.NeedsAdmin ? "yes" : "no "),-3} asks:{(s.MustAsk ? "yes" : "no "),-3} commands:{(s.RunsCommands ? "yes" : "no")}");
            foreach (ScriptStep x in s.Steps.Where(x => x.Deletes && x.Verdict != Verdict.Allowed)) Console.WriteLine($"            {x.Verdict}: {CleanScript.Show(x)} ({Text.Get(x.Reason)})");
        }
        Same(unknown, 0, "lines that were not understood");
    }

    [Test("script: variables, sysnative, unknown $names$ and trailing spaces")]
    static void Variables()
    {
        var s = CleanScript.Parse("[Info]\nTitle=A title*\nDescription=x = y\n[Variables]\nBase=%WinDir%\\Installer\n[Files]\nFile1=DeleteDir|$Base$\\$PatchCache$\\Managed\nFile2=DeleteFile|%WinDir%\\SysNative\\LogFiles\\*.log |RECURSE\nFile3=DeleteFile|%NoSuchThing%\\*.*\nFile4=Exec|for /F \"tokens=*\" %1 in ('wevtutil.exe el') DO wevtutil.exe cl \"%1\"|SHOWCLI", "x.csc");
        Same(s.Title, "A title", "title"); Same(s.Description, "x = y", "description with an equals sign");
        Same(s.Steps[0].Folder, Path.Combine(Where.Windows, @"Installer\$PatchCache$\Managed"), "literal $PatchCache$"); Same(s.Steps[0].Verdict, Verdict.Allowed, "patch cache");
        Same(s.Steps[1].Folder, Path.Combine(Where.Windows, @"System32\LogFiles"), "sysnative"); Same(s.Steps[1].Pattern.Text, "*.log", "pattern"); That(s.Steps[1].Recurse, "recurse");
        Same(s.Steps[2].Verdict, Verdict.Refused, "unknown variable"); That(s.Steps[3].Argument.Contains("%1 in"), "loop variable left alone"); Same(s.Steps[3].Flag, "SHOWCLI", "flag"); That(s.NeedsAdmin, "needs admin");
    }

    [Test("script: old code page, UTF-8 and UTF-16 files keep their accents")]
    static void Encodings()
    {
        const string text = "[Info]\r\nTitle=Größe für Übung\r\n";
        foreach (byte[] b in new[] { Encoding.GetEncoding(1252).GetBytes(text), new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray(), Encoding.UTF8.GetBytes(text), Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(text)).ToArray() })
            Same(CleanScript.Parse(CleanScript.Decode(b), null).Title, "Größe für Übung", "title");
    }

    [Test("script: deletes what it says, keeps the rest, runs commands in order")]
    static void Runs()
    {
        Put(@"a\cache\1.tmp"); Put(@"a\cache\sub\2.tmp"); string keep = Put(@"a\cache\sub\3.txt"); Put(@"a\gone\x\y.bin");
        string mark = Path.Combine(Box, "mark.txt"), a = Path.Combine(Box, "a");
        var s = Parse($"Task1=Exec|echo first>\"{mark}\"\nFile1=DeleteFile|{a}\\cache\\*.tmp|RECURSE\nFile2=DeleteDir|{a}\\gone\nTask2=Exec|echo second>>\"{mark}\"\nTask3=Echo|del \"{keep}\"");
        using (var pool = new ScanPool()) { ScanOutcome p = s.Preview(pool).Result; Same(p.Files, 3, "preview count"); That(!File.Exists(mark), "preview must not run commands"); }
        CleanOutcome o = s.Run(false, false, CancellationToken.None, null);
        Same(o.Files, 3, "files"); That(File.Exists(keep), "other files stay"); That(!Directory.Exists(a + @"\gone"), "folder removed"); Same(File.ReadAllText(mark).Replace("\r\n", ","), "first,second,", "order");
    }

    [Test("script: refuses dangerous paths and registry keys whatever the script says")]
    static void Refuses()
    {
        var s = Parse("File1=DeleteDir|%WinDir%\nFile2=DeleteFile|C:\\*.*|RECURSE\nFile3=DeleteDir|%UserProfile%\nFile4=DeleteRegKey|HKLM\\SYSTEM\\CurrentControlSet\nFile5=DeleteRegKey|HKCU\\Software\nFile6=DeleteRegKey|HKCU\\Software\\Microsoft\nFile7=DeleteDir|%ProgramData%\\Microsoft\\Network\\Downloader\\*.*\nFile8=DeleteRegKey|HKCR\\.exe\nFile9=DeleteRegKey|HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Explorer\\VolumeCaches\\Update Cleanup\nFile10=DeleteDir|%WinDir%\\System32\\catroot2");
        Same(s.Steps.Count(x => x.Verdict == Verdict.Refused), 10, "refused steps");
        foreach (bool system in new[] { false, true }) Same(s.Run(system, true, CancellationToken.None, null).Files, 0, "deleted");
    }

    [Test("script: personal folders need an explicit yes")]
    static void Personal()
    {
        string temp = Environment.GetEnvironmentVariable("TEMP"); string f = Put(@"mine\letter.doc");
        try
        {
            Environment.SetEnvironmentVariable("TEMP", @"C:\Windows\Temp");
            // With TEMP elsewhere the test folder is just a folder below AppData\Local\Temp, so use a name outside it.
            var s = Parse($"File1=DeleteFile|{Where.Profile}\\Documents\\disktidy-none\\*.*"); That(s.MustAsk, "must ask");
        }
        finally { Environment.SetEnvironmentVariable("TEMP", temp); }
        That(File.Exists(f), "file");
    }

    [Test("script: a command that waits for input ends by itself")]
    static void Prompt()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        RunResult r = Shell.Run(Shell.Tool("cmd.exe"), "/d /s /c \"set /p x=Really? & echo done\"", TimeSpan.FromSeconds(10));
        That(clock.ElapsedMilliseconds < 5000, "waited"); That(r.Output.Contains("done"), "output");
        r = Shell.Run(Shell.Tool("ping.exe"), "-n 30 127.0.0.1", TimeSpan.FromSeconds(1)); That(r.TimedOut, "time limit"); 
    }

    [Test("script: registry keys are backed up before they are removed")]
    static void RegistryBackup()
    {
        Settings.Load(Box); string path = @"Software\DiskTidyTest\Child" + Guid.NewGuid().ToString("N");
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(path)) k.SetValue("v", "hello");
        try
        {
            Parse("File1=DeleteRegKey|HKCU\\" + path).Run(false, false, CancellationToken.None, null);
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(path)) That(k == null, "key removed");
            string[] backups = Directory.GetFiles(Path.Combine(Box, "Registry backup")); Same(backups.Length, 1, "backups"); That(File.ReadAllText(backups[0]).Contains("hello"), "backup content");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(@"Software\DiskTidyTest", false); }
    }
}
