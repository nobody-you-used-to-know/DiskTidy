using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace DiskTidy.Core;

internal enum Level
{
    /// <summary>Nobody will miss it.</summary>
    Recommended,
    /// <summary>Safe, but it costs something, such as a slower first start or a lost diagnostic file.</summary>
    Thorough,
    /// <summary>Can't be undone, or doesn't really help. Only when ticked by hand.</summary>
    ByHand
}

internal sealed class ScanContext
{
    public ScanPool Pool; public CancellationToken Token; public int TempDays = 7, DownloadDays = 90;
    /// <summary>Nobody is waiting for this check. It may reuse what can't have changed.</summary>
    public bool Quick;
}

internal sealed class CleanContext
{
    public CancellationToken Token; public int TempDays = 7, DownloadDays = 90;
    /// <summary>Running with administrator rights: links in the path are refused.</summary>
    public bool System;
    /// <summary>The user confirmed this item although it can hold things they need.</summary>
    public bool Agreed;
    public Action<string> Log; public Action<long, long, string> Progress;
    public DeleteRules Rules(int days = 0) => new() { Token = Token, Strict = System, Agreed = Agreed, Cutoff = days > 0 ? DateTime.UtcNow.AddDays(-days).ToFileTimeUtc() : 0 };
}

/// <summary>One line in the list.</summary>
internal abstract class CleanItem
{
    public string Id, Group; public Level Level = Level.Recommended;
    /// <summary>Machine-wide files: cleaned by the elevated helper.</summary>
    public bool Admin;
    /// <summary>Runs code of others, so it lives in the helper process even without administrator rights.</summary>
    public bool Hosted;
    /// <summary>Always asks before it runs.</summary>
    public bool Confirm;
    /// <summary>Takes so long to check that it is shown meanwhile, instead of popping up long after everything else.</summary>
    public bool Slow;
    public bool FreesSpace = true;
    /// <summary>Goes to the Recycle Bin first, so it is shown with its size but not counted as freed.</summary>
    public bool ViaBin;

    public virtual string Title => Text.Get("item." + Id);
    public virtual string About => Text.Get("item." + Id + ".about");
    public virtual string Caution => Text.Find("item." + Id + ".caution");

    public abstract Task<ScanOutcome> Scan(ScanContext c);
    public abstract CleanOutcome Clean(CleanContext c);

    /// <summary>Files that show whether a program that owns this item's files is open.</summary>
    public virtual IEnumerable<string> LockFiles() => Enumerable.Empty<string>();

    protected static ScanOutcome Finish(ScanOutcome o, bool exists)
    {
        o.Places.Sort((a, b) => b.Size.CompareTo(a.Size));
        o.State = o.Files > 0 ? ScanState.Ready : o.Partial ? ScanState.Locked : exists ? ScanState.Nothing : ScanState.NotHere;
        return o;
    }
}

/// <summary>A place on disk that an item covers.</summary>
internal sealed class Spot
{
    public string Folder; public Wildcard Pattern = Wildcard.All; public bool Recurse = true;
    /// <summary>Only files that nobody touched for this many days.</summary>
    public int Days;
    /// <summary>Judge each entry of the folder as a whole: it goes only if nothing in it is recent and no program in it runs.</summary>
    public bool Whole;
    /// <summary>Programs can run straight from this folder. It is left alone while one does.</summary>
    public bool RunsPrograms;
}

internal sealed class FolderItem : CleanItem
{
    public Func<int, IEnumerable<Spot>> Spots; public string[] Services;

    public override string About => Text.Format("item." + Id + ".about", Text.Days(Settings.TempDays));

    IEnumerable<Spot> Existing(int days) => Spots(days).Where(s => s.Folder != null && Native.FolderExists(s.Folder));

    public override async Task<ScanOutcome> Scan(ScanContext c)
    {
        var o = new ScanOutcome(); var jobs = new List<(Spot spot, Task<ScanTotals> totals)>(); bool exists = false;
        foreach (Spot s in Existing(c.TempDays))
        {
            exists = true;
            long cutoff = s.Days > 0 ? DateTime.UtcNow.AddDays(-s.Days).ToFileTimeUtc() : 0;
            jobs.Add((s, s.Whole ? Sum(OldEntries(s.Folder, cutoff, c.Pool, o), o) : c.Pool.Measure(s.Folder, s.Pattern, s.Recurse, cutoff).Completion));
        }
        foreach (var (spot, totals) in jobs)
        {
            ScanTotals t = await totals.ConfigureAwait(false);
            if (t.Denied > 0) o.Partial = true;
            o.Size += t.OnDisk; o.Files += t.Files;
            if (t.Files > 0 && !spot.Whole) o.Places.Add(new Place { Path = spot.Pattern.MatchesAll ? spot.Folder : Path.Combine(spot.Folder, spot.Pattern.Text), Size = t.OnDisk, Files = t.Files });
        }
        return Finish(o, exists);
    }

