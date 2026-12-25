using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace DiskTidy.Core;

internal enum Verdict
{
    /// <summary>A place that only holds temporary or rebuildable files.</summary>
    Allowed,
    /// <summary>Could hold things the user made or an app still needs. Only with an explicit yes.</summary>
    Ask,
    /// <summary>Never, whatever a script or a setting says.</summary>
    Refused
}

/// <summary>
/// Decides where files may be deleted. The delete engine calls this itself, so no item, script or setting can get past it.
/// Inside Windows and Program Files everything is off limits unless it is listed here; elsewhere everything needs a yes
/// unless its name shows that it is a cache, a log or a temporary folder.
/// </summary>
internal static class Guard
{
    static readonly string Win = Where.Windows, Local = Where.Local, Roaming = Where.Roaming, Common = Where.Common, Drive = Where.Drive, LocalLow = Path.Combine(Where.Profile, @"AppData\LocalLow");

    static readonly string[] Programs = new[]
    {
        Environment.GetEnvironmentVariable("ProgramW6432"), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
    }.Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    static string[] InWindows(params string[] folders) => folders.Select(p => Path.Combine(Win, p)).ToArray();

    /// <summary>The parts of the Windows folder that only hold temporary or downloaded files.</summary>
    static readonly string[] WindowsTemp = InWindows("Temp", "SystemTemp", "msdownld.tmp", @"SoftwareDistribution\Download", @"Installer\$PatchCache$\Managed",
        @"ServiceProfiles\LocalService\AppData\Local\Temp", @"ServiceProfiles\NetworkService\AppData\Local\Temp",
        @"System32\config\systemprofile\AppData\Local\Temp", @"SysWOW64\config\systemprofile\AppData\Local\Temp");

    /// <summary>
    /// The parts that only hold logs, dumps and caches. Files may go, folders stay: some of them carry permissions of their own,
    /// and a service whose folder is missing or has the wrong ones can't write its log, or doesn't start at all.
    /// </summary>
    static readonly string[] WindowsLogs = InWindows("Logs", "Minidump", "LiveKernelReports", "Debug", "Panther", "DISM", "Prefetch", "APPLOG", "repair", "pchealth",
        "Downloaded Program Files", @"security\logs", @"ServiceProfiles\LocalService\AppData\Local\FontCache",
        @"System32\LogFiles", @"System32\spool\PRINTERS", @"System32\wbem\Logs", @"System32\SleepStudy", @"System32\WDI\LogFiles",
        @"System32\config\systemprofile\AppData\Local\CrashDumps", @"SysWOW64\config\systemprofile\AppData\Local\CrashDumps");

    /// <summary>Records of how this PC started, with which Windows can prove that nothing was tampered with. A few megabytes.</summary>
    static readonly string BootRecords = Path.Combine(Win, @"Logs\MeasuredBoot");

    /// <summary>Off limits with everything below them.</summary>
    static readonly string[] Trees =
    {
        Drive + "inetpub",                                                     // security fix for CVE-2025-21204, must stay even if empty
        Drive + "Recovery", Drive + "Boot", Drive + "EFI", Drive + "System Volume Information", Drive + "$WinREAgent",
        Path.Combine(Common, "Package Cache"),                                 // needed to repair or uninstall programs
        Path.Combine(Common, @"Microsoft\Network\Downloader"),                 // Windows' download queue
        Path.Combine(Common, @"Microsoft\Crypto"), Path.Combine(Common, @"Microsoft\Protect"), Path.Combine(Common, @"Microsoft\Vault"),
        Path.Combine(Common, @"Microsoft\Windows Defender\Platform"), Path.Combine(Common, @"Microsoft\Windows Defender\Quarantine"),
        Path.Combine(Common, @"Microsoft\Windows Defender\Definition Updates"),
        Path.Combine(Roaming, @"Microsoft\Crypto"), Path.Combine(Roaming, @"Microsoft\Protect"), Path.Combine(Roaming, @"Microsoft\Credentials"),
        Path.Combine(Roaming, @"Microsoft\SystemCertificates"), Path.Combine(Roaming, @"Microsoft\Vault"),
        Path.Combine(Local, @"Microsoft\Credentials"), Path.Combine(Local, @"Microsoft\Vault"), Path.Combine(Local, "Programs")
    };

