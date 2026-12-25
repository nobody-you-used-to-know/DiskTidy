using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DiskTidy.Core;

internal sealed class DeleteRules
{
    public Wildcard Pattern = Wildcard.All;
    public bool Recurse = true;
    /// <summary>File time. Only files last touched before this are removed; 0 means any age.</summary>
    public long Cutoff;
    /// <summary>For the elevated helper: refuse the job if any part of the path is a link.</summary>
    public bool Strict;
    /// <summary>The user explicitly agreed to delete in a place that can hold things they need.</summary>
    public bool Agreed;
    /// <summary>Delete files but leave every folder. The engine sets this itself for Windows' log folders.</summary>
    public bool KeepFolders;
    public CancellationToken Token;
}

internal sealed class DeleteTally
{
    public long Files, Folders, Links, Bytes, InUse, Denied, Special;
    public string Problem;
    public long Skipped => InUse + Denied + Special;
}

/// <summary>
/// Deletes by handle, never by path. A folder is opened once and everything below it is opened relative to that handle with
/// "open the link itself" set, so junctions and symbolic links are removed as links and their targets are never reached,
/// even if someone swaps a folder for a link while the deletion is running.
/// </summary>
internal static unsafe class SafeDelete
{
    /// <summary>Removes what is inside a folder and keeps the folder itself.</summary>
    public static void Contents(string folder, DeleteRules rules, DeleteTally tally)
    {
        IntPtr h = OpenRoot(folder, rules, out string problem);
        if (h == IntPtr.Zero) { tally.Problem ??= problem; return; }
        try { Children(h, rules, tally, true, Guard.Stays(folder)); }
        finally { Native.CloseHandle(h); }
    }

    /// <summary>Removes named entries of a folder, each one completely.</summary>
    public static void Entries(string folder, ICollection<string> names, DeleteRules rules, DeleteTally tally, bool skipRunning)
    {
        if (names.Count == 0) return;
        IntPtr h = OpenRoot(folder, rules, out string problem);
        if (h == IntPtr.Zero) { tally.Problem ??= problem; return; }
        try
        {
            var wanted = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            wanted.ExceptWith(Guard.Stays(folder));
            List<Entry> list = List(h, tally).FindAll(c => wanted.Contains(c.Name));
            Parallel.ForEach(list, Workers(rules), c =>
            {
                if (skipRunning && c.IsDirectory && !c.IsLink && HoldsRunningProgram(h, c.Name, 0)) { Interlocked.Increment(ref tally.InUse); return; }
                One(h, c, rules, tally);
            });
        }
        catch (OperationCanceledException) { }
        finally { Native.CloseHandle(h); }
    }

    static ParallelOptions Workers(DeleteRules r) => new() { MaxDegreeOfParallelism = Math.Max(2, Math.Min(8, Environment.ProcessorCount)), CancellationToken = r.Token };

