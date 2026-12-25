using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace DiskTidy.Core;

internal enum Verb { DeleteFile, DeleteDir, DeleteRegKey, Start, Exec, TaskKill, Detect, Calc, Echo, Unknown }

internal sealed class ScriptStep
{
    public Verb Verb; public string Raw, Argument, Flag;
    // For file steps, after variables are filled in:
    public string Folder; public Wildcard Pattern; public bool Recurse, RemoveFolder;
    public string RegistryHive, RegistryKey;
    public Verdict Verdict; public string Reason;
    public bool NeedsAdmin;
    public bool Deletes => Verb is Verb.DeleteFile or Verb.DeleteDir or Verb.DeleteRegKey;
}

/// <summary>
/// Reads and runs Cleanmgr+ rule files (.csc) as its #Rules.txt describes them. Two things differ on purpose: every path
/// goes through <see cref="Guard"/>, and a preview never runs a command.
/// </summary>
internal sealed class CleanScript
{
    public string File, Title, Description, Warning, Author, BrowserId;
    public readonly List<ScriptStep> Steps = new();
    public bool NeedsAdmin => Steps.Any(s => s.NeedsAdmin);
    public bool RunsCommands => Steps.Any(s => s.Verb is Verb.Exec or Verb.Start);
    /// <summary>Deletes in places that can hold things the user needs, so it takes an explicit yes.</summary>
    public bool MustAsk => Steps.Any(s => s.Deletes && s.Verdict == Verdict.Ask);
    public string[] Apps => Steps.Where(s => s.Verb == Verb.TaskKill).Select(s => s.Argument).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    public string Source { get; private set; }

    static readonly Regex AdminTools = new(@"\b(vssadmin|wevtutil|dism|powercfg|net1?(\.exe)?\s+(stop|start)|sc(\.exe)?\s+\w+|takeown|icacls|cacls|bcdedit|pnputil|fsutil|compact)\b", RegexOptions.IgnoreCase);

    public static CleanScript Load(string file) => Parse(Decode(System.IO.File.ReadAllBytes(file)), file);

    /// <summary>UTF-8 or UTF-16 if marked or valid as such, otherwise the old Windows code page, so accents survive.</summary>
    public static string Decode(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return Encoding.UTF8.GetString(b, 3, b.Length - 3);
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
        try { return new UTF8Encoding(false, true).GetString(b); } catch (DecoderFallbackException) { return Encoding.Default.GetString(b); }
    }

