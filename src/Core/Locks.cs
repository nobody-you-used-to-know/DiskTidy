using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DiskTidy.Core;

/// <summary>Finds out which programs keep files open, and closes them the way an installer would.</summary>
internal static class Locks
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessInfo
    {
        public int Id; public System.Runtime.InteropServices.ComTypes.FILETIME Started;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string App;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Service;
        public int Type; public uint Status, Session; [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmStartSession(out uint session, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmRegisterResources(uint session, uint files, string[] names, uint apps, IntPtr app, uint services, IntPtr service);
    [DllImport("rstrtmgr.dll")] static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] ProcessInfo[] list, out uint reason);
    [DllImport("rstrtmgr.dll")] static extern int RmShutdown(uint session, uint flags, IntPtr progress);
    [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint session);

    /// <summary>True if another program has the file open.</summary>
    public static bool Busy(string file)
    {
        IntPtr h = Native.CreateFileW(Native.Extended(file), 0x80000000, 0, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
        if (Native.Valid(h)) { Native.CloseHandle(h); return false; }
        return Marshal.GetLastWin32Error() == 32;                              // sharing violation
    }

    public static string[] Holders(IEnumerable<string> files) => With(files, s => List(s).Select(p => p.App).Distinct().ToArray()) ?? new string[0];

    /// <summary>
    /// Asks the programs that hold these files to end, as Windows does before a restart: they can save, and they can refuse.
    /// Nothing is killed. True if all files are free afterwards.
    /// </summary>
    public static bool Release(IEnumerable<string> files)
    {
        string[] all = files.ToArray();
        With(all, s => RmShutdown(s, 0, IntPtr.Zero).ToString());
        return !all.Any(Busy);
    }

    static T With<T>(IEnumerable<string> files, Func<uint, T> work) where T : class
    {
        string[] names = files.ToArray();
        if (names.Length == 0 || RmStartSession(out uint session, 0, new StringBuilder(33)) != 0) return null;
        try { return RmRegisterResources(session, (uint)names.Length, names, 0, IntPtr.Zero, 0, IntPtr.Zero) == 0 ? work(session) : null; }
        finally { RmEndSession(session); }
    }

    static ProcessInfo[] List(uint session)
    {
        uint count = 0; ProcessInfo[] list = new ProcessInfo[0];
        for (int attempt = 0; attempt < 5; attempt++)
        {
            int error = RmGetList(session, out uint needed, ref count, list, out _);
            if (error == 0) return list.Take((int)count).ToArray();
            if (error != 234) break;                                           // more data
            count = needed + 4; list = new ProcessInfo[count];
        }
        return new ProcessInfo[0];
    }
}
