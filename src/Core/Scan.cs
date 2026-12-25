using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DiskTidy.Core;

/// <summary>One folder entry. Points into the read buffer, so it is only valid during the callback.</summary>
internal unsafe struct DirEntry
{
    public char* Name; public int NameLength;
    public long Created, Accessed, Written, Size, OnDisk;
    public uint Attributes, ReparseTag;

    public bool IsDirectory => (Attributes & 0x10) != 0;
    public bool IsReparse => (Attributes & 0x400) != 0;
    /// <summary>Junction, symbolic link or mount point: we may remove the link, never go through it.</summary>
    public bool IsLink => IsReparse && (ReparseTag & 0x20000000) != 0;
    /// <summary>Cloud placeholders and the like. Deleting one could delete the online copy, so they are left alone.</summary>
    public bool IsSpecial => IsReparse && !IsLink && (IsDirectory || ReparseTag is not (0x80000013 or 0x80000017));   // dedup and WOF compression are plain files
    public long Newest => Math.Max(Created, Math.Max(Accessed, Written));
}

/// <summary>A folder entry that can be kept.</summary>
internal struct Entry
{
    public string Name; public bool IsDirectory, IsLink, IsSpecial; public long Size, OnDisk, Newest;
}

internal static unsafe class DirReader
{
    public const int BufferSize = 64 * 1024;
    public delegate void Visitor(ref DirEntry entry);

    /// <summary>
    /// Lists an open folder in 64 KB batches. Size on disk comes with each entry, so no extra call per file is needed.
    /// Returns 0, or the Win32 error that stopped it.
    /// </summary>
    public static int Read(IntPtr folder, byte* buffer, Visitor visit)
    {
        int infoClass = 15;                                                    // FileFullDirectoryRestartInfo
        while (true)
        {
            if (Native.GetFileInformationByHandleEx(folder, infoClass, buffer, BufferSize) == 0)
            {
                int error = Marshal.GetLastWin32Error();
                return error is 18 or 2 ? 0 : error;                           // no more files
            }
            infoClass = 14;                                                    // FileFullDirectoryInfo
            for (byte* p = buffer; ;)
            {
                var e = new DirEntry
                {
                    Created = *(long*)(p + 8), Accessed = *(long*)(p + 16), Written = *(long*)(p + 24),
                    Size = *(long*)(p + 40), OnDisk = *(long*)(p + 48), Attributes = *(uint*)(p + 56),
                    NameLength = *(int*)(p + 60) / 2, ReparseTag = *(uint*)(p + 64), Name = (char*)(p + 68)
                };
                bool dots = e.Name[0] == '.' && (e.NameLength == 1 || (e.NameLength == 2 && e.Name[1] == '.'));
                if (!dots) visit(ref e);
                uint next = *(uint*)p;
                if (next == 0) break;
                p += next;
            }
        }
    }

    /// <summary>Everything in an open folder at this moment.</summary>
    public static List<Entry> List(IntPtr folder, out int error)
    {
        var list = new List<Entry>();
        byte* buffer = (byte*)Marshal.AllocHGlobal(BufferSize);
        try
        {
            error = Read(folder, buffer, (ref DirEntry e) => list.Add(new Entry
            {
                Name = new string(e.Name, 0, e.NameLength), IsDirectory = e.IsDirectory, IsLink = e.IsLink, IsSpecial = e.IsSpecial,
                Size = e.Size, OnDisk = e.OnDisk, Newest = e.IsDirectory ? Math.Max(e.Created, e.Written) : e.Newest
            }));
        }
        finally { Marshal.FreeHGlobal((IntPtr)buffer); }
        return list;
    }

    /// <summary>The same by path. Empty if the folder is missing or can't be read.</summary>
    public static List<Entry> List(string folder, out int error)
    {
        IntPtr h = Native.CreateFileW(Native.Extended(folder), Native.FILE_LIST_DIRECTORY | Native.SYNCHRONIZE, Native.SHARE_ALL, IntPtr.Zero, Native.OPEN_EXISTING, Native.FLAG_BACKUP, IntPtr.Zero);
        if (!Native.Valid(h)) { error = Marshal.GetLastWin32Error(); return new List<Entry>(); }
        try { return List(h, out error); }
        finally { Native.CloseHandle(h); }
    }

    public static List<Entry> List(string folder) => List(folder, out _);
}

internal sealed class ScanTotals
{
    public long Files, Folders, Bytes, OnDisk, Denied, Newest;

    public void Add(ScanTotals o)
    {
        Files += o.Files; Folders += o.Folders; Bytes += o.Bytes; OnDisk += o.OnDisk; Denied += o.Denied;
        Newest = Math.Max(Newest, o.Newest);
    }
}

internal struct FileHit { public string Path; public long OnDisk; }

internal sealed class ScanJob
{
    internal Wildcard Pattern; internal bool Recurse; internal long Cutoff; internal List<FileHit> Hits;
    internal int Pending = 1;
    internal readonly ScanTotals Totals = new();
    internal readonly TaskCompletionSource<ScanTotals> Source = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<ScanTotals> Completion => Source.Task;
}