    static IntPtr OpenRoot(string folder, DeleteRules rules, out string problem)
    {
        Verdict verdict = Guard.Check(folder, rules.Pattern, rules.Recurse, out problem);
        if (verdict == Verdict.Refused || (verdict == Verdict.Ask && !rules.Agreed)) return IntPtr.Zero;
        folder = Guard.Normalize(folder);
        rules.KeepFolders |= Guard.FoldersStay(folder);
        IntPtr h = OpenFolder(folder, rules.Strict, out problem);
        if (h == IntPtr.Zero || rules.Strict) return h;
        // As the signed-in user a relocated folder is fine, but the place it really leads to must pass the guard as well.
        string real = Native.FinalPath(h);
        if (real == null || real.TrimEnd('\\').Equals(folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return h;
        rules.KeepFolders |= Guard.FoldersStay(real);
        if (Guard.MayLeadTo(real, rules.Pattern, rules.Recurse, rules.Agreed)) return h;
        Native.CloseHandle(h);
        problem = "problem.link";
        return IntPtr.Zero;
    }

    static IntPtr OpenFolder(string folder, bool strict, out string problem)
    {
        const uint access = Native.FILE_LIST_DIRECTORY | Native.FILE_TRAVERSE | Native.SYNCHRONIZE;
        problem = null;
        IntPtr h;
        if (!strict)
        {
            h = Native.CreateFileW(Native.Extended(folder), access, Native.SHARE_ALL, IntPtr.Zero, Native.OPEN_EXISTING, Native.FLAG_BACKUP, IntPtr.Zero);
            if (Native.Valid(h)) return h;
            problem = Marshal.GetLastWin32Error() == 5 ? "problem.denied" : "problem.open";
            return IntPtr.Zero;
        }
        // With administrator rights: start at the volume and refuse any reparse point on the way down.
        string root = Path.GetPathRoot(folder), below = folder.Substring(root.Length);
        IntPtr volume = Native.CreateFileW(Native.Extended(root), access, Native.SHARE_ALL, IntPtr.Zero, Native.OPEN_EXISTING, Native.FLAG_BACKUP, IntPtr.Zero);
        if (!Native.Valid(volume)) { problem = "problem.open"; return IntPtr.Zero; }
        if (below.Length == 0) return volume;
        int status = Native.OpenRelative(volume, below, access, Native.O_DIRECTORY | Native.O_SYNC | Native.O_BACKUP, Native.OBJ_DONT_REPARSE, out h);
        Native.CloseHandle(volume);
        if (status >= 0) return h;
        problem = status == Native.STATUS_REPARSE_POINT_ENCOUNTERED ? "problem.link" : status == Native.STATUS_ACCESS_DENIED ? "problem.denied" : "problem.open";
        return IntPtr.Zero;
    }

    /// <summary>Removes the folder itself if nothing is left in it. Folders directly inside Windows and its log folders always stay.</summary>
    public static void EmptyFolder(string folder, DeleteRules rules)
    {
        if (Guard.Check(folder, null, true, out _) == Verdict.Refused) return;
        folder = Guard.Normalize(folder);
        string parent = Path.GetDirectoryName(folder);
        if (parent == null || parent.Length <= 3 || parent.Equals(Where.Windows, StringComparison.OrdinalIgnoreCase) || rules.KeepFolders || Guard.FoldersStay(folder)) return;
        IntPtr p = OpenFolder(parent, rules.Strict, out _);
        if (p == IntPtr.Zero) return;
        if (Native.OpenRelative(p, Path.GetFileName(folder), Native.DELETE | Native.SYNCHRONIZE, Native.O_DIRECTORY | Native.O_SYNC | Native.O_BACKUP | Native.O_OPEN_REPARSE, 0, out IntPtr h) >= 0)
        {
            Native.MarkDeleted(h);                                             // refused by Windows unless it is empty
            Native.CloseHandle(h);
        }
        Native.CloseHandle(p);
    }

    // A snapshot, because deleting while listing can skip entries on FAT drives.
    static List<Entry> List(IntPtr folder, DeleteTally tally)
    {
        List<Entry> list = DirReader.List(folder, out int error);
        if (error == 5) Interlocked.Increment(ref tally.Denied);
        return list;
    }

    static void Children(IntPtr folder, DeleteRules rules, DeleteTally tally, bool top, HashSet<string> stays = null)
    {
        List<Entry> list = List(folder, tally);
        if (stays != null) list.RemoveAll(c => stays.Contains(c.Name));
        if (list.Count >= 128 || (top && list.Count > 1))
        {
            try
            {
                Parallel.ForEach(Partitioner.Create(0, list.Count, top && list.Count < 512 ? 1 : 64), Workers(rules), range =>
                {
                    for (int i = range.Item1; i < range.Item2; i++) One(folder, list[i], rules, tally);
                });
            }
            catch (OperationCanceledException) { }
        }
        else foreach (Entry c in list) One(folder, c, rules, tally);
    }

    static void One(IntPtr parent, Entry c, DeleteRules rules, DeleteTally tally)
    {
        if (rules.Token.IsCancellationRequested) return;
        if (c.IsSpecial) { Interlocked.Increment(ref tally.Special); return; }
        bool oldEnough = rules.Cutoff == 0 || c.Newest < rules.Cutoff;

        if (c.IsDirectory && !c.IsLink)
        {
            if (!rules.Recurse) return;
            const uint options = Native.O_DIRECTORY | Native.O_SYNC | Native.O_BACKUP | Native.O_OPEN_REPARSE;
            const uint access = Native.FILE_LIST_DIRECTORY | Native.FILE_TRAVERSE | Native.SYNCHRONIZE;
            bool mayRemove = rules.Pattern.MatchesAll && oldEnough && !rules.KeepFolders;
            int status = Native.OpenRelative(parent, c.Name, mayRemove ? access | Native.DELETE : access, options, 0, out IntPtr h);
            if (status < 0) { Count(status, tally); return; }
            try
            {
                Children(h, rules, tally, false);
                if (!mayRemove || rules.Token.IsCancellationRequested) return;
                status = Native.MarkDeleted(h);
                if (status >= 0) Interlocked.Increment(ref tally.Folders);
            }
            finally { Native.CloseHandle(h); }
            return;
        }

        if (!oldEnough || (c.IsDirectory && rules.KeepFolders)) return;
        if (c.IsLink ? !rules.Pattern.MatchesAll : !rules.Pattern.Matches(c.Name)) return;
        int s = Native.OpenRelative(parent, c.Name, Native.DELETE, (c.IsDirectory ? Native.O_DIRECTORY : Native.O_NON_DIRECTORY) | Native.O_BACKUP | Native.O_OPEN_REPARSE, 0, out IntPtr file);
        if (s >= 0)
        {
            s = Native.MarkDeleted(file);
            Native.CloseHandle(file);
        }
        if (s < 0) { Count(s, tally); return; }
        if (c.IsLink) Interlocked.Increment(ref tally.Links);
        else { Interlocked.Increment(ref tally.Files); Interlocked.Add(ref tally.Bytes, c.OnDisk); }
    }

    static void Count(int status, DeleteTally tally)
    {
        if (status is Native.STATUS_SHARING_VIOLATION or Native.STATUS_CANNOT_DELETE) Interlocked.Increment(ref tally.InUse);
        else if (status == Native.STATUS_ACCESS_DENIED) Interlocked.Increment(ref tally.Denied);
        // Not found or already being deleted: gone either way.
    }

    /// <summary>
    /// True if a program inside this folder is running. Windows refuses write access to a loaded .exe or .dll, which makes
    /// this a cheap test, and it keeps us from half-deleting an app that unpacked itself into Temp and is still in use.
    /// </summary>
    static bool HoldsRunningProgram(IntPtr parent, string name, int depth)
    {
        const uint options = Native.O_DIRECTORY | Native.O_SYNC | Native.O_BACKUP | Native.O_OPEN_REPARSE;
        if (depth > 12 || Native.OpenRelative(parent, name, Native.FILE_LIST_DIRECTORY | Native.FILE_TRAVERSE | Native.SYNCHRONIZE, options, 0, out IntPtr h) < 0) return false;
        try { return HoldsRunningProgram(h, depth); }
        finally { Native.CloseHandle(h); }
    }

    static bool HoldsRunningProgram(IntPtr folder, int depth)
    {
        foreach (Entry c in List(folder, new DeleteTally()))
        {
            if (c.IsLink || c.IsSpecial) continue;
            if (c.IsDirectory) { if (HoldsRunningProgram(folder, c.Name, depth + 1)) return true; continue; }
            if (!Program(c.Name)) continue;
            int s = Native.OpenRelative(folder, c.Name, Native.FILE_WRITE_DATA | Native.SYNCHRONIZE, Native.O_NON_DIRECTORY | Native.O_SYNC | Native.O_OPEN_REPARSE, 0, out IntPtr f);
            if (s >= 0) Native.CloseHandle(f);
            else if (s == Native.STATUS_SHARING_VIOLATION) return true;
        }
        return false;
    }

    /// <summary>The same for a folder given by its path.</summary>
    public static bool RunsFrom(string folder)
    {
        IntPtr h = OpenFolder(Guard.Normalize(folder), false, out _);
        if (h == IntPtr.Zero) return false;
        try { return HoldsRunningProgram(h, 0); }
        finally { Native.CloseHandle(h); }
    }

    static bool Program(string n) =>
        n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
        n.EndsWith(".pyd", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".node", StringComparison.OrdinalIgnoreCase);
}
