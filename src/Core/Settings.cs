using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace DiskTidy.Core;

/// <summary>
/// Settings in a plain INI file. It sits next to the program, so both can travel together, or in the user's AppData if the
/// program lies in a place where its files would be in the way or can't be written.
/// </summary>
internal static class Settings
{
    static readonly Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase);      // locked, because the engine works in the background
    static string _folder;

    /// <summary>A profile was read. Its values aren't this program's own, so they must not replace them on disk.</summary>
    public static bool Borrowed { get; set; }

    // "E:\" must keep its backslash: "E:" alone means whatever folder is current on that drive.
    public static string AppFolder { get { string f = AppDomain.CurrentDomain.BaseDirectory; return f.Length > 3 ? f.TrimEnd('\\') : f; } }
    public static string DataFolder => _folder ??= PickFolder();
    public static string ScriptFolder => Path.Combine(DataFolder, "scripts");
    static string FilePath => Path.Combine(DataFolder, "DiskTidy.ini");

    /// <summary>"system", "light" or "dark".</summary>
    public static string Theme { get => Get("Theme", "system"); set => Set("Theme", value); }
    /// <summary>"system", "en" or "de".</summary>
    public static string Language { get => Get("Language", "system"); set => Set("Language", value); }
    /// <summary>Temporary files are only removed when nothing in them was touched for this many days.</summary>
    public static int TempDays { get => Number("TempDays", 7, 1, 90); set => Set("TempDays", value.ToString()); }
    public static int DownloadDays { get => Number("DownloadDays", 90, 7, 3650); set => Set("DownloadDays", value.ToString()); }
    public static bool ShowEmpty { get => Get("ShowEmpty", "0") == "1"; set => Set("ShowEmpty", value ? "1" : "0"); }
    /// <summary>Command line to run after a cleaning, or empty.</summary>
    public static string After { get => Get("After", ""); set => Set("After", value); }

    /// <summary>Ticked items, or null if the user never changed the recommended selection.</summary>
    public static HashSet<string> Selection
    {
        get => Get("Selection", null) is string s ? new HashSet<string>(s.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase) : null;
        set { if (value == null) Remove("Selection"); else Set("Selection", string.Join(";", value.OrderBy(v => v, StringComparer.OrdinalIgnoreCase))); }
    }

    /// <summary>Old updates that Windows didn't let go of. Offering them again and again would help nobody.</summary>
    public static HashSet<string> KeptUpdates
    {
        get => new(Get("KeptUpdates", "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
        set { if (value == null || value.Count == 0) Remove("KeptUpdates"); else Set("KeptUpdates", string.Join(";", value.OrderBy(v => v, StringComparer.OrdinalIgnoreCase))); }
    }

    public static string Get(string key, string fallback) { lock (Values) return Values.TryGetValue(key, out string v) ? v : fallback; }
    public static void Set(string key, string value) { lock (Values) Values[key] = value.Replace("\r", " ").Replace("\n", " "); }
    static void Remove(string key) { lock (Values) Values.Remove(key); }
    static int Number(string key, int fallback, int min, int max) => int.TryParse(Get(key, ""), out int n) ? Math.Max(min, Math.Min(max, n)) : fallback;

    static string PickFolder()
    {
        string app = AppFolder;
        if (File.Exists(Path.Combine(app, "DiskTidy.ini")) && Writable(app)) return app;
        return !Unsuited(Guard.Normalize(app)) && Writable(app) ? app : Path.Combine(Where.Local, "DiskTidy");
    }

    /// <summary>
    /// The desktop, Downloads and the like, the top of a drive, Temp (Windows unpacks a program there that is started inside
    /// a ZIP), and the folders of installed programs.
    /// </summary>
    internal static bool Unsuited(string folder) => folder.Length <= 3 || Where.Personal.Any(p => p.TrimEnd('\\').Equals(folder, StringComparison.OrdinalIgnoreCase)) || Guard.IsInside(folder, Path.Combine(Where.Local, "Temp"))
        || new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.Windows }.Any(f => Guard.IsInside(folder, Environment.GetFolderPath(f)));

    static bool Writable(string folder)
    {
        try { using (new FileStream(Path.Combine(folder, ".disktidy-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public static void Load(string folder = null)
    {
        if (folder != null) _folder = folder;
        lock (Values) Values.Clear();
        if (File.Exists(FilePath)) try { Read(File.ReadAllText(FilePath)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Reads settings from a profile, for example one given on the command line.</summary>
    public static void Read(string ini)
    {
        foreach (string line in ini.Split('\n'))
        {
            string s = line.Trim(); int eq = s.IndexOf('=');
            if (eq > 0 && s[0] is not (';' or '[' or '#')) Set(s.Substring(0, eq).Trim(), s.Substring(eq + 1).Trim());
        }
    }

    public static string Write() { lock (Values) return "[DiskTidy]\r\n" + string.Concat(Values.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase).Select(v => v.Key + "=" + v.Value + "\r\n")); }

    public static bool Save()
    {
        if (Borrowed) return false;
        lock (Values) try
        {
            Directory.CreateDirectory(DataFolder);
            string temp = FilePath + ".new";
            File.WriteAllText(temp, Write(), new UTF8Encoding(true));
            if (File.Exists(FilePath)) File.Replace(temp, FilePath, null); else File.Move(temp, FilePath);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
