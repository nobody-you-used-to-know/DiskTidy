using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace DiskTidy.Core;

/// <summary>Bigger, reversible changes that give space back: hibernation, CompactOS and the component store.</summary>
internal static class Savers
{
    [DllImport("wofutil.dll", CharSet = CharSet.Unicode)]
    static extern int WofIsExternalFile(string file, out int external, out uint provider, IntPtr info, IntPtr size);

    /// <summary>The only things the elevated helper can be asked to do here. Nothing else is accepted.</summary>
    static readonly (string id, string tool, string arguments, int minutes)[] Commands =
    {
        ("hibernate.off", "powercfg.exe", "/hibernate off", 2), ("hibernate.reduced", "powercfg.exe", "/hibernate /type reduced", 2), ("hibernate.full", "powercfg.exe", "/hibernate /type full", 2), ("hibernate.on", "powercfg.exe", "/hibernate on", 2),
        ("compact.on", "compact.exe", "/compactos:always", 90), ("compact.off", "compact.exe", "/compactos:never", 90),
        ("store.analyze", "dism.exe", "/cleanup-image /analyzecomponentstore", 30), ("store.clean", "dism.exe", "/cleanup-image /startcomponentcleanup", 120),
        ("store.reset", "dism.exe", "/cleanup-image /startcomponentcleanup /resetbase", 120),
    };

    public static bool Knows(string id) => Commands.Any(c => c.id == id);

    static int _servicing;
    /// <summary>Windows' servicing tool is at work. Cancel doesn't stop it halfway, and the helper stays until it has finished.</summary>
    public static bool Servicing => _servicing > 0;

    /// <summary>Runs DISM on the running Windows, in English, so its answers are the same everywhere.</summary>
    public static RunResult Dism(string arguments, Action<string> line) => Dism(arguments, line, 120);
    static RunResult Dism(string arguments, Action<string> line, int minutes)
    {
        Interlocked.Increment(ref _servicing);
        try { return Shell.Run(Shell.Tool("dism.exe"), "/online /english " + arguments, TimeSpan.FromMinutes(minutes), CancellationToken.None, line); }
        finally { Interlocked.Decrement(ref _servicing); }
    }

    /// <summary>The percentage in a line of a tool's progress bar, or null if there is none.</summary>
    public static int? Percent(string line) => Regex.Match(line ?? "", @"(\d{1,3})(?:[.,]\d+)?\s*%") is { Success: true } m ? Math.Min(100, int.Parse(m.Groups[1].Value)) : null;

    public static RunResult Run(string id, CancellationToken token, Action<string> line)
    {
        var c = Commands.First(x => x.id == id);
        if (id.StartsWith("store.", StringComparison.Ordinal))
        {
            // Old updates that Windows would leave out go first, so that its cleanup can take their files along.
            string first = "";
            if (id == "store.clean" && Updates.Read() is { Restart: false } list)
                foreach (OldUpdate u in list.Old.Where(u => u.Stuck))
                {
                    RunResult gone = Dism(UpdateCleanup.Removal(u), line); gone.Output = first += gone.Output;
                    if (gone.Restart) return gone;                                 // until then Windows refuses to clean up
                }
            RunResult store = Dism(c.arguments, line, c.minutes); store.Output = first + store.Output;
            return store;
        }
        RunResult r = Shell.Run(Shell.Tool(c.tool), c.arguments, TimeSpan.FromMinutes(c.minutes), token, line);
        // "reduced" and "full" only change the size, hibernation itself has to be on for that.
        if (!r.Ok && id is "hibernate.reduced" or "hibernate.full" && Shell.Run(Shell.Tool("powercfg.exe"), "/hibernate on", TimeSpan.FromMinutes(2), token).Ok)
            r = Shell.Run(Shell.Tool(c.tool), c.arguments, TimeSpan.FromMinutes(c.minutes), token, line);
        return r;
    }

    /// <summary>Size of the hibernation file, 0 if there is none. The folder listing shows it even though nobody may open it.</summary>
    public static long HibernationFile()
    {
        foreach (Entry e in DirReader.List(Where.Drive)) if (e.Name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase)) return Math.Max(e.OnDisk, e.Size);
        return 0;
    }

    /// <summary>
    /// Whether Windows' own files are compressed. Looks at the files, because the text that compact.exe prints differs per
    /// language.
    /// </summary>
    public static bool IsCompact()
    {
        string[] probes = { "explorer.exe", @"System32\shell32.dll", @"System32\mshtml.dll", @"System32\windows.storage.dll", @"System32\twinui.dll", @"System32\edgehtml.dll", @"System32\mfcore.dll" };
        int seen = 0, compact = 0;
        foreach (string p in probes.Select(p => Path.Combine(Where.Windows, p)).Where(File.Exists))
        {
            if (WofIsExternalFile(p, out int external, out uint provider, IntPtr.Zero, IntPtr.Zero) < 0) continue;
            seen++; if (external != 0 && provider == 2) compact++;
        }
        return seen > 0 && compact * 2 > seen;
    }

    public sealed class StoreReport { public string Actual, Shared, Backups, LastCleaned; public bool? Recommended; }

    /// <summary>Reads DISM's analysis. It was started with /english, so the labels are the same on every Windows.</summary>
    public static StoreReport ReadStore(string output)
    {
        string Value(string label) => Regex.Match(output, Regex.Escape(label) + @"\s*:\s*(.+)") is { Success: true } m ? m.Groups[1].Value.Trim() : null;
        string yes = Value("Component Store Cleanup Recommended");
        return new StoreReport
        {
            Actual = Value("Actual Size of Component Store"), Shared = Value("Shared with Windows"), Backups = Value("Backups and Disabled Features"),
            LastCleaned = Value("Date of Last Cleanup"), Recommended = yes == null ? null : yes.StartsWith("Yes", StringComparison.OrdinalIgnoreCase)
        };
    }
}