    public static CleanScript Parse(string text, string file)
    {
        var s = new CleanScript { File = file, Source = text };
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); var lines = new List<string>(); string section = "";
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim(' ', '\t', '\r', '\0');
            if (line.Length == 0 || line[0] == ';') continue;
            if (line[0] == '[' && line[line.Length - 1] == ']') { section = line.Substring(1, line.Length - 2).Trim().ToLowerInvariant(); continue; }
            int eq = line.IndexOf('=');
            if (eq < 1) continue;
            string key = line.Substring(0, eq).Trim(), value = line.Substring(eq + 1).Trim();
            if (section == "variables") vars[key] = value;
            else if (section == "files") lines.Add(value);
            else if (section == "info")
                switch (key.ToLowerInvariant())
                {
                    case "title": s.Title = value.TrimEnd('*').Trim(); break;
                    case "description": s.Description = value; break;
                    case "warning": s.Warning = value; break;
                    case "author": s.Author = value; break;
                    case "browserid": s.BrowserId = value; break;
                }
        }
        s.Title ??= file == null ? "?" : Path.GetFileNameWithoutExtension(file);
        foreach (string line in lines) s.Read(line, vars);
        return s;
    }

    void Read(string line, Dictionary<string, string> vars)
    {
        int bar = line.IndexOf('|');
        string verb = (bar < 0 ? line : line.Substring(0, bar)).Trim(), rest = bar < 0 ? "" : line.Substring(bar + 1);
        string flag = null; int last = rest.LastIndexOf('|');
        if (last >= 0 && rest.Substring(last + 1).Trim().ToUpperInvariant() is ("RECURSE" or "SHOWCLI" or "WARNING") and var f) { flag = f; rest = rest.Substring(0, last); }
        if (!Enum.TryParse(verb, true, out Verb v) || !Enum.IsDefined(typeof(Verb), v)) v = Verb.Unknown;
        // In the old 32-bit program %ProgramFiles% meant "Program Files (x86)". Look in both.
        var texts = new List<string> { rest.Trim() };
        if (v is Verb.DeleteFile or Verb.DeleteDir && Regex.IsMatch(rest, "%ProgramFiles%", RegexOptions.IgnoreCase)) texts.Add(Regex.Replace(texts[0], "%ProgramFiles%", "%ProgramFiles(x86)%", RegexOptions.IgnoreCase));
        foreach (string argument in texts.SelectMany(t => Fill(t, vars))) Steps.Add(Resolve(new ScriptStep { Verb = v, Raw = line, Argument = argument, Flag = flag }));
    }

    /// <summary>
    /// Replaces $Name$ with script variables. A browser profile variable stands for every profile, so one line can become
    /// several. Unknown names stay as they are: "$PatchCache$" is a real folder name.
    /// </summary>
    IEnumerable<string> Fill(string text, Dictionary<string, string> vars)
    {
        foreach (var v in vars) text = Regex.Replace(text, @"\$" + Regex.Escape(v.Key) + @"\$|%" + Regex.Escape(v.Key) + "%", _ => v.Value, RegexOptions.IgnoreCase);
        Match m = Regex.Match(text, @"\$(Mozilla|Firefox)Profile(Cache)?\$", RegexOptions.IgnoreCase);
        if (!m.Success) return new[] { text };
        string browser = m.Groups[1].Value.Equals("Firefox", StringComparison.OrdinalIgnoreCase) ? @"Mozilla\Firefox" : BrowserId ?? @"Mozilla\Firefox";
        string profiles = Path.Combine(m.Groups[2].Success ? Where.Local : Where.Roaming, browser, "Profiles");
        return Directory.Exists(profiles) ? Directory.GetDirectories(profiles).Select(p => text.Replace(m.Value, p)).ToArray() : new string[0];
    }

    ScriptStep Resolve(ScriptStep s)
    {
        switch (s.Verb)
        {
            case Verb.DeleteFile or Verb.DeleteDir or Verb.Calc:
            case Verb.Detect when !IsRegistry(s.Argument):
                string path = Real(s.Argument).Trim().Trim('"').TrimEnd('\\');
                int cut = path.LastIndexOf('\\');
                string name = cut < 0 ? "" : path.Substring(cut + 1);
                if (s.Verb == Verb.DeleteFile)
                {
                    s.Folder = cut < 0 ? path : path.Substring(0, cut); s.Pattern = new Wildcard(name); s.Recurse = s.Flag == "RECURSE";
                }
                else
                {
                    bool inner = name is "*" or "*.*";
                    s.Folder = inner ? path.Substring(0, cut) : path; s.Pattern = Wildcard.All; s.Recurse = true; s.RemoveFolder = !inner && s.Verb == Verb.DeleteDir;
                }
                if (s.Folder.Length == 2 && s.Folder[1] == ':') s.Folder += "\\";
                s.Verdict = Guard.Check(s.Folder, s.Pattern, s.Recurse, out s.Reason);
                s.NeedsAdmin = s.Deletes && s.Verdict != Verdict.Refused && !Guard.IsInside(s.Folder, Where.Profile);
                break;
            case Verb.DeleteRegKey:
            case Verb.Detect:
                SplitRegistry(s.Argument, out s.RegistryHive, out s.RegistryKey);
                if (s.Verb == Verb.DeleteRegKey && RegistryRefused(s.RegistryHive, s.RegistryKey)) { s.Verdict = Verdict.Refused; s.Reason = "guard.registry"; }
                s.NeedsAdmin = s.Verb == Verb.DeleteRegKey && s.Verdict != Verdict.Refused && s.RegistryHive == "HKLM";
                break;
            case Verb.Exec or Verb.Echo:
                s.Argument = NativeSystem(s.Argument);
                s.NeedsAdmin = s.Verb == Verb.Exec && AdminTools.IsMatch(s.Argument);
                break;
        }
        return s;
    }

    /// <summary>The old program was 32-bit and had to write SysNative to reach the real System32. We are 64-bit and just use it.</summary>
    static string NativeSystem(string s) => Regex.Replace(s, @"\\sysnative(?=\\|$)", @"\System32", RegexOptions.IgnoreCase);
    static string Real(string s) => NativeSystem(Where.Expand(s));

    static bool IsRegistry(string s) => Regex.IsMatch(s, @"^\s*(HK(LM|CU|CR|U|CC)|HKEY_\w+)\\", RegexOptions.IgnoreCase);

    static void SplitRegistry(string s, out string hive, out string key)
    {
        int cut = s.IndexOf('\\'); string h = (cut < 0 ? s : s.Substring(0, cut)).Trim().ToUpperInvariant();
        hive = h switch { "HKEY_LOCAL_MACHINE" => "HKLM", "HKEY_CURRENT_USER" => "HKCU", "HKEY_CLASSES_ROOT" => "HKCR", "HKEY_USERS" => "HKU", _ => h };
        key = cut < 0 ? "" : s.Substring(cut + 1).Trim().Trim('\\');
    }

    const string CurrentVersion = @"Software\Microsoft\Windows\CurrentVersion", OldApps = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion";

    /// <summary>Registry keys that no script may remove, nor anything below them.</summary>
    static readonly string[] RegistryTrees =
    {
        CurrentVersion + @"\Explorer\VolumeCaches", CurrentVersion + @"\Explorer\User Shell Folders", CurrentVersion + @"\Explorer\Shell Folders", CurrentVersion + @"\Uninstall", CurrentVersion + @"\Run",
        CurrentVersion + @"\RunOnce", CurrentVersion + @"\Policies", OldApps + @"\Uninstall", OldApps + @"\Run", @"Software\Microsoft\Windows NT\CurrentVersion\Winlogon", @"Software\Microsoft\Cryptography", @"Software\Policies", @"Software\Classes\CLSID"
    };

    /// <summary>Keys that must stay themselves, although single keys below them may go.</summary>
    static readonly string[] RegistryKeep = { @"Software\Microsoft\Windows\Shell", @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion", @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell" };

    static bool RegistryRefused(string hive, string key)
    {
        if (hive is not ("HKLM" or "HKCU") || key.IndexOfAny(new[] { '%', '*', '?' }) >= 0) return true;
        if (hive == "HKLM" && !key.StartsWith(@"Software\", StringComparison.OrdinalIgnoreCase)) return true;     // SYSTEM, SAM, SECURITY, BCD
        return key.Split('\\').Length < 3 || RegistryTrees.Concat(RegistryKeep).Any(k => Guard.IsInside(k, key)) || RegistryTrees.Any(t => Guard.IsInside(key, t));
    }

    static RegistryKey Hive(string h) => h == "HKLM" ? RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64) : Registry.CurrentUser;

    static bool KeyExists(ScriptStep s)
    {
        try { using RegistryKey root = Hive(s.RegistryHive); using RegistryKey k = root.OpenSubKey(s.RegistryKey); return k != null; } catch { return false; }
    }

    /// <summary>False if the script looks for a program or setting that isn't on this PC.</summary>
    public bool Applies() => Steps.Where(s => s.Verb == Verb.Detect).All(s =>
        s.RegistryHive != null ? KeyExists(s) : Native.FolderExists(s.Folder) || Native.FileExists(s.Folder));

    /// <summary>Measures what the script would delete. Runs none of its commands.</summary>
    public async Task<ScanOutcome> Preview(ScanPool pool)
    {
        var o = new ScanOutcome();
        if (!Applies()) { o.State = ScanState.NotHere; return o; }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var jobs = new List<(ScriptStep s, ScanJob j)>();
        foreach (ScriptStep s in Steps.Where(s => (s.Verb is Verb.DeleteFile or Verb.DeleteDir or Verb.Calc) && s.Verdict != Verdict.Refused))
            if (seen.Add(s.Folder + "|" + s.Pattern.Text + s.Recurse) && Native.FolderExists(s.Folder)) jobs.Add((s, pool.Measure(s.Folder, s.Pattern, s.Recurse)));
        foreach (var (s, j) in jobs)
        {
            ScanTotals t = await j.Completion.ConfigureAwait(false);
            if (t.Denied > 0 && t.Files == 0) o.Partial = true;
            if (t.Files == 0) continue;
            o.Size += t.OnDisk; o.Files += t.Files; o.Places.Add(new Place { Path = Show(s), Size = t.OnDisk, Files = t.Files });
        }
        foreach (ScriptStep s in Steps.Where(s => s.Verb == Verb.DeleteRegKey && s.Verdict != Verdict.Refused && KeyExists(s))) { o.Files++; o.Places.Add(new Place { Path = s.RegistryHive + "\\" + s.RegistryKey }); }
        o.State = o.Files > 0 || RunsCommands ? ScanState.Ready : ScanState.Nothing;
        return o;
    }

    /// <summary>What a step does, in words, for the questions that come before it.</summary>
    public static string Say(ScriptStep s) => Text.Format(!s.Deletes ? "approve.runs" : s.Folder != null && s.Pattern.MatchesAll && !s.RemoveFolder ? "approve.empties" : "approve.deletes", s.Deletes ? Show(s) : s.Argument);

    public static string Show(ScriptStep s) => s.Folder == null ? s.RegistryHive + "\\" + s.RegistryKey : s.Pattern.MatchesAll ? s.Folder : s.Folder.TrimEnd('\\') + "\\" + s.Pattern.Text;

    /// <summary>
    /// Runs the steps in the order they are written. With <paramref name="system"/> set only the steps that need administrator
    /// rights run, otherwise only the others, so files in the user's profile are always deleted with the user's own rights.
    /// </summary>
    public CleanOutcome Run(bool system, bool agreed, CancellationToken token, Action<string> log)
    {
        var o = new CleanOutcome(); bool commandsAsAdmin = NeedsAdmin;
        string home = File == null ? null : Path.GetDirectoryName(File);
        if (home != null && Path.GetFileName(home).Equals("scripts", StringComparison.OrdinalIgnoreCase)) home = Path.GetDirectoryName(home);
        foreach (ScriptStep s in Steps)
        {
            if (token.IsCancellationRequested) break;
            bool mine = s.Deletes ? s.NeedsAdmin == system : commandsAsAdmin == system;
            if (!mine) continue;
            switch (s.Verb)
            {
                case Verb.DeleteFile or Verb.DeleteDir:
                    if (s.Verdict == Verdict.Refused) { o.Refused++; log?.Invoke(Text.Format("log.refused", Show(s), Text.Get(s.Reason))); break; }
                    if (!Native.FolderExists(s.Folder)) break;
                    var tally = new DeleteTally(); var rules = new DeleteRules { Pattern = s.Pattern, Recurse = s.Recurse, Strict = system, Agreed = agreed, Token = token };
                    SafeDelete.Contents(s.Folder, rules, tally);
                    if (s.RemoveFolder && tally.Skipped == 0 && !token.IsCancellationRequested) SafeDelete.EmptyFolder(s.Folder, rules);
                    o.Add(tally); log?.Invoke(Text.Format("log.deleted", Show(s), tally.Files, Size.Text(tally.Bytes)));
                    if (tally.Problem != null) log?.Invoke(Text.Format("log.refused", Show(s), Text.Get(tally.Problem)));
                    break;
                case Verb.DeleteRegKey:
                    if (s.Verdict == Verdict.Refused) { o.Refused++; log?.Invoke(Text.Format("log.refused", Show(s), Text.Get(s.Reason))); break; }
                    if (!KeyExists(s)) break;
                    try { string backup = Backup(s); using RegistryKey root = Hive(s.RegistryHive); root.DeleteSubKeyTree(s.RegistryKey, false); o.Files++; log?.Invoke(Text.Format("log.regkey", Show(s), backup)); }
                    catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { o.Denied++; log?.Invoke(Show(s) + ": " + e.Message); }
                    break;
                case Verb.Exec:
                    log?.Invoke("> " + s.Argument);
                    RunResult r = s.Flag == "SHOWCLI" ? Shell.RunVisible(s.Argument, token, home)
                        : Shell.Run(Shell.Tool("cmd.exe"), "/d /s /c \"" + s.Argument + "\"", TimeSpan.FromMinutes(10), token, log, home);
                    if (r.TimedOut) { o.Problem ??= "problem.timeout"; log?.Invoke(Text.Format("log.timeout", s.Argument)); }
                    o.Commands++;
                    break;
                case Verb.Start:
                    try { System.Diagnostics.Process.Start(Real(s.Argument)); o.Commands++; } catch (Exception e) { o.Denied++; log?.Invoke(s.Argument + ": " + e.Message); }
                    break;
            }
        }
        return o;
    }

    static string Backup(ScriptStep s)
    {
        string dir = Path.Combine(Settings.DataFolder, "Registry backup"); Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd HHmmss ") + Regex.Replace(s.RegistryKey, @"[\\/:*?""<>|]", "_").Split('\n')[0]);
        file = (file.Length > 200 ? file.Substring(0, 200) : file) + ".reg";
        RunResult r = Shell.Run(Shell.Tool("reg.exe"), $"export \"{(s.RegistryHive == "HKLM" ? "HKLM" : "HKCU")}\\{s.RegistryKey}\" \"{file}\" /y", TimeSpan.FromSeconds(30));
        if (!r.Ok) throw new IOException(Text.Get("log.nobackup"));
        return file;
    }

    /// <summary>Output of the script's Echo commands. Only when the user asks for it, because it does run them.</summary>
    public string Echo(CancellationToken token)
    {
        var sb = new StringBuilder();
        foreach (ScriptStep s in Steps.Where(s => s.Verb == Verb.Echo))
            sb.AppendLine("> " + s.Argument).AppendLine(Shell.Run(Shell.Tool("cmd.exe"), "/d /s /c \"" + s.Argument + "\"", TimeSpan.FromSeconds(20), token).Output);
        return sb.ToString();
    }
}