    static async Task<ScanTotals> Sum(Task<List<(string path, ScanTotals t)>> entries, ScanOutcome o)
    {
        var sum = new ScanTotals();
        foreach (var (path, t) in await entries.ConfigureAwait(false)) { sum.Add(t); lock (o) o.Places.Add(new Place { Path = path, Size = t.OnDisk, Files = Math.Max(1, t.Files) }); sum.Files = Math.Max(sum.Files, 1); }
        return sum;
    }

    /// <summary>Entries in which nothing at all was created, changed or opened since the cutoff.</summary>
    internal static async Task<List<(string path, ScanTotals t)>> OldEntries(string folder, long cutoff, ScanPool pool, ScanOutcome kept = null)
    {
        var old = new List<(string, ScanTotals)>(); var jobs = new List<(Entry e, ScanJob job)>();
        HashSet<string> own = Guard.Stays(folder);
        foreach (Entry e in DirReader.List(folder))
        {
            // "Low" carries a special permission that Windows doesn't put back.
            bool stays = e.IsSpecial || e.Newest >= cutoff || e.Name.Equals("Low", StringComparison.OrdinalIgnoreCase) || own.Contains(e.Name);
            if (stays && kept == null) continue;
            string path = Path.Combine(folder, e.Name);
            if (e.IsDirectory && !e.IsLink && !e.IsSpecial) jobs.Add((e, pool.Measure(path)));
            else if (stays) { if (e.Newest >= cutoff) Keep(e.OnDisk); }
            else old.Add((path, new ScanTotals { Files = 1, Bytes = e.Size, OnDisk = e.OnDisk }));
        }
        foreach (var (e, job) in jobs)
        {
            ScanTotals t = await job.Completion.ConfigureAwait(false);
            bool recent = e.Newest >= cutoff || t.Newest >= cutoff, stays = recent || t.Denied > 0 || e.Name.Equals("Low", StringComparison.OrdinalIgnoreCase) || own.Contains(e.Name);
            if (recent) Keep(t.OnDisk); else if (!stays) old.Add((Path.Combine(folder, e.Name), t));
        }
        return old;
        void Keep(long size) { if (kept != null) lock (kept) kept.Kept += size; }
    }

    public override CleanOutcome Clean(CleanContext c)
    {
        var o = new CleanOutcome();
        void Work()
        {
            foreach (Spot s in Existing(c.TempDays))
            {
                if (c.Token.IsCancellationRequested) return;
                var tally = new DeleteTally(); DeleteRules rules = c.Rules(s.Days); rules.Pattern = s.Pattern; rules.Recurse = s.Recurse;
                c.Progress?.Invoke(o.Bytes, 0, s.Folder);
                if (s.RunsPrograms && SafeDelete.RunsFrom(s.Folder)) { o.InUse++; o.Problem ??= "problem.inuse"; c.Log?.Invoke(Text.Format("log.refused", s.Folder, Text.Get("problem.inuse"))); continue; }
                if (s.Whole)
                {
                    using var pool = new ScanPool(c.Token);
                    try { SafeDelete.Entries(s.Folder, OldEntries(s.Folder, rules.Cutoff, pool).GetAwaiter().GetResult().Select(e => Path.GetFileName(e.path)).ToList(), rules, tally, skipRunning: true); }
                    catch (OperationCanceledException) { }
                }
                else SafeDelete.Contents(s.Folder, rules, tally);
                o.Add(tally);
                c.Log?.Invoke(Text.Format("log.deleted", s.Pattern.MatchesAll ? s.Folder : Path.Combine(s.Folder, s.Pattern.Text), Size.Count(tally.Files), Size.Text(tally.Bytes)));
                if (tally.Problem != null) c.Log?.Invoke(Text.Format("log.refused", s.Folder, Text.Get(tally.Problem)));
            }
        }
        if (Services != null) Shell.WithServicesStopped(Services, Work); else Work();
        return o;
    }
}

/// <summary>The web caches of one browser, or of all other apps together.</summary>
internal sealed class AppCacheItem : CleanItem
{
    public Func<List<AppCache>> Find; public string Name;
    public override string Title => Name ?? base.Title;
    public override string About => Text.Get(Name != null ? "item.browser.about" : "item." + Id + ".about");

