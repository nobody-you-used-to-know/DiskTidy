using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DiskTidy.Core;

/// <summary>One message per line, fields separated by tabs.</summary>
internal static class Wire
{
    public static string Join(IEnumerable<string> fields) => string.Join("\t", fields.Select(f => (f ?? "").Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "")));

    public static string[] Split(string line) => line.Split('\t').Select(f =>
    {
        if (f.IndexOf('\\') < 0) return f;
        var sb = new StringBuilder(f.Length);
        for (int i = 0; i < f.Length; i++) sb.Append(f[i] != '\\' || i + 1 == f.Length ? f[i] : f[++i] switch { 't' => '\t', 'n' => '\n', var c => c });
        return sb.ToString();
    }).ToArray();

    public static IEnumerable<string> Pack(ScanOutcome o)
    {
        var f = new List<string> { ((int)o.State).ToString(), o.Size.ToString(), o.Files.ToString(), o.Partial ? "1" : "0", o.Problem, o.Kept.ToString(), o.Open.Count.ToString() };
        f.AddRange(o.Open);
        foreach (Place p in o.Places.Take(200)) f.AddRange(new[] { p.Path, p.Size.ToString(), p.Files.ToString() });
        return f;
    }

    public static ScanOutcome UnpackScan(string[] f, int i)
    {
        var o = new ScanOutcome { State = (ScanState)int.Parse(f[i]), Size = long.Parse(f[i + 1]), Files = long.Parse(f[i + 2]), Partial = f[i + 3] == "1", Problem = f[i + 4] == "" ? null : f[i + 4], Kept = long.Parse(f[i + 5]) };
        int open = int.Parse(f[i + 6]); i += 7;
        for (int n = 0; n < open; n++) o.Open.Add(f[i++]);
        for (; i + 2 < f.Length; i += 3) o.Places.Add(new Place { Path = f[i], Size = long.Parse(f[i + 1]), Files = long.Parse(f[i + 2]) });
        return o;
    }

    public static IEnumerable<string> Pack(CleanOutcome o) =>
        new[] { o.Files, o.Folders, o.Links, o.Bytes, o.InUse, o.Denied, o.Special, o.Refused, o.Commands }.Select(n => n.ToString()).Concat(new[] { o.Problem });

    public static CleanOutcome UnpackClean(string[] f, int i)
    {
        long N(int k) => long.Parse(f[i + k]);
        return new CleanOutcome { Files = N(0), Folders = N(1), Links = N(2), Bytes = N(3), InUse = N(4), Denied = N(5), Special = N(6), Refused = (int)N(7), Commands = (int)N(8), Problem = f[i + 9] == "" ? null : f[i + 9] };
    }
}

internal static class Rights
{
    public static readonly bool Elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    public static string Program => Process.GetCurrentProcess().MainModule.FileName;

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeServerProcessId(SafeHandle pipe, out uint id);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetNamedPipeClientProcessId(SafeHandle pipe, out uint id);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder name, ref int size);

    public static uint ClientOf(NamedPipeServerStream pipe) => GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint id) ? id : 0;

    /// <summary>
    /// Is the program at the other end of the pipe this same program? Windows is asked for both paths, because the one a process
    /// knows of itself can be spelled differently if it was started through a link.
    /// </summary>
    public static bool ServedByUs(NamedPipeClientStream pipe) =>
        GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint id) && Image(id) is string other && other.Equals(Image((uint)Process.GetCurrentProcess().Id), StringComparison.OrdinalIgnoreCase);

    static string Image(uint process)
    {
        IntPtr h = OpenProcess(0x1000, false, process);
        if (h == IntPtr.Zero && Elevated)
        {
            // With Administrator protection this helper runs as a different account than the window and needs this privilege to look at it.
            try { Process.EnterDebugMode(); h = OpenProcess(0x1000, false, process); Process.LeaveDebugMode(); } catch (Win32Exception) { }
        }
        if (h == IntPtr.Zero) return null;
        try { var name = new StringBuilder(2048); int n = name.Capacity; return QueryFullProcessImageNameW(h, 0, name, ref n) ? name.ToString() : null; }
        finally { Native.CloseHandle(h); }
    }
}

/// <summary>
/// The second process. Started normally it hosts Windows' cleanup plug-ins, so one that hangs can't freeze the window.
/// Started with administrator rights it cleans system files. It then takes names of built-in items only, never paths: a
/// program that got hold of the connection could at most have Windows' own junk removed.
/// </summary>
internal static class Helper
{
    /// <summary>Shows what the scripts will do with administrator rights and asks. Runs in this process, so nothing without those rights can click it.</summary>
    public static Func<IReadOnlyList<CleanScript>, bool> Approve = _ => false;

