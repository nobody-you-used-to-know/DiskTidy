using System;
using System.Collections.Generic;
using System.Globalization;

namespace DiskTidy.Core;

internal enum ScanState
{
    Waiting, Scanning,
    Ready,
    Nothing,
    /// <summary>The program or folder this is about isn't on this PC.</summary>
    NotHere,
    /// <summary>Can't be measured without administrator rights.</summary>
    Locked,
    Failed
}

internal sealed class Place { public string Path; public long Size, Files; }

internal sealed class ScanOutcome
{
    public ScanState State = ScanState.Nothing;
    public long Size, Files;
    /// <summary>Too recent to clean. Shown so that a full Temp folder doesn't look like a mistake.</summary>
    public long Kept;
    /// <summary>The text that says why, if something is kept for another reason than being recent.</summary>
    public string Why;
    public string KeptText => Why != null ? Text.Format(Why, Core.Size.Text(Kept)) : Text.Format("row.recent", Core.Size.Text(Kept), Text.Days(Settings.TempDays));
    /// <summary>Nothing may go yet, but a lot was left alone, so the item is worth showing all the same.</summary>
    public bool Waits => State == ScanState.Nothing && Kept >= 100L << 20 && Why != "row.keeps";
    /// <summary>Part of it could not be read, so there may be more.</summary>
    public bool Partial;
    public string Problem;
    public List<Place> Places = new();
    /// <summary>Programs that are open right now and keep this item's files in use.</summary>
    public List<string> Open = new();
}

internal sealed class CleanOutcome
{
    public long Files, Folders, Links, Bytes, InUse, Denied, Special;
    public int Refused, Commands;
    public string Problem;
    public long Skipped => InUse + Denied + Special + Refused;

    public void Add(DeleteTally t)
    {
        Files += t.Files; Folders += t.Folders; Links += t.Links; Bytes += t.Bytes; InUse += t.InUse; Denied += t.Denied; Special += t.Special;
        Problem ??= t.Problem;
    }

    public void Add(CleanOutcome o)
    {
        Files += o.Files; Folders += o.Folders; Links += o.Links; Bytes += o.Bytes; InUse += o.InUse; Denied += o.Denied; Special += o.Special;
        Refused += o.Refused; Commands += o.Commands; Problem ??= o.Problem;
    }
}

internal static class Size
{
    static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB" };

    /// <summary>Three significant digits in Windows' 1024 units, like File Explorer.</summary>
    public static string Text(long bytes)
    {
        double v = Math.Max(0, bytes); int u = 0;
        while (v >= 999.5 && u < Units.Length - 1) { v /= 1024; u++; }
        string format = u == 0 || v >= 99.95 ? "0" : v >= 9.995 ? "0.0" : "0.00";
        return v.ToString(format, Core.Text.Culture) + "\u00A0" + Units[u];
    }

    public static string Count(long n) => n.ToString("N0", Core.Text.Culture);
}