    public override async Task<ScanOutcome> Scan(ScanContext c)
    {
        var o = new ScanOutcome(); List<AppCache> caches = await Task.Run(Find).ConfigureAwait(false);
        var jobs = caches.Select(a => (app: a, jobs: a.Folders.Select(f => (folder: f, job: c.Pool.Measure(f))).ToList())).ToList();
        foreach (var (app, list) in jobs)
        {
            var sum = new ScanTotals();
            foreach (var (folder, job) in list)
            {
                ScanTotals t = await job.Completion.ConfigureAwait(false); sum.Add(t);
                if (Name != null && t.Files > 0) o.Places.Add(new Place { Path = folder, Size = t.OnDisk, Files = t.Files });
            }
            if (sum.Files == 0) continue;
            o.Size += sum.OnDisk; o.Files += sum.Files;
            if (Name == null) o.Places.Add(new Place { Path = app.Name, Size = sum.OnDisk, Files = sum.Files });
            if (app.Running) o.Open.Add(app.Name);
        }
        return Finish(o, caches.Count > 0);
    }

    public override IEnumerable<string> LockFiles() => Find().SelectMany(a => a.LockFiles).Where(Locks.Busy);

    public override CleanOutcome Clean(CleanContext c)
    {
        var o = new CleanOutcome();
        foreach (AppCache app in Find())
        {
            if (c.Token.IsCancellationRequested) break;
            if (app.Running) { o.InUse++; o.Problem ??= "problem.running"; c.Log?.Invoke(Text.Format("log.running", app.Name)); continue; }
            c.Progress?.Invoke(o.Bytes, 0, app.Name);
            var tally = new DeleteTally();
            foreach (string f in app.Folders) SafeDelete.Contents(f, c.Rules(), tally);
            o.Add(tally);
            c.Log?.Invoke(Text.Format("log.deleted", app.Name, Size.Count(tally.Files), Size.Text(tally.Bytes)));
        }
        return o;
    }
}

/// <summary>One of Windows' own cleanup plug-ins.</summary>
internal sealed class HandlerItem : CleanItem
{
    public string Key; public bool Known;
    string _name, _about;
    public override string Title => Known ? Text.Get("win." + Key) : _name ?? Key;
    public override string About => Known ? Text.Get("win." + Key + ".about") : _about ?? "";
    public override string Caution => Known ? Text.Find("win." + Key + ".caution") : null;