/// <summary>
/// Measures many folders at once with a small, fixed set of threads that share one queue. However many items are scanned
/// together, the disk only ever sees this many requests.
/// </summary>
internal sealed unsafe class ScanPool : IDisposable
{
    struct Node { public ScanJob Job; public string Path; }

    readonly ConcurrentBag<Node> _queue = new();
    readonly SemaphoreSlim _signal = new(0);
    readonly Thread[] _threads;
    readonly CancellationToken _token;
    int _idle; volatile bool _stop;

    public ScanPool(CancellationToken token = default, int threads = 0)
    {
        _token = token;
        if (threads <= 0) threads = Native.IsSpinningDisk(Environment.SystemDirectory) ? 2 : Math.Max(2, Math.Min(8, Environment.ProcessorCount));
        _threads = new Thread[threads];
        for (int i = 0; i < threads; i++)
        {
            _threads[i] = new Thread(Run, 256 * 1024) { IsBackground = true, Name = "scan" };
            _threads[i].Start();
        }
    }

    /// <summary>Counts files under a folder. <paramref name="cutoff"/> (file time) limits it to files last touched before then.</summary>
    public ScanJob Measure(string folder, Wildcard pattern = null, bool recurse = true, long cutoff = 0, bool collect = false)
    {
        var job = new ScanJob { Pattern = pattern ?? Wildcard.All, Recurse = recurse, Cutoff = cutoff, Hits = collect ? new List<FileHit>() : null };
        Push(new Node { Job = job, Path = folder });
        return job;
    }

    void Push(Node n)
    {
        _queue.Add(n);
        Thread.MemoryBarrier();
        if (Volatile.Read(ref _idle) > 0) _signal.Release();
    }

    void Run()
    {
        byte* buffer = (byte*)Marshal.AllocHGlobal(DirReader.BufferSize);
        try
        {
            while (true)
            {
                if (_queue.TryTake(out Node n)) { Visit(n, buffer); continue; }
                if (_stop) return;
                Interlocked.Increment(ref _idle);
                if (_queue.IsEmpty && !_stop) _signal.Wait();
                Interlocked.Decrement(ref _idle);
            }
        }
        finally { Marshal.FreeHGlobal((IntPtr)buffer); }
    }

    void Visit(Node n, byte* buffer)
    {
        ScanJob job = n.Job;
        long files = 0, folders = 0, bytes = 0, onDisk = 0, newest = 0; bool denied = false;
        List<FileHit> hits = job.Hits == null ? null : new List<FileHit>();
        if (!_token.IsCancellationRequested)
        {
            IntPtr h = Native.CreateFileW(Native.Extended(n.Path), Native.FILE_LIST_DIRECTORY | Native.SYNCHRONIZE, Native.SHARE_ALL,
                IntPtr.Zero, Native.OPEN_EXISTING, Native.FLAG_BACKUP, IntPtr.Zero);
            if (!Native.Valid(h)) denied = Marshal.GetLastWin32Error() == 5;
            else
            {
                int error = DirReader.Read(h, buffer, (ref DirEntry e) =>
                {
                    if (e.IsSpecial) return;
                    if (e.IsDirectory)
                    {
                        newest = Math.Max(newest, Math.Max(e.Created, e.Written));
                        folders++;
                        if (e.IsLink || !job.Recurse) return;
                        Interlocked.Increment(ref job.Pending);
                        Push(new Node { Job = job, Path = Join(n.Path, new string(e.Name, 0, e.NameLength)) });
                        return;
                    }
                    long touched = e.Newest;
                    newest = Math.Max(newest, touched);
                    if ((job.Cutoff != 0 && touched >= job.Cutoff) || !job.Pattern.Matches(e.Name, e.NameLength)) return;
                    files++;
                    if (!e.IsLink) { bytes += e.Size; onDisk += e.OnDisk; }
                    hits?.Add(new FileHit { Path = Join(n.Path, new string(e.Name, 0, e.NameLength)), OnDisk = e.OnDisk });
                });
                Native.CloseHandle(h);
                if (error == 5) denied = true;
            }
        }
        lock (job)
        {
            var t = job.Totals;
            t.Files += files; t.Folders += folders; t.Bytes += bytes; t.OnDisk += onDisk;
            t.Newest = Math.Max(t.Newest, newest);
            if (denied) t.Denied++;
            if (hits != null) job.Hits.AddRange(hits);
        }
        if (Interlocked.Decrement(ref job.Pending) == 0)
        {
            if (_token.IsCancellationRequested) job.Source.TrySetCanceled(); else job.Source.TrySetResult(job.Totals);
        }
    }

    static string Join(string folder, string name) => folder[folder.Length - 1] == '\\' ? folder + name : folder + "\\" + name;

    public void Dispose()
    {
        _stop = true;
        _signal.Release(_threads.Length);
    }
}
