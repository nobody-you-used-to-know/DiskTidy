using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using DiskTidy.Core;

namespace DiskTidy.Ui;

internal sealed class PlaceRow { public string Path { get; set; } public string Files { get; set; } public string Size { get; set; } }

/// <summary>One item as it is shown on the "Clean up" page.</summary>
internal sealed class Row : Observable
{
    public readonly CleanItem Item; public ScanOutcome Scan { get; private set; } public CleanOutcome Result { get; private set; }
    readonly Action _changed; bool _on, _open, _visible, _frozen, _was, _had, _fresh, _held;

    public Row(CleanItem item, Action changed) { Item = item; _changed = changed; }

    public string Title => Item.Title;
    public string About => Item.About;
    public string Caution => Item.Caution;
    public bool On { get => _on; set { if (Set(ref _on, value)) _changed(); } }
    public bool Open { get => _open; set => Set(ref _open, value); }
    public bool Visible { get => _visible; set => Set(ref _visible, value); }
    /// <summary>Being checked right now. What is known from the last time stays on show until then.</summary>
    public bool Checking { get; private set; }
    /// <summary>Can be cleaned now. After a cleanup that is only so if a later check has found something again.</summary>
    public bool Ready => Scan?.State == ScanState.Ready && (Result == null || (_fresh && !_held));
    public bool CanCheck => Ready && !_frozen;
    /// <summary>The row tells what the cleanup did, not what could be cleaned.</summary>
    bool Finished => Result != null && !Ready;
    public bool Cleaned => Finished && Result.Problem == null;
    public bool Waits => Result == null && Scan?.Waits == true;
    /// <summary>Several of Windows' plug-ins always report an error on some PCs. That isn't worth a line, unless there was something before.</summary>
    bool Mute => Scan?.State == ScanState.Failed && Item is HandlerItem { Key: not Updates.Key } && !_had;
    public bool HasNothing => Result == null && !Waits && (Mute || Scan?.State is ScanState.Nothing or ScanState.NotHere or ScanState.Locked or ScanState.Waiting);
    /// <summary>Not looked at yet: show it only if it was on the list before or takes long, so nothing pops up and vanishes again.</summary>
    public bool Expected => Scan == null && (_was || (Item.Slow && Checking));
    public long Size => Ready && Item.FreesSpace && !Item.ViaBin ? Math.Max(0, Scan.Size) : 0;

    public string Amount => Finished ? (Item.FreesSpace && Result.Bytes > 0 ? Text.Format("row.freed", Core.Size.Text(Result.Bytes)) : Result.Problem is null or "problem.finish" ? Text.Get("row.done") : Text.Get("row.not"))
        : Scan == null ? Text.Get("row.busy")
        : Scan.State == ScanState.Failed ? Text.Get("row.failed")
        : Scan.State == ScanState.Waiting ? Text.Get("row.unchecked")
        : Scan.State == ScanState.Locked ? Text.Get("row.locked")
        : Scan.State != ScanState.Ready ? Text.Get("row.nothing")
        : !Item.FreesSpace || (Item is ScriptItem && Scan.Size == 0) ? Text.Get("row.nospace")
        : Scan.Size < 0 ? Text.Get("row.unknown") : Core.Size.Text(Scan.Size);
    public FontWeight AmountWeight => Size > 0 || (Ready && Item.ViaBin) || (Finished && Result.Bytes > 0) ? FontWeights.SemiBold : FontWeights.Normal;

    public string Note => Finished
            ? Result.Problem != null ? Text.Find(Result.Problem) ?? Result.Problem
                : _held && Scan.Size > 0 && Item.FreesSpace ? Text.Format(Result.InUse > 0 ? "row.inuse" : "row.stayed", Core.Size.Text(Scan.Size))
                : Result.Skipped > 0 ? Text.Format("row.left", Core.Size.Count(Result.Skipped)) : null
            : Scan?.Open.Count > 0 ? Text.Format(Scan.Open.Count == 1 ? "row.open" : "row.opens", string.Join(", ", Scan.Open))
            : FreedBefore ? Text.Format("row.freed", Core.Size.Text(Result.Bytes))
            : Scan?.State == ScanState.Nothing && Scan.Kept > 0 ? Scan.KeptText : null;
    bool FreedBefore => Ready && Result?.Bytes > 0;
    /// <summary>The note is only information, not something to look into.</summary>
    public bool Calm => Waits || (FreedBefore && Scan.Open.Count == 0) || (Result == null && Scan?.State == ScanState.Nothing);

    public string Spoken => Title + ", " + Amount + (Note != null ? ", " + Note : "");
    public string SpokenDetails => Title + ": " + Text.Get("row.details");