    /// <summary>Folders that must survive as a whole: emptying them, or anything above them, is refused.</summary>
    static readonly string[] Keep = new[]
    {
        Win, Where.Profile, Local, Roaming, Path.Combine(Where.Profile, "AppData"), LocalLow, Common,
        Path.Combine(Common, "Microsoft"), Path.Combine(Common, @"Microsoft\Windows"), Path.Combine(Common, @"Microsoft\Windows Defender"),
        Path.Combine(Local, "Microsoft"), Path.Combine(Local, @"Microsoft\Windows"), Path.Combine(Local, "Packages"),
        Path.Combine(Roaming, "Microsoft"), Path.Combine(Roaming, @"Microsoft\Windows"), Path.GetDirectoryName(Where.Profile)
    }.Concat(Programs).Concat(Trees).Where(p => !string.IsNullOrEmpty(p)).ToArray();

    static readonly HashSet<string> JunkNames = new(StringComparer.OrdinalIgnoreCase)
        { "log", "logs", "temp", "tmp", "tempstate", "temporary", "wer", "reportarchive", "reportqueue", "traces" };

    static readonly HashSet<string> JunkExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".log", ".old", ".bak", ".dmp", ".mdmp", ".hdmp", ".etl", ".tmp", ".chk", ".gid" };

    static readonly HashSet<string> OldLogNames = new(StringComparer.OrdinalIgnoreCase)
        { "SCHEDLGU.TXT", "OEWABLOG.TXT", "SETUPLOG.TXT", "*.LOG.TXT" };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern int GetLongPathNameW(string shortPath, StringBuilder longPath, int size);

    /// <summary>Full path without trailing slash, with 8.3 names expanded, so comparisons can't be dodged by spelling.</summary>
    public static string Normalize(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path.Substring(4);
        path = Path.GetFullPath(path);
        if (path.IndexOf('~') >= 0)
        {
            var sb = new StringBuilder(1024);
            int n = GetLongPathNameW(path, sb, sb.Capacity);
            if (n > 0 && n < sb.Capacity) path = sb.ToString();
        }
        return path.Length > 3 ? path.TrimEnd('\\') : path;
    }

    /// <summary>True for the folder itself and for everything below it.</summary>
    public static bool IsInside(string path, string folder)
    {
        path = path.TrimEnd('\\'); folder = folder.TrimEnd('\\');
        return path.Length == folder.Length ? path.Equals(folder, StringComparison.OrdinalIgnoreCase) : path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);
    }

    static readonly string[] OwnNames = { Path.GetFileName(Rights.Program), "DiskTidy.ini", "scripts", "Registry backup", "last-cleanup.log" };

    /// <summary>
    /// The entries of <paramref name="folder"/> that stay whatever the rules say: this program and its files, because people do
    /// start portable tools straight from Downloads or Temp, and Windows' records of how this PC started.
    /// </summary>
    public static HashSet<string> Stays(string folder)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string me = Normalize(AppDomain.CurrentDomain.BaseDirectory).TrimEnd('\\');
        folder = Normalize(folder).TrimEnd('\\');
        if (me.Equals(folder, StringComparison.OrdinalIgnoreCase)) names.UnionWith(OwnNames);
        else if (IsInside(me, folder)) names.Add(me.Substring(folder.Length + 1).Split('\\')[0]);
        if (folder.Equals(Path.GetDirectoryName(BootRecords), StringComparison.OrdinalIgnoreCase)) names.Add(Path.GetFileName(BootRecords));
        return names;
    }

    /// <summary>Only the files in here may go, not the folders.</summary>
    public static bool FoldersStay(string folder) => WindowsLogs.Any(j => IsInside(folder, j));

    /// <summary>
    /// A junk folder can be a link, because people move Temp or a cache to another drive that way. That is fine as long as the
    /// place it really leads to isn't off limits, and isn't one of the user's own folders unless they agreed to that.
    /// </summary>
    public static bool MayLeadTo(string real, Wildcard pattern, bool recurse, bool agreed) => Check(real, pattern, recurse, out _) switch
    {
        Verdict.Allowed => true, Verdict.Refused => false,
        _ => agreed || !Where.Personal.Any(p => IsInside(p, real) || (IsInside(real, p) && !p.Equals(Where.Profile, StringComparison.OrdinalIgnoreCase)))
    };

    static bool OnlyJunkFiles(Wildcard pattern)
    {
        if (pattern == null || pattern.MatchesAll) return false;
        return pattern.Text.Split('|', ';').All(p =>
        {
            p = p.Trim();
            int dot = p.LastIndexOf('.');
            return OldLogNames.Contains(p) || (dot >= 0 && JunkExtensions.Contains(p.Substring(dot)));
        });
    }

    static bool Has(string text, string word) => text.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0;

    static bool JunkFolder(string name) => JunkNames.Contains(name) || Has(name, "cache") || Has(name, "crash") || Has(name, "dump") || Has(name, "thumbnail");

    static bool OnlyCacheFiles(Wildcard pattern) => pattern != null && !pattern.MatchesAll && pattern.Text.Split('|', ';').All(p => Has(p, "cache"));

    /// <summary>Does the path below <paramref name="root"/>, or the file pattern, say that this is a cache, a log or a temporary folder?</summary>
    static bool NamedAsJunk(string folder, string root, Wildcard pattern, int from)
    {
        if (OnlyCacheFiles(pattern)) return true;
        return folder.Substring(root.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries).Skip(from).Any(JunkFolder);
    }

    /// <summary>May the files in <paramref name="folder"/> that match the pattern be deleted? <paramref name="reason"/> is a text key.</summary>
    public static Verdict Check(string folder, Wildcard pattern, bool recurse, out string reason)
    {
        reason = null;
        static Verdict Refuse(string why, out string r) { r = why; return Verdict.Refused; }

        if (string.IsNullOrWhiteSpace(folder)) return Refuse("guard.unresolved", out reason);
        if (folder.StartsWith(@"\\?\", StringComparison.Ordinal)) folder = folder.Substring(4);
        if (folder.IndexOfAny(new[] { '%', '*', '?', '"', '<', '>', '|' }) >= 0) return Refuse("guard.unresolved", out reason);
        if (folder.StartsWith(@"\\", StringComparison.Ordinal)) return Refuse("guard.network", out reason);
        if (folder.Length < 3 || folder[1] != ':' || folder[2] != '\\') return Refuse("guard.unresolved", out reason);
        try { folder = Normalize(folder); } catch { return Refuse("guard.unresolved", out reason); }

        // "C:\Windows\*.log" is fine where "C:\Windows\*" is not, and so is "AppData\Local\IconCache.db".
        bool inAppData = IsInside(folder, Local) || IsInside(folder, LocalLow) || IsInside(folder, Roaming);
        bool junkHere = !recurse && (OnlyJunkFiles(pattern) || (inAppData && OnlyCacheFiles(pattern)));

        if (folder.Length <= 3) return junkHere ? Verdict.Allowed : Refuse("guard.root", out reason);
        foreach (string t in Trees) if (IsInside(folder, t)) return Refuse("guard.system", out reason);
        if (!junkHere) foreach (string k in Keep) if (IsInside(k, folder)) return Refuse("guard.keep", out reason);

        if (IsInside(folder, Win))
        {
            if (IsInside(folder, BootRecords)) return Refuse("guard.system", out reason);
            if (WindowsTemp.Concat(WindowsLogs).Any(j => IsInside(folder, j))) return Verdict.Allowed;
            if (junkHere && (folder.Equals(Win, StringComparison.OrdinalIgnoreCase) || folder.Equals(Path.Combine(Win, "inf"), StringComparison.OrdinalIgnoreCase))) return Verdict.Allowed;
            if (folder.Equals(Path.Combine(Win, "System32"), StringComparison.OrdinalIgnoreCase) && pattern?.Text.Equals("FNTCACHE.DAT", StringComparison.OrdinalIgnoreCase) == true) return Verdict.Allowed;
            return Refuse("guard.system", out reason);
        }
        foreach (string p in Programs)
            if (IsInside(folder, p)) return NamedAsJunk(folder, p, null, 1) ? Verdict.Allowed : Refuse("guard.programs", out reason);

        // The shortcuts Windows itself makes for every file that is opened.
        if (!recurse && folder.Equals(Path.Combine(Roaming, @"Microsoft\Windows\Recent"), StringComparison.OrdinalIgnoreCase) && pattern?.Text.Equals("*.lnk", StringComparison.OrdinalIgnoreCase) == true) return Verdict.Allowed;
        foreach (string root in new[] { Common, Local, LocalLow, Roaming })
        {
            if (!IsInside(folder, root)) continue;
            if (junkHere || NamedAsJunk(folder, root, pattern, 0)) return Verdict.Allowed;
            reason = "guard.appdata";
            return Verdict.Ask;
        }
        // A TEMP folder the user moved elsewhere, as long as it isn't one of their own folders.
        string temp = Environment.GetEnvironmentVariable("TEMP");
        if (!string.IsNullOrWhiteSpace(temp))
        {
            try
            {
                temp = Normalize(temp);
                if (temp.Length > 3 && !Where.Personal.Any(p => IsInside(p, temp)) && IsInside(folder, temp)) return Verdict.Allowed;
            }
            catch { }
        }
        reason = "guard.personal";
        return Verdict.Ask;
    }
}