    // Plug-ins that share a file may share state, so only one of them runs at a time.
    static readonly Dictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);

    object Gate()
    {
        string dll = "?";
        try
        {
            using RegistryKey key = Registry.LocalMachine.OpenSubKey(WindowsHandler.RegistryPath + "\\" + Key);
            using RegistryKey server = Registry.ClassesRoot.OpenSubKey(@"CLSID\" + key?.GetValue("") + @"\InprocServer32");
            dll = server?.GetValue("") as string ?? "?";
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        lock (Gates) { if (!Gates.TryGetValue(dll, out object gate)) Gates[dll] = gate = new object(); return gate; }
    }

    public void SetTexts(string name, string about) { _name = name; _about = about; }

    /// <summary>Exchangeable for tests.</summary>
    internal Func<WindowsHandler> Opener;
    WindowsHandler Open() => Opener != null ? Opener() : WindowsHandler.Open(Key, Where.Drive);

    public override Task<ScanOutcome> Scan(ScanContext c) => Task.FromResult(WindowsHandler.OnStaThread(() =>
    {
        lock (Gate())
        {
            for (bool again = false; ; again = true)
            {
                c.Token.ThrowIfCancellationRequested();
                using (WindowsHandler h = Open())
                {
                    long size = h?.Measure(c.Token) ?? 0;
                    if (h is { Failed: false })
                    {
                        // -1 means that the plug-in found something, but can't tell how much.
                        var o = new ScanOutcome { Size = size, Files = size != 0 ? 1 : 0, State = size != 0 ? ScanState.Ready : ScanState.Nothing };
                        if (!Known) o.Places.Add(new Place { Path = h.Name + "\n" + h.Description });
                        return o;
                    }
                }
                // Windows can be busy for a moment. An error is no proof that there is nothing to clean.
                if (again) return new ScanOutcome { State = ScanState.Failed };
                Thread.Sleep(400);
            }
        }
    }));

    public override CleanOutcome Clean(CleanContext c) => Key == Updates.Key ? new UpdateCleanup { Plugin = check => Purge(c, check) }.Run(c) : Purge(c, true);

    /// <summary>Lets the plug-in clean and then asks a fresh one what is left, because "done" alone doesn't say that anything went.</summary>
    CleanOutcome Purge(CleanContext c, bool check) => WindowsHandler.OnStaThread(() =>
    {
        var o = new CleanOutcome();
        lock (Gate())
        {
            long size, freed = 0, left = 0; bool ok;
            using (WindowsHandler h = Open())
            {
                size = h?.Measure(c.Token) ?? 0;
                if (h is not { Failed: false }) { o.Problem = "problem.handler"; return o; }
                if (size == 0) return o;
                ok = h.Purge(c.Token, (done, total, status) => { freed = Math.Max(freed, done); c.Progress?.Invoke(done, Math.Max(total, size), status); });
            }
            if (check) using (WindowsHandler h = Open()) left = Math.Max(0, h?.Measure(c.Token) ?? 0);
            o.Bytes = size < 0 ? freed : check ? Math.Max(0, size - left) : ok ? size : Math.Min(freed, size);
            if (ok) o.Commands = 1;
            if (!ok || (size > 0 && left >= size)) o.Problem = "problem.handler";
            c.Log?.Invoke(Text.Format("log.handler", Title, Size.Text(o.Bytes)));
            return o;
        }
    });
}

/// <summary>Things that aren't a folder, such as the Recycle Bin or the clipboard.</summary>
internal sealed class ActionItem : CleanItem
{
    public Func<ScanContext, ScanOutcome> Look; public Func<CleanContext, CleanOutcome> Do;
    public override string About => Text.Format("item." + Id + ".about", Text.Days(Settings.DownloadDays));
    public override Task<ScanOutcome> Scan(ScanContext c) => Task.Run(() => Look(c));
    public override CleanOutcome Clean(CleanContext c) => Do(c);
}

/// <summary>A Cleanmgr+ rule file as a line in the list.</summary>
internal sealed class ScriptItem : CleanItem
{
    public readonly CleanScript Script;
    public ScriptItem(CleanScript s)
    {
        Script = s; Id = "script:" + Path.GetFileName(s.File); Group = "scripts"; Level = Level.ByHand; Admin = s.NeedsAdmin; Confirm = s.MustAsk || s.RunsCommands;
    }
    public override string Title => Script.Title;
    public override string About => Script.Description ?? "";
    public override string Caution => Script.Warning;
    public override Task<ScanOutcome> Scan(ScanContext c) => Script.Preview(c.Pool);
    public override IEnumerable<string> LockFiles() => Enumerable.Empty<string>();
    public override CleanOutcome Clean(CleanContext c) => Script.Run(c.System, c.Agreed, c.Token, c.Log);
}

internal static class Actions
{
    [StructLayout(LayoutKind.Sequential)] struct BinInfo { public int Size; public long Bytes, Items; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHQueryRecycleBinW(string root, ref BinInfo info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHEmptyRecycleBinW(IntPtr window, string root, uint flags);
    [DllImport("dnsapi.dll")] static extern int DnsFlushResolverCache();
    [DllImport("user32.dll", SetLastError = true)] static extern bool OpenClipboard(IntPtr window);
    [DllImport("user32.dll")] static extern bool EmptyClipboard();
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern int CountClipboardFormats();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileOperation { public IntPtr Window; public uint Function; public string From, To; public ushort Flags; public int Aborted; public IntPtr Mappings; public string Title; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperationW(ref FileOperation op);

    public static ScanOutcome BinSize(ScanContext _)
    {
        var info = new BinInfo { Size = Marshal.SizeOf<BinInfo>() };
        return SHQueryRecycleBinW(null, ref info) == 0 && info.Items > 0 ? new ScanOutcome { State = ScanState.Ready, Size = info.Bytes, Files = info.Items } : new ScanOutcome();
    }

    public static CleanOutcome EmptyBin(CleanContext c)
    {
        ScanOutcome before = BinSize(null); var o = new CleanOutcome();
        if (before.Files == 0) return o;
        int hr = SHEmptyRecycleBinW(IntPtr.Zero, null, 1 | 2 | 4);             // no question, no window, no sound
        ScanOutcome after = BinSize(null);
        o.Files = before.Files - after.Files; o.Bytes = Math.Max(0, before.Size - after.Size); o.InUse = after.Files;
        if (hr != 0 && o.Files == 0) o.Problem = "problem.open";
        return o;
    }

    public static CleanOutcome FlushDns(CleanContext c) => new() { Commands = DnsFlushResolverCache() != 0 ? 1 : 0 };

    public static ScanOutcome ClipboardFilled(ScanContext _) => new() { State = CountClipboardFormats() > 0 || HistoryOn ? ScanState.Ready : ScanState.Nothing, Files = 1 };

    static bool HistoryOn { get { using RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Clipboard"); return k?.GetValue("EnableClipboardHistory") is 1; } }

    public static CleanOutcome ClearClipboard(CleanContext c)
    {
        var o = new CleanOutcome();
        for (int i = 0; i < 10; i++)
        {
            if (OpenClipboard(IntPtr.Zero)) { EmptyClipboard(); CloseClipboard(); o.Commands = 1; break; }
            Thread.Sleep(30);
        }
        if (o.Commands == 0) o.Problem = "problem.open";
        // Win+V history. Pinned entries stay, that is how Windows does it.
        if (HistoryOn)
        {
            object cleared = null;
            try { cleared = Type.GetType("Windows.ApplicationModel.DataTransfer.Clipboard, Windows, ContentType=WindowsRuntime")?.GetMethod("ClearHistory")?.Invoke(null, null); } catch (Exception e) when (e is System.Reflection.TargetInvocationException or TypeLoadException) { }
            if (cleared is not true) o.Problem = "problem.open";
        }
        return o;
    }

    static readonly string[] Lists = { @"Software\Microsoft\Windows\CurrentVersion\Explorer\RunMRU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\TypedPaths" };

    public static ScanOutcome RunHistory(ScanContext _)
    {
        long n = 0;
        foreach (string path in Lists) { using RegistryKey k = Registry.CurrentUser.OpenSubKey(path); if (k != null) n += k.GetValueNames().Count(v => v != "MRUList" && v != ""); }
        return new ScanOutcome { Files = n, State = n > 0 ? ScanState.Ready : ScanState.Nothing };
    }

    public static CleanOutcome ClearRunHistory(CleanContext c)
    {
        var o = new CleanOutcome();
        foreach (string path in Lists)
        {
            using RegistryKey k = Registry.CurrentUser.OpenSubKey(path, true);
            foreach (string v in k?.GetValueNames() ?? new string[0]) if (v != "") { k.DeleteValue(v, false); if (v != "MRUList") o.Files++; }
        }
        return o;
    }

    public static ScanOutcome OldDownloads(ScanContext c)
    {
        var o = new ScanOutcome();
        // If "Downloads" is a whole drive or a folder with other things in it, such as Documents, nobody can tell what was downloaded.
        if (Where.Downloads.Length <= 3 || Where.Personal.Count(p => Guard.IsInside(p, Where.Downloads)) > 1) { o.State = ScanState.NotHere; return o; }
        foreach (var (path, t) in FolderItem.OldEntries(Where.Downloads, DateTime.UtcNow.AddDays(-c.DownloadDays).ToFileTimeUtc(), c.Pool).GetAwaiter().GetResult())
        {
            if (Path.GetFileName(path).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            o.Size += t.OnDisk; o.Files += Math.Max(1, t.Files); o.Places.Add(new Place { Path = path, Size = t.OnDisk, Files = Math.Max(1, t.Files) });
        }
        o.Places.Sort((a, b) => b.Size.CompareTo(a.Size));
        o.State = o.Files > 0 ? ScanState.Ready : ScanState.Nothing;
        return o;
    }

    /// <summary>Moves one file to the Recycle Bin.</summary>
    public static bool Recycle(string file)
    {
        var op = new FileOperation { Function = 3, From = file + "\0\0", Flags = 0x40 | 0x10 | 0x4 | 0x4000 };
        return SHFileOperationW(ref op) == 0 && !Native.FileExists(file);
    }

    public static CleanOutcome RecycleDownloads(CleanContext c)
    {
        var o = new CleanOutcome();
        if (!c.Agreed) { o.Refused = 1; o.Problem = "guard.personal"; return o; }
        using var pool = new ScanPool(c.Token);
        ScanOutcome old = OldDownloads(new ScanContext { Pool = pool, Token = c.Token, DownloadDays = c.DownloadDays });
        if (old.Places.Count == 0) return o;
        // Recycle, no questions, no progress window, but do warn if something is too big for the bin and would be lost.
        var op = new FileOperation { Function = 3, From = string.Join("\0", old.Places.Select(p => p.Path)) + "\0\0", Flags = 0x40 | 0x10 | 0x4 | 0x4000 };
        int error = SHFileOperationW(ref op);
        foreach (Place p in old.Places) if (Native.FileExists(p.Path) || Native.FolderExists(p.Path)) o.InUse += p.Files; else o.Files += p.Files;
        if (error != 0 && o.Files == 0) o.Problem = "problem.open";
        c.Log?.Invoke(Text.Format("log.recycled", Size.Count(o.Files)));
        return o;
    }
}
