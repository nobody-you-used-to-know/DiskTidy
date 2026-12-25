using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace DiskTidy.Core;

/// <summary>The folders this program works with.</summary>
internal static class Where
{
    public static readonly string Windows = Folder(Environment.SpecialFolder.Windows);
    public static readonly string System = Environment.SystemDirectory;
    public static readonly string Profile = Folder(Environment.SpecialFolder.UserProfile);
    public static readonly string Local = Folder(Environment.SpecialFolder.LocalApplicationData);
    public static readonly string Roaming = Folder(Environment.SpecialFolder.ApplicationData);
    public static readonly string Common = Folder(Environment.SpecialFolder.CommonApplicationData);
    public static readonly string Drive = Path.GetPathRoot(Windows);
    public static readonly string Downloads = Known("374DE290-123F-4565-9164-39C4925E467B") ?? Path.Combine(Profile, "Downloads");

    /// <summary>Where people keep their own things. Asked from Windows, so relocated folders are found too.</summary>
    public static readonly string[] Personal = new[]
    {
        Profile, Downloads, Folder(Environment.SpecialFolder.MyDocuments), Folder(Environment.SpecialFolder.DesktopDirectory), Folder(Environment.SpecialFolder.MyPictures),
        Folder(Environment.SpecialFolder.MyMusic), Folder(Environment.SpecialFolder.MyVideos), Environment.GetEnvironmentVariable("OneDrive")
    }.Where(p => !string.IsNullOrEmpty(p)).ToArray();

    static string Folder(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    static string Known(string id)
    {
        var guid = new Guid(id);
        int hr = SHGetKnownFolderPath(ref guid, 0, IntPtr.Zero, out IntPtr p);
        string s = hr == 0 ? Marshal.PtrToStringUni(p) : null;
        Marshal.FreeCoTaskMem(p);
        return string.IsNullOrEmpty(s) ? null : s;
    }

    /// <summary>
    /// The signed-in user's temporary folder. Windows' own GetTempPath falls back to the user profile or even the Windows
    /// folder when TEMP is missing, so it is never used here; a TEMP that points somewhere unsuitable is ignored.
    /// </summary>
    public static string Temp
    {
        get
        {
            foreach (string name in new[] { "TEMP", "TMP" })
            {
                string p = Environment.GetEnvironmentVariable(name);
                if (string.IsNullOrWhiteSpace(p)) continue;
                try { p = Guard.Normalize(p); } catch { continue; }
                if (Guard.Check(p, null, true, out _) == Verdict.Allowed && Native.FolderExists(p)) return p;
            }
            string standard = Path.Combine(Local, "Temp");
            return Native.FolderExists(standard) ? standard : null;
        }
    }

    public static string Expand(string s) => Environment.ExpandEnvironmentVariables(s);
}
