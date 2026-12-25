using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DiskTidy.Core;

/// <summary>An update that Windows still lists although a newer one has replaced it.</summary>
internal sealed class OldUpdate
{
    /// <summary>Windows' own name for it: name~key~architecture~language~version.</summary>
    public string Package;
    /// <summary>The number people know it by, and the one of the update that is installed instead.</summary>
    public string Kb, Newer;
    /// <summary>A newer version of this very update is installed.</summary>
    public bool Replaced;
    /// <summary>A full cleanup (/resetbase) marks everything that is installed at that moment as permanent.</summary>
    public bool Permanent;
    /// <summary>Later updates build on it. It must never go.</summary>
    public bool Base;

    /// <summary>Windows takes out its own old monthly updates even when they are permanent, so those are left to it.</summary>
    bool Monthly => Package.StartsWith("Package_for_RollupFix~", StringComparison.OrdinalIgnoreCase) || Package.StartsWith("Package_for_ServicingStack", StringComparison.OrdinalIgnoreCase);

    /// <summary>Windows' cleanup leaves it out every single time, but it may be removed on its own.</summary>
    public bool Stuck => Permanent && Replaced && !Base && !Monthly;
    /// <summary>No cleanup takes it away, and this program doesn't either.</summary>
    public bool Stays => Base || (Permanent && !Stuck && !Monthly);

    public string Name => (Kb ?? Package.Split('~')[0].Replace("Package_for_", "")) + (Package.IndexOf("DotNet", StringComparison.OrdinalIgnoreCase) >= 0 ? " (.NET Framework)" : "");
    public string Line => Newer != null ? Text.Format("update.replaced", Name, Newer) : Name;
}

/// <summary>What Windows' list of installed updates looks like right now.</summary>
internal sealed class UpdateList
{
    public readonly List<OldUpdate> Old = new();
    /// <summary>An update waits for a restart. Until then Windows refuses every cleanup.</summary>
    public bool Restart;
    /// <summary>Differs as soon as an update was added, replaced or removed.</summary>
    public ulong Print = 14695981039346656037;
}

/// <summary>
/// The updates behind "Windows Update cleanup". Windows' plug-in only names a sum: 190 MB for every replaced update, whatever its
/// size. Its cleaning then leaves out those that are marked as permanent, so they are offered again for ever. This looks up which
/// ones they are. Reading needs no administrator rights and changes nothing.
/// </summary>
internal static class Updates
{
    /// <summary>The name of Windows' plug-in, and what it assumes for each old update.</summary>
    public const string Key = "Update Cleanup";
    public const long Flat = 190L << 20;

    const int Superseded = 80, Installed = 112, MarkedPermanent = 0x80;

    /// <summary>The kinds that Windows' plug-in counts. Languages and optional features aren't among them.</summary>
    static readonly HashSet<string> Counted = new(StringComparer.OrdinalIgnoreCase) { "Critical Update", "Hotfix", "Security Update", "Software Update", "Update", "Update Rollup", "Service Pack" };

    public static UpdateList Read()
    {
        try
        {
            using RegistryKey servicing = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing");
            return Read(servicing, Path.Combine(Where.Windows, @"servicing\Packages"));
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return new UpdateList(); }
    }

    internal static UpdateList Read(RegistryKey servicing, string manifests)
    {
        var list = new UpdateList(); var newest = new Dictionary<string, (Version version, string name)>(StringComparer.OrdinalIgnoreCase); var old = new List<(string family, Version version, OldUpdate update)>();
        using RegistryKey packages = servicing?.OpenSubKey("Packages");
        if (packages == null) return list;
        using (RegistryKey restart = servicing.OpenSubKey("RebootPending")) list.Restart = restart != null;
        foreach (string name in packages.GetSubKeyNames())
        {
            int cut = name.LastIndexOf('~');
            // These names become part of a command later on, so nothing that isn't a plain name gets any further.
            if (cut < 0 || !Regex.IsMatch(name, "^[A-Za-z0-9_.~-]+$") || !Version.TryParse(name.Substring(cut + 1), out Version version)) continue;
            using RegistryKey k = packages.OpenSubKey(name);
            if (k?.GetValue("CurrentState") is not int state) continue;
            foreach (char c in name) Mix(c);
            Mix((uint)state);
            string family = name.Substring(0, cut);
            if (state == Installed) { if (!newest.TryGetValue(family, out var n) || n.version < version) newest[family] = (version, name); }
            else if (state == Superseded && k.GetValue("Visibility") is null or 1) old.Add((family, version, new OldUpdate { Package = name, Base = k.GetValue("Baseline") is int b && b != 0, Permanent = IsPermanent(k) }));
        }
        foreach (var (family, version, u) in old)
        {
            var (kb, kind) = Manifest(manifests, u.Package);
            if (kind == null || !Counted.Contains(kind)) continue;
            u.Kb = kb; u.Replaced = newest.TryGetValue(family, out var n) && n.version > version;
            if (u.Replaced) u.Newer = Manifest(manifests, n.name).kb;
            list.Old.Add(u);
        }
        return list;
        void Mix(uint x) => list.Print = unchecked((list.Print ^ x) * 1099511628211);
    }

