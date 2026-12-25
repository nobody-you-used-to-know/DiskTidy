using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DiskTidy.Core;

internal sealed class CleanReport
{
    public long FreeBefore, FreeAfter, Bytes; public bool Cancelled, Declined;
    public readonly List<(CleanItem item, CleanOutcome outcome)> Items = new();
    /// <summary>What Windows itself says was gained. Other programs write at the same time, so it can differ from the sum.</summary>
    public long Gained => FreeAfter - FreeBefore;
}

/// <summary>Scans and cleans. The window and the command line both use this, so they behave the same.</summary>
internal sealed class Engine : IDisposable
{
    readonly SemaphoreSlim _starting = new(1);
    HelperLink _user, _system; (ulong print, long size)? _updates;

    public List<CleanItem> Items { get; private set; }
    public Engine(List<CleanItem> items = null) { Items = items ?? Catalog.Build(); }
    public void Reload() => Items = Catalog.Build();

    /// <summary>System files can be read and cleaned.</summary>
    public bool Unlocked => Rights.Elevated || _system is { Alive: true };

    /// <summary>Asks Windows for administrator rights, once. False if the user said no.</summary>
    public async Task<bool> Unlock() => Rights.Elevated || await Link(true).ConfigureAwait(false) != null;

    async Task<HelperLink> Link(bool system)
    {
        await _starting.WaitAsync().ConfigureAwait(false);
        try
        {
            HelperLink have = system ? _system : _user;
            if (have is { Alive: true }) return have;
            have?.Dispose();
            HelperLink fresh = await HelperLink.Start(system).ConfigureAwait(false);
            if (system) _system = fresh; else _user = fresh;
            return fresh;
        }
        finally { _starting.Release(); }
    }