    static readonly ConcurrentDictionary<string, CancellationTokenSource> Running = new();
    static readonly Dictionary<string, CleanScript> Approved = new(StringComparer.OrdinalIgnoreCase);
    static readonly SemaphoreSlim Slots = new(6);
    static StreamWriter _out;
    static Lazy<Dictionary<string, CleanItem>> _items;
    static ScanPool _pool;

    public static int Run(string pipe)
    {
        Native.SystemDllsOnly();
        bool guard = Rights.Elevated && Native.EnableRedirectionGuard();
        using var stream = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        // The window opens the connection first and starts this process second. If it isn't there, the window is gone again.
        // Waiting longer would keep a USB stick that the program was started from busy.
        try { stream.Connect(1000); } catch (Exception e) when (e is System.TimeoutException or IOException or UnauthorizedAccessException) { return 2; }
        if (Rights.Elevated && !Rights.ServedByUs(stream)) return 5;
        _out = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
        var input = new StreamReader(stream, Encoding.UTF8);
        _items = new(() => Catalog.Build(false).ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase));
        _pool = new ScanPool();
        Send("ready", Rights.Elevated ? "1" : "0", guard ? "1" : "0");
        var jobs = new ConcurrentBag<Task>();
        try
        {
            while (input.ReadLine() is string line)
            {
                string[] m = Wire.Split(line);
                if (m[0] == "exit") break;
                if (m[0] == "cancel") { if (Running.TryGetValue(m[1], out var c)) c.Cancel(); continue; }
                jobs.Add(Task.Factory.StartNew(() => Serve(m), TaskCreationOptions.LongRunning));
            }
        }
        catch (IOException) { }
        // The window is gone or done. Stop what is running, but let stopped services be started again first.
        foreach (var c in Running.Values) c.Cancel();
        Task.WaitAll(jobs.ToArray(), Savers.Servicing ? 3 * 60 * 60 * 1000 : 60000);
        return 0;
    }

    static void Send(params string[] fields)
    {
        lock (_out) try { _out.WriteLine(Wire.Join(fields)); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    static void Serve(string[] m)
    {
        string verb = m[0], n = m[1];
        using var stop = new CancellationTokenSource(); Running[n] = stop;
        try
        {
            switch (verb)
            {
                case "scan":
                {
                    CleanItem item = Find(m[2], false);
                    Slots.Wait(stop.Token);
                    try { Send(new[] { "done", n }.Concat(Wire.Pack(item.Scan(new ScanContext { Pool = _pool, Token = stop.Token, TempDays = Days(m[3]) }).GetAwaiter().GetResult())).ToArray()); }
                    finally { Slots.Release(); }
                    break;
                }
                case "clean":
                {
                    CleanScript script = null; CleanItem item = null; long last = 0;
                    if (!Approved.TryGetValue(m[2], out script)) item = Find(m[2], true);
                    var c = new CleanContext
                    {
                        Token = stop.Token, System = Rights.Elevated, Agreed = m[4] == "1", TempDays = Days(m[3]), Log = s => Send("log", n, s),
                        Progress = (done, total, status) =>
                        {
                            long now = Environment.TickCount;
                            if (now - last < 100 && now >= last) return;
                            last = now; Send("progress", n, done.ToString(), total.ToString(), status);
                        }
                    };
                    CleanOutcome o = script != null ? script.Run(true, true, c.Token, c.Log) : item.Clean(c);
                    Send(new[] { "done", n }.Concat(Wire.Pack(o)).ToArray());
                    break;
                }
                case "approve":
                {
                    // Read here and kept, so what runs is exactly what was shown.
                    var scripts = m.Skip(2).Select(CleanScript.Load).Where(s => s.NeedsAdmin).ToList();
                    bool ok = scripts.Count > 0 && Approve(scripts);
                    if (ok) lock (Approved) foreach (CleanScript s in scripts) Approved["script:" + Path.GetFileName(s.File)] = s;
                    Send("done", n, ok ? "1" : "0");
                    break;
                }
                case "saver":
                {
                    if (!Savers.Knows(m[2])) throw new InvalidOperationException("unknown command");
                    RunResult r = Savers.Run(m[2], stop.Token, s => Send("log", n, s));
                    Send("done", n, r.Cancelled ? "cancelled" : r.Ok ? "ok" : "failed", r.ExitCode.ToString(), r.Output);
                    break;
                }
                default: throw new InvalidOperationException("unknown request");
            }
        }
        catch (OperationCanceledException) { Send("cancelled", n); }
        catch (Exception e) { Send("error", n, e.Message); }
        finally { Running.TryRemove(n, out _); }
    }

    static int Days(string s) => int.TryParse(s, out int d) ? Math.Max(1, Math.Min(90, d)) : 7;

    static CleanItem Find(string id, bool clean)
    {
        if (!_items.Value.TryGetValue(id, out CleanItem item)) throw new InvalidOperationException("unknown item");
        if (clean && item.Admin != Rights.Elevated && !(Rights.Elevated && item.Hosted)) throw new InvalidOperationException("not cleaned here");
        return item;
    }
}

internal sealed class HelperGoneException : IOException { public HelperGoneException() : base(Text.Get("problem.helper")) { } }

/// <summary>The window's end of the connection.</summary>
internal sealed class HelperLink : IDisposable
{
    sealed class Request { public TaskCompletionSource<string[]> Done = new(TaskCreationOptions.RunContinuationsAsynchronously); public Action<string[]> News; }

    readonly NamedPipeServerStream _pipe; readonly Process _process; StreamWriter _out;
    readonly ConcurrentDictionary<string, Request> _open = new();
    int _next; volatile bool _gone;

    public bool Alive => !_gone;
    public bool Elevated { get; private set; }
    public bool Guarded { get; private set; }

    HelperLink(NamedPipeServerStream pipe, Process process) { _pipe = pipe; _process = process; }

    /// <summary>Starts the helper. Returns null if the user said no to Windows' question for administrator rights.</summary>
    public static async Task<HelperLink> Start(bool elevated)
    {
        string name = "DiskTidy-" + Guid.NewGuid().ToString("N");
        var access = new PipeSecurity();
        // With Administrator protection the elevated process is a different account, so the group is let in as well. Never over the network.
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        access.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536, access);
        Process process = null;
        try
        {
            bool ask = elevated && !Rights.Elevated;
            process = await Task.Run(() => Process.Start(new ProcessStartInfo(Rights.Program, "/helper " + name) { UseShellExecute = ask, Verb = ask ? "runas" : "", CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Where.System })).ConfigureAwait(false);
            Task connected = pipe.WaitForConnectionAsync();
            if (await Task.WhenAny(connected, Task.Delay(20000)).ConfigureAwait(false) != connected) throw new HelperGoneException();
            await connected.ConfigureAwait(false);
            if (process == null || Rights.ClientOf(pipe) != (uint)process.Id) throw new HelperGoneException();
            var link = new HelperLink(pipe, process); var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            link._out = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            new Thread(() => link.Read(ready)) { IsBackground = true, Name = "helper" }.Start();
            if (await Task.WhenAny(ready.Task, Task.Delay(15000)).ConfigureAwait(false) != ready.Task || !ready.Task.Result) throw new HelperGoneException();
            return link;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { pipe.Dispose(); return null; }
        catch { pipe.Dispose(); try { process?.Kill(); } catch { } throw; }
    }

    void Read(TaskCompletionSource<bool> ready)
    {
        try
        {
            var input = new StreamReader(_pipe, Encoding.UTF8);
            while (input.ReadLine() is string line)
            {
                string[] m = Wire.Split(line);
                if (m[0] == "ready") { Elevated = m[1] == "1"; Guarded = m[2] == "1"; ready.TrySetResult(true); continue; }
                if (!_open.TryGetValue(m[1], out Request r)) continue;
                if (m[0] is "log" or "progress") { try { r.News?.Invoke(m); } catch { } continue; }
                _open.TryRemove(m[1], out _);
                if (m[0] == "done") r.Done.TrySetResult(m); else if (m[0] == "cancelled") r.Done.TrySetCanceled(); else r.Done.TrySetException(new InvalidOperationException(m[2]));
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        _gone = true; ready.TrySetResult(false);
        foreach (string n in _open.Keys) if (_open.TryRemove(n, out Request r)) r.Done.TrySetException(new HelperGoneException());
    }

    /// <summary>Sends a request and waits for its answer. News are log lines and progress.</summary>
    public async Task<string[]> Ask(CancellationToken token, Action<string[]> news, string verb, params string[] arguments)
    {
        if (_gone) throw new HelperGoneException();
        string n = Interlocked.Increment(ref _next).ToString(); var r = new Request { News = news }; _open[n] = r;
        Send(new[] { verb, n }.Concat(arguments));
        using (token.Register(() => Send(new[] { "cancel", n }))) return await r.Done.Task.ConfigureAwait(false);
    }

    void Send(IEnumerable<string> fields)
    {
        try { lock (_out) _out.WriteLine(Wire.Join(fields)); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { _gone = true; foreach (string n in _open.Keys) if (_open.TryRemove(n, out Request r)) r.Done.TrySetException(new HelperGoneException()); }
    }

    public void Dispose()
    {
        if (!_gone) Send(new[] { "exit" });
        _gone = true;
        _pipe.Dispose();
        // An elevated helper can't be ended from here; it leaves by itself when the pipe closes.
        try { if (!Elevated && !_process.WaitForExit(1500)) _process.Kill(); } catch { }
        _process.Dispose();
    }
}