    static bool IsPermanent(RegistryKey package)
    {
        using RegistryKey owners = package.OpenSubKey("Owners");
        return owners != null && owners.GetValueNames().Any(v => owners.GetValue(v) is int o && (o & 0xFFFF) == MarkedPermanent);
    }

    /// <summary>KB number and kind of an update, from the description that Windows keeps with it.</summary>
    static (string kb, string kind) Manifest(string folder, string package)
    {
        try
        {
            using var file = new StreamReader(Path.Combine(folder, package + ".mum")); var start = new char[8192]; int n = file.ReadBlock(start, 0, start.Length);
            string tag = Regex.Match(new string(start, 0, n), @"<package\s[^>]*>").Value;
            string Value(string name) => Regex.Match(tag, @"\s" + name + "\\s*=\\s*[\"']([^\"']+)") is { Success: true } m ? m.Groups[1].Value : null;
            return (Value("identifier") is string id && Regex.IsMatch(id, @"^KB\d+$", RegexOptions.IgnoreCase) ? id.ToUpperInvariant() : null, Value("releaseType"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, null); }
    }

    /// <summary>
    /// Turns the plug-in's sum into what can really be cleaned, and says which updates it is about. Those that no cleanup takes away
    /// are named, but not offered. <paramref name="kept"/> holds the ones that Windows didn't let go of when it was tried.
    /// </summary>
    public static ScanOutcome Explain(long size, UpdateList list, ICollection<string> kept)
    {
        var stay = list.Old.Where(u => u.Stays || kept.Contains(u.Package)).ToList(); var go = list.Old.Except(stay).ToList();
        // If the sum isn't made of the usual guess, this Windows counts in another way, and each gets an equal share.
        long each = list.Old.Count == 0 ? 0 : size > 0 && size % Flat != 0 ? size / list.Old.Count : Flat, held = each * stay.Count;
        // Windows' plug-in says "nothing" while Windows is busy, although the updates are there.
        var o = new ScanOutcome { Size = list.Old.Count == 0 ? size : size > 0 ? Math.Max(0, size - held) : each * go.Count };
        foreach (OldUpdate u in go.Concat(stay)) o.Places.Add(new Place { Path = u.Line, Size = each });
        if (held > 0) { o.Kept = held; o.Why = "row.keeps"; }
        if (stay.Count > 0 && go.Count == 0 && o.Size < each) o.Size = 0;                        // what is left of an uneven sum
        if (list.Restart && o.Size != 0) { o.Kept += Math.Max(0, o.Size); o.Why = "row.restart"; o.Size = 0; }
        o.State = o.Size != 0 ? ScanState.Ready : ScanState.Nothing; o.Files = o.Size != 0 ? Math.Max(1, go.Count) : 0;
        return o;
    }
}

/// <summary>
/// Cleans up after Windows Update. Old updates that Windows' own cleanup always leaves out are first removed one by one, with the
/// command that Microsoft documents for removing an update. Windows only refuses that for a permanent update while it is in use,
/// and these have been replaced. Everything else, and all the files, are left to Windows' own cleanup.
/// </summary>
internal sealed class UpdateCleanup
{
    // Exchangeable, so that tests can go through all of this without touching Windows.
    public Func<UpdateList> Look = Updates.Read;
    public Func<string, Action<string>, RunResult> Dism = Savers.Dism;
    public Func<long> Free = () => { Native.DiskSpace(Where.Drive, out long free, out _); return free; };
    /// <summary>Lets Windows' plug-in clean. The argument asks it to check afterwards whether it worked.</summary>
    public Func<bool, CleanOutcome> Plugin;