    const int Shown = 25;
    public IEnumerable<PlaceRow> Places
    {
        get
        {
            var list = (Scan?.Places ?? new List<Place>()).Take(Shown).Select(p => new PlaceRow { Path = p.Path, Files = p.Files > 0 ? Text.Count("row.files", p.Files) : "", Size = p.Size > 0 ? Core.Size.Text(p.Size) : "" }).ToList();
            if (Item is ScriptItem s)
            {
                var commands = s.Script.Steps.Where(x => x.Verb is Verb.Exec or Verb.Start).ToList(); var refused = s.Script.Steps.Where(x => x.Deletes && x.Verdict == Verdict.Refused).ToList();
                if (commands.Count > 0) { list.Add(new PlaceRow { Path = Text.Get("row.commands") }); list.AddRange(commands.Select(x => new PlaceRow { Path = "    " + x.Argument })); }
                if (refused.Count > 0) { list.Add(new PlaceRow { Path = Text.Get("row.refused") }); list.AddRange(refused.Select(x => new PlaceRow { Path = "    " + CleanScript.Show(x) + "  (" + Text.Get(x.Reason) + ")" })); }
            }
            return list;
        }
    }

    public string More
    {
        get
        {
            if (Scan == null) return null;
            var lines = new List<string>();
            if (Scan.Places.Count > Shown) lines.Add(Text.Format("row.more", Core.Size.Count(Scan.Places.Count - Shown)));
            if (Item is HandlerItem) lines.Add(Text.Get(Scan.Places.Any(p => p.Size == Updates.Flat) ? "row.updates" : "row.windows"));
            if (Scan.Kept > 0) lines.Add(Scan.Why != null ? Text.Get(Scan.Why + ".more") : Scan.Files > 0 ? Text.Format("row.kept", Core.Size.Text(Scan.Kept), Text.Days(Settings.TempDays)) : Text.Get("row.recent.more"));
            if (Scan.Partial && Item is not ScriptItem { Admin: false }) lines.Add(Text.Get("row.partial"));
            if (Scan.Problem != null) lines.Add(Text.Find(Scan.Problem) ?? Scan.Problem);
            return lines.Count > 0 ? string.Join("\n", lines) : null;
        }
    }

    /// <summary>A check begins. With <paramref name="anew"/> the result of the last cleanup goes, otherwise it stays on show.</summary>
    public void Look(bool anew)
    {
        _was = Visible; Checking = true;
        if (Scan != null && Scan.State != ScanState.Failed) _had = Scan.State == ScanState.Ready;
        if (Scan?.State is ScanState.Waiting or ScanState.Locked || (anew && Result != null && !_fresh)) Scan = null;      // tells nothing, or was measured before the cleanup
        if (anew) { Result = null; _held = false; }
        All();
    }

    /// <param name="after">The check right after a cleanup. What was in use a moment ago still is, so offering it again would be no help.</param>
    public void Set(ScanOutcome scan, bool after = false)
    {
        Scan = scan; Checking = false; _fresh = true;
        _held = Result != null && (!Item.FreesSpace || (after && (Result.Skipped > 0 || Result.Problem != null || scan.Size < 0)));
        All();
    }

    public void Set(CleanOutcome result) { Result = result; _fresh = _held = false; All(); }

    /// <summary>The check ended without an answer for this row.</summary>
    public void Stop() { if (!Checking) return; Checking = false; Scan ??= new ScanOutcome { State = ScanState.Waiting }; All(); }

    /// <summary>Takes over what is known, for the same item in another language.</summary>
    public void Take(Row other) { Scan = other.Scan; Result = other.Result; _fresh = other._fresh; _held = other._held; _had = other._had; _was = other.Visible; All(); }
    public void Freeze(bool on) { _frozen = on; Changed(nameof(CanCheck)); }
    void All() => Changed("");
}

internal sealed class RowGroup : Observable
{
    public string Id { get; set; } public string Title => Text.Get("group." + Id);
    public List<Row> Rows { get; set; }
    bool _locked, _visible; string _amount;
    /// <summary>System files that can't be checked until the user allows it.</summary>
    public bool Locked { get => _locked; set => Set(ref _locked, value); }
    public bool Visible { get => _visible; set => Set(ref _visible, value); }
    public bool HasRows => Rows.Any(r => r.Visible);
    public string Amount { get => _amount; private set => Set(ref _amount, value); }

    public void Update(bool showEmpty, bool unlocked)
    {
        foreach (Row r in Rows) r.Visible = !(r.Item.Admin && !unlocked && r.Item is not ScriptItem) && (showEmpty || (r.Scan == null && r.Result == null ? r.Expected : !r.HasNothing));
        Locked = Id == "system" && !unlocked; Visible = Locked || HasRows; Changed(nameof(HasRows));
        long size = Rows.Sum(r => r.Size); Amount = size > 0 ? Core.Size.Text(size) : null;
    }
}