    /// <param name="quick">Reuse what can't have changed since the last time.</param>
    public async Task Scan(IEnumerable<CleanItem> items, Action<CleanItem, ScanOutcome> done, CancellationToken token, bool quick = false)
    {
        using var pool = new ScanPool(token);
        var context = new ScanContext { Pool = pool, Token = token, TempDays = Settings.TempDays, DownloadDays = Settings.DownloadDays, Quick = quick };
        await Task.WhenAll(items.Select(async item =>
        {
            ScanOutcome o;
            try { o = await Task.Run(() => Measure(item, context), token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { o = new ScanOutcome { State = ScanState.Failed, Problem = e.Message }; }
            if (!token.IsCancellationRequested) done(item, o);
        })).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

    async Task<ScanOutcome> Measure(CleanItem item, ScanContext c)
    {
        // Without administrator rights a look at system files gives half the truth, so there is none until the user unlocks them.
        if (item.Admin && !Unlocked && item is not ScriptItem) return new ScanOutcome { State = ScanState.Locked };
        bool system = item.Admin, updates = item is HandlerItem { Key: Updates.Key };
        // Asking Windows about its old updates takes about ten seconds, and the answer only changes when an update does.
        UpdateList list = updates ? Updates.Read() : null;
        if (updates && c.Quick && _updates is var (print, size) && print == list.Print) return Updates.Explain(size, list, Settings.KeptUpdates);
        ScanOutcome o;
        if (item.Hosted || (system && !Rights.Elevated && item is not ScriptItem))
        {
            HelperLink link = await Link(system).ConfigureAwait(false);
            if (link == null) return new ScanOutcome { State = ScanState.Locked };
            o = Wire.UnpackScan(await link.Ask(c.Token, null, "scan", item.Id, c.TempDays.ToString()).ConfigureAwait(false), 2);
            // Plug-ins we have no text for bring their own.
            if (item is HandlerItem { Known: false } h && o.Places.Count > 0) { string[] t = o.Places[0].Path.Split(new[] { '\n' }, 2); h.SetTexts(t[0], t[1]); o.Places.Clear(); }
            // Windows' own list says which updates it is about, even when the plug-in is too busy to answer.
            if (updates && o.State != ScanState.Failed) _updates = (list.Print, o.Size);
            if (updates && (o.State != ScanState.Failed || list.Old.Count > 0)) o = Updates.Explain(o.Size, list, Settings.KeptUpdates);
        }
        else o = await item.Scan(c).ConfigureAwait(false);
        // A few empty files are no reason to offer anything.
        if (o.State == ScanState.Ready && o.Size == 0 && item.FreesSpace && item is not ScriptItem) o.State = ScanState.Nothing;
        return o;
    }

    /// <summary>
    /// Cleans the items one after another. Files that belong to the user are deleted with the user's rights, system files by
    /// the elevated helper. <paramref name="agreed"/> holds the items the user confirmed explicitly.
    /// </summary>
    public async Task<CleanReport> Clean(IReadOnlyList<CleanItem> items, ISet<string> agreed, Action<CleanItem, long, long, string> progress, Action<CleanItem, CleanOutcome> done, Action<string> log, CancellationToken token)
    {
        var report = new CleanReport();
        Native.DiskSpace(Where.Drive, out report.FreeBefore, out _);
        bool admin = items.Any(i => i.Admin);
        if (admin && !await Unlock().ConfigureAwait(false)) report.Declined = true;

        var scripts = items.OfType<ScriptItem>().Where(s => s.Admin).ToList(); bool scriptsApproved = Rights.Elevated;
        if (scripts.Count > 0 && !Rights.Elevated && !report.Declined)
        {
            HelperLink link = await Link(true).ConfigureAwait(false);
            scriptsApproved = link != null && (await link.Ask(token, null, "approve", scripts.Select(s => s.Script.File).ToArray()).ConfigureAwait(false))[2] == "1";
        }

        foreach (CleanItem item in items.OrderBy(i => i.Admin))
        {
            if (token.IsCancellationRequested) break;
            progress?.Invoke(item, 0, 0, null);
            log?.Invoke(""); log?.Invoke(item.Title);
            CleanOutcome o;
            try
            {
                bool yes = agreed.Contains(item.Id);
                if (item.Confirm && !yes) o = new CleanOutcome { Refused = 1, Problem = "guard.personal" };
                else if (item is ScriptItem { Admin: true } && !scriptsApproved) o = new CleanOutcome { Refused = 1, Problem = "problem.declined" };
                else if (item.Admin && report.Declined) o = new CleanOutcome { Refused = 1, Problem = "problem.declined" };
                else o = await Task.Run(() => One(item, yes, progress, log, token)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { o = new CleanOutcome { Problem = e.Message }; }
            string why = Text.Find(o.Problem) ?? o.Problem ?? Text.Get(o.InUse > 0 ? "problem.inuse" : "problem.denied");
            if (o.Skipped > 0) log?.Invoke(Text.Format("log.skipped", Size.Count(o.Skipped), why)); else if (o.Problem != null) log?.Invoke(Text.Format("log.problem", why));
            if (o.Problem == "problem.kept") { Settings.KeptUpdates = new HashSet<string>(Updates.Read().Old.Where(u => !u.Stays).Select(u => u.Package)); Settings.Save(); }
            report.Items.Add((item, o)); report.Bytes += o.Bytes;
            done?.Invoke(item, o);
        }
        report.Cancelled = token.IsCancellationRequested;
        Native.DiskSpace(Where.Drive, out report.FreeAfter, out _);
        return report;
    }

    async Task<CleanOutcome> One(CleanItem item, bool agreed, Action<CleanItem, long, long, string> progress, Action<string> log, CancellationToken token)
    {
        CleanContext Context(bool system) => new() { Token = token, System = system, Agreed = agreed, TempDays = Settings.TempDays, DownloadDays = Settings.DownloadDays, Log = log, Progress = (d, t, s) => progress?.Invoke(item, d, t, s) };
        if (item is ScriptItem script)
        {
            CleanOutcome sum = script.Clean(Context(false));
            if (script.Admin) sum.Add(Rights.Elevated ? script.Clean(Context(true)) : await Remote(true).ConfigureAwait(false));
            return sum;
        }
        if (item.Hosted || (item.Admin && !Rights.Elevated)) return await Remote(item.Admin).ConfigureAwait(false);
        return item.Clean(Context(item.Admin));

        async Task<CleanOutcome> Remote(bool system)
        {
            HelperLink link = await Link(system).ConfigureAwait(false) ?? throw new HelperGoneException();
            string[] m = await link.Ask(token, news => { if (news[0] == "log") log?.Invoke(news[2]); else progress?.Invoke(item, long.Parse(news[2]), long.Parse(news[3]), news[4]); },
                "clean", item.Id, Settings.TempDays.ToString(), agreed ? "1" : "0").ConfigureAwait(false);
            return Wire.UnpackClean(m, 2);
        }
    }

    /// <summary>Runs one of the fixed commands of the "Save space" page. Null if the user declined.</summary>
    public async Task<RunResult> Save(string command, Action<string> line, CancellationToken token)
    {
        if (Rights.Elevated) return await Task.Run(() => Savers.Run(command, token, line)).ConfigureAwait(false);
        HelperLink link = await Link(true).ConfigureAwait(false);
        if (link == null) return null;
        string[] m = await link.Ask(token, news => line?.Invoke(news[2]), "saver", command).ConfigureAwait(false);
        return new RunResult { ExitCode = int.Parse(m[3]), Output = m[4], Cancelled = m[2] == "cancelled" };
    }

    public void Dispose() { _user?.Dispose(); _system?.Dispose(); }
}
