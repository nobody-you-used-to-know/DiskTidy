using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace DiskTidy.Core;

// Windows' own cleanup plug-in interfaces, declared from Microsoft's emptyvc.h documentation.

[ComImport, Guid("6E793361-73C6-11D0-8469-00AA00442901"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEmptyVolumeCacheCallBack
{
    [PreserveSig] int ScanProgress(ulong spaceUsed, uint flags, [MarshalAs(UnmanagedType.LPWStr)] string status);
    [PreserveSig] int PurgeProgress(ulong spaceFreed, ulong spaceToFree, uint flags, [MarshalAs(UnmanagedType.LPWStr)] string status);
}

[ComImport, Guid("8FCE5227-04DA-11D1-A004-00805F8ABE06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEmptyVolumeCache
{
    [PreserveSig] int Initialize(IntPtr key, [MarshalAs(UnmanagedType.LPWStr)] string volume, out IntPtr name, out IntPtr description, ref uint flags);
    [PreserveSig] int GetSpaceUsed(out ulong space, IEmptyVolumeCacheCallBack callback);
    [PreserveSig] int Purge(ulong spaceToFree, IEmptyVolumeCacheCallBack callback);
    [PreserveSig] int ShowProperties(IntPtr window);
    [PreserveSig] int Deactivate(out uint flags);
}

[ComImport, Guid("02B7E3BA-4DB3-11D2-B2D9-00C04F8EEC8C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEmptyVolumeCache2
{
    [PreserveSig] int Initialize(IntPtr key, [MarshalAs(UnmanagedType.LPWStr)] string volume, out IntPtr name, out IntPtr description, ref uint flags);
    [PreserveSig] int GetSpaceUsed(out ulong space, IEmptyVolumeCacheCallBack callback);
    [PreserveSig] int Purge(ulong spaceToFree, IEmptyVolumeCacheCallBack callback);
    [PreserveSig] int ShowProperties(IntPtr window);
    [PreserveSig] int Deactivate(out uint flags);
    [PreserveSig] int InitializeEx(IntPtr key, [MarshalAs(UnmanagedType.LPWStr)] string volume, [MarshalAs(UnmanagedType.LPWStr)] string keyName,
        out IntPtr name, out IntPtr description, out IntPtr button, ref uint flags);
}

/// <summary>
/// One of the cleanup plug-ins that Windows registers for its own Disk Cleanup. Each is written by the team that owns the
/// files, and new Windows versions bring their own, so using them keeps this program correct on versions it has never seen.
/// Runs in the helper process: a plug-in that hangs or crashes can then never take the window down.
/// </summary>
internal sealed class WindowsHandler : IDisposable
{
    public const string RegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches";
    const int E_ABORT = unchecked((int)0x80004004);

    readonly RegistryKey _key;
    readonly object _com;
    readonly IEmptyVolumeCache _cache;

    public string Name { get; private set; }
    public string Description { get; private set; }
    /// <summary>The plug-in itself said there is nothing to clean.</summary>
    public bool Nothing { get; private set; }
    /// <summary>The plug-in reported an error, so nobody knows whether there is something.</summary>
    public bool Failed { get; private set; }

    public static string[] Installed()
    {
        using RegistryKey root = Registry.LocalMachine.OpenSubKey(RegistryPath);
        return root?.GetSubKeyNames() ?? new string[0];
    }

    public static WindowsHandler Open(string keyName, string volume)
    {
        // Only plain names of keys that really exist below VolumeCaches, which only administrators can write to.
        if (!Installed().Contains(keyName, StringComparer.OrdinalIgnoreCase)) return null;
        RegistryKey key = Registry.LocalMachine.OpenSubKey(RegistryPath + "\\" + keyName);
        return key == null ? null : Create(key, keyName, volume);
    }

    internal static WindowsHandler Create(RegistryKey key, string keyName, string volume)
    {
        try { return new WindowsHandler(key, keyName, volume); }
        catch (Exception e) when (e is COMException or InvalidCastException or FormatException or ArgumentException or System.IO.FileNotFoundException or UnauthorizedAccessException or BadImageFormatException)
        {
            key.Dispose();
            return null;
        }
    }

    WindowsHandler(RegistryKey key, string keyName, string volume)
    {
        _key = key;
        _com = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid((string)key.GetValue("")), true));
        _cache = (IEmptyVolumeCache)_com;
        IntPtr hkey = key.Handle.DangerousGetHandle(), name = IntPtr.Zero, about = IntPtr.Zero, button = IntPtr.Zero;
        uint flags = 0; int hr;
        if (_com is IEmptyVolumeCache2 v2)
        {
            hr = v2.InitializeEx(hkey, volume, keyName, out name, out about, out button, ref flags);
            if (hr == unchecked((int)0x80004001)) hr = _cache.Initialize(hkey, volume, out name, out about, ref flags);
        }
        else hr = _cache.Initialize(hkey, volume, out name, out about, ref flags);
        Name = Take(name) ?? Indirect(key.GetValue("Display") as string) ?? keyName;
        Description = Take(about) ?? Indirect(key.GetValue("Description") as string) ?? "";
        Take(button);
        Nothing = hr > 0; Failed = hr < 0;                                     // S_FALSE: no files
    }

    /// <summary>Bytes the plug-in says it can free, or -1 if it doesn't know.</summary>
    public long Measure(CancellationToken token, Action<string> status = null)
    {
        if (Nothing || Failed) return 0;
        int hr = _cache.GetSpaceUsed(out ulong space, new Callback(token, (_, _, s) => status?.Invoke(s)));
        if (hr == E_ABORT) token.ThrowIfCancellationRequested();
        Failed = hr < 0;
        return Failed ? 0 : space == ulong.MaxValue ? -1 : (long)space;
    }

    public bool Purge(CancellationToken token, Action<long, long, string> progress = null)
    {
        int hr = _cache.Purge(ulong.MaxValue, new Callback(token, progress));
        if (hr == E_ABORT) token.ThrowIfCancellationRequested();
        return hr >= 0;
    }

    public void Dispose()
    {
        try { _cache?.Deactivate(out _); } catch (COMException) { }
        if (_com != null) Marshal.FinalReleaseComObject(_com);
        _key.Dispose();
    }

    static string Take(IntPtr text)
    {
        if (text == IntPtr.Zero) return null;
        string s = Marshal.PtrToStringUni(text);
        Marshal.FreeCoTaskMem(text);
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int SHLoadIndirectString(string source, StringBuilder text, int size, IntPtr reserved);

    /// <summary>Resolves "@file.dll,-123" resource references that some entries use for their texts.</summary>
    static string Indirect(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (s[0] != '@') return s.Trim();
        var sb = new StringBuilder(1024);
        return SHLoadIndirectString(s, sb, sb.Capacity, IntPtr.Zero) == 0 ? sb.ToString().Trim() : null;
    }

    sealed class Callback : IEmptyVolumeCacheCallBack
    {
        readonly CancellationToken _token; readonly Action<long, long, string> _report;
        public Callback(CancellationToken token, Action<long, long, string> report) { _token = token; _report = report; }
        public int ScanProgress(ulong used, uint flags, string status) => Report((long)used, 0, status);
        public int PurgeProgress(ulong freed, ulong toFree, uint flags, string status) => Report((long)freed, (long)(freed + toFree), status);
        int Report(long done, long total, string status)
        {
            try { _report?.Invoke(done, total, status); } catch { }
            return _token.IsCancellationRequested ? E_ABORT : 0;
        }
    }

    /// <summary>Runs work on a thread of the kind these plug-ins expect.</summary>
    public static T OnStaThread<T>(Func<T> work)
    {
        T result = default; Exception error = null;
        var t = new Thread(() => { try { result = work(); } catch (Exception e) { error = e; } }) { IsBackground = true, Name = "handler" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        if (error is OperationCanceledException) throw new OperationCanceledException();
        if (error != null) throw new InvalidOperationException(error.Message, error);
        return result;
    }
}
