using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DiskTidy.Core;

internal sealed class RunResult
{
    public int ExitCode = -1; public string Output = ""; public bool TimedOut, Cancelled;
    /// <summary>3010 is Windows' number for "it worked, but a restart has to finish it".</summary>
    public bool Restart => ExitCode == 3010;
    public bool Ok => (ExitCode == 0 || Restart) && !TimedOut && !Cancelled;
    /// <summary>The exit code the way Microsoft and search engines write it.</summary>
    public string Code => ExitCode < 0 ? "0x" + ExitCode.ToString("X8") : ExitCode.ToString();
}

internal static class Shell
{
    /// <summary>Full path to a Windows tool, so a look-alike earlier in PATH is never started.</summary>
    public static string Tool(string name) => Path.Combine(Environment.SystemDirectory, name);

    /// <summary>
    /// Runs a tool hidden, collects what it prints and enforces a time limit. Input is closed, so a tool that asks a
    /// question gets no answer instead of waiting for ever.
    /// </summary>
    public static RunResult Run(string exe, string arguments, TimeSpan limit, CancellationToken token = default, Action<string> line = null, string folder = null)
    {
        var info = new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Oem, StandardErrorEncoding = Oem, WorkingDirectory = folder ?? Environment.SystemDirectory
        };
        var result = new RunResult(); var text = new StringBuilder();
        using Process p = Process.Start(info);
        p.StandardInput.Close();
        void Pump(StreamReader r) { while (r.ReadLine() is string s) { lock (text) if (text.Length < 200_000) text.AppendLine(s); line?.Invoke(s); } }
        Task pumps = Task.WhenAll(Task.Run(() => Pump(p.StandardOutput)), Task.Run(() => Pump(p.StandardError)));
        Wait(p, limit, token, result);
        pumps.Wait(2000);
        lock (text) result.Output = text.ToString();
        return result;
    }

    /// <summary>Runs a command line in a visible window so the user can read it and answer its questions.</summary>
    public static RunResult RunVisible(string commandLine, CancellationToken token, string folder)
    {
        var result = new RunResult();
        using Process p = Process.Start(new ProcessStartInfo(Tool("cmd.exe"), "/d /s /c \"" + commandLine + "\"") { UseShellExecute = false, WorkingDirectory = folder ?? Environment.SystemDirectory });
        Wait(p, TimeSpan.FromHours(2), token, result);
        return result;
    }

    static void Wait(Process p, TimeSpan limit, CancellationToken token, RunResult result)
    {
        var clock = Stopwatch.StartNew();
        while (!p.WaitForExit(100))
        {
            if (token.IsCancellationRequested) result.Cancelled = true;
            else if (clock.Elapsed > limit) result.TimedOut = true;
            else continue;
            // The tool may have started others; end the whole family.
            try { using var k = Process.Start(new ProcessStartInfo(Tool("taskkill.exe"), $"/t /f /pid {p.Id}") { UseShellExecute = false, CreateNoWindow = true }); k.WaitForExit(5000); } catch { }
            p.WaitForExit(5000);
            break;
        }
        if (p.HasExited) result.ExitCode = p.ExitCode;
    }

    static Encoding Oem { get { try { return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage); } catch { return Encoding.Default; } } }

    /// <summary>Stops services, does the work and always starts the ones that were running again.</summary>
    public static void WithServicesStopped(string[] names, Action work)
    {
        var restart = new Stack<string>();
        try
        {
            foreach (string name in names)
            {
                try
                {
                    using var s = new ServiceController(name);
                    if (s.Status is ServiceControllerStatus.Stopped) continue;
                    // Services that need this one are stopped along with it, so they have to be started again after it.
                    foreach (ServiceController d in s.DependentServices) if (d.Status is not ServiceControllerStatus.Stopped) restart.Push(d.ServiceName);
                    restart.Push(name);
                    if (s.Status != ServiceControllerStatus.StopPending) s.Stop();
                    s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                }
                catch (Exception e) when (e is InvalidOperationException or System.ServiceProcess.TimeoutException or System.ComponentModel.Win32Exception) { }
            }
            work();
        }
        finally
        {
            while (restart.Count > 0)
            {
                try
                {
                    using var s = new ServiceController(restart.Pop());
                    if (s.Status == ServiceControllerStatus.StopPending) s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                    if (s.Status == ServiceControllerStatus.Stopped) s.Start();
                }
                catch (Exception e) when (e is InvalidOperationException or System.ServiceProcess.TimeoutException or System.ComponentModel.Win32Exception) { }
            }
        }
    }

    public static bool IsRunning(string processName)
    {
        if (processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) processName = processName.Substring(0, processName.Length - 4);
        Process[] found = Process.GetProcessesByName(processName);
        foreach (Process p in found) p.Dispose();
        return found.Length > 0;
    }

    /// <summary>Asks an app to close its windows, waits, and only then ends what is left.</summary>
    public static bool Close(string processName, int patienceMs = 8000)
    {
        if (processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) processName = processName.Substring(0, processName.Length - 4);
        int me = Process.GetCurrentProcess().SessionId;
        Process[] all = Process.GetProcessesByName(processName).Where(p => { try { return p.SessionId == me; } catch { return false; } }).ToArray();
        bool asked = false;
        foreach (Process p in all) try { asked |= p.CloseMainWindow(); } catch { }
        var clock = Stopwatch.StartNew();
        while (asked && clock.ElapsedMilliseconds < patienceMs && all.Any(Alive)) Thread.Sleep(100);
        // A window that is still open may be asking whether to save something. Leave that decision to the user.
        bool waiting = asked && all.Any(p => { try { p.Refresh(); return !p.HasExited && p.MainWindowHandle != IntPtr.Zero; } catch { return false; } });
        if (!waiting) foreach (Process p in all) try { if (!p.HasExited) p.Kill(); } catch { }
        foreach (Process p in all) { try { p.WaitForExit(2000); } catch { } p.Dispose(); }
        return !waiting && !IsRunning(processName);
    }

    static bool Alive(Process p) { try { return !p.HasExited; } catch { return false; } }
}