    /// <summary>Windows says that this update can't be removed, or doesn't know it.</summary>
    static readonly string[] Refusals = { "0x800F0825", "0x800F0805" };
    /// <summary>Windows says that it has to be restarted before anything else.</summary>
    const string Pending = "0x800F0806";

    /// <summary>What DISM is told to do for an update that is stuck.</summary>
    public static string Removal(OldUpdate u) => "/norestart /remove-package /packagename:" + u.Package;

    public CleanOutcome Run(CleanContext c)
    {
        UpdateList before = Look(); long free = Free();
        if (before.Restart) return new CleanOutcome { Problem = "problem.restart" };
        var stuck = before.Old.Where(u => u.Stuck).ToList(); int rest = before.Old.Count(u => !u.Stuck && !u.Stays);
        CleanOutcome o = stuck.Count > 0 ? null : Plugin(before.Old.Count == 0);
        // The plug-in does nothing at all once its own count is zero, for example after the stuck ones are gone.
        if (o == null || (rest > 0 && o.Commands == 0 && o.Problem == null)) o = Own(stuck, rest, c);
        if (before.Old.Count > 0 && o.Commands > 0) o.Bytes = Math.Max(0, Free() - free);      // 190 MB for each is only a guess
        if (c.Token.IsCancellationRequested) return o;

        // What counts is what Windows lists now, not what the commands said about themselves.
        UpdateList after = Look(); var names = new HashSet<string>(before.Old.Where(u => !u.Stays).Select(u => u.Package));
        if (after.Restart) o.Problem ??= "problem.finish";
        else if (after.Old.Any(u => names.Contains(u.Package))) o.Problem ??= "problem.kept";
        return o;
    }

    CleanOutcome Own(List<OldUpdate> stuck, int rest, CleanContext c)
    {
        var o = new CleanOutcome(); int step = 0, steps = stuck.Count + 1; long all = Updates.Flat * (stuck.Count + rest); string trouble = null;
        RunResult Do(string what, string arguments)
        {
            void Show(int percent) => c.Progress?.Invoke(all * (step * 100 + percent) / (steps * 100), all, what);
            Show(0); RunResult r = Dism(arguments, line => { if (Savers.Percent(line) is int p) Show(p); }); step++;
            return r;
        }
        foreach (OldUpdate u in stuck)
        {
            if (c.Token.IsCancellationRequested) return o;
            RunResult r = Do(Text.Format("update.removing", u.Name), Removal(u));
            if (r.Ok) { o.Commands++; c.Log?.Invoke(Text.Format("log.update.gone", u.Line)); }
            else { c.Log?.Invoke(Text.Format("log.update.failed", u.Line, r.Code)); Quote(r); if (!Refusals.Contains(r.Code)) trouble = r.Code; }
            if (Waits(r)) return o;
        }
        // Without anything to do for it, Windows' cleanup would only keep the PC busy for minutes.
        if (!c.Token.IsCancellationRequested && o.Commands + rest > 0)
        {
            RunResult r = Do(Text.Get("update.cleaning"), "/cleanup-image /startcomponentcleanup");
            if (r.Ok) { o.Commands++; c.Log?.Invoke(Text.Get("log.update.cleaned")); }
            else { trouble = r.Code; c.Log?.Invoke(Text.Format("space.failed", r.Code)); Quote(r); }
            if (Waits(r)) return o;
        }
        if (trouble != null) o.Problem = Text.Format("space.failed", trouble);
        return o;

        // Until the restart, Windows refuses every further step. What is left by then is offered again.
        bool Waits(RunResult r) => (o.Problem = r.Restart ? "problem.finish" : r.Code == Pending ? "problem.restart" : null) != null;

        // DISM explains an error in a few lines at the end.
        void Quote(RunResult r) { foreach (string line in r.Output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && Savers.Percent(l) == null).Reverse().Take(4).Reverse()) c.Log?.Invoke("   " + line); }
    }
}
