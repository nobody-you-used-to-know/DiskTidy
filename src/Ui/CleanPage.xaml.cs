using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shell;
using System.Windows.Threading;
using DiskTidy.Core;
using Text = DiskTidy.Core.Text;
using Size = DiskTidy.Core.Size;

namespace DiskTidy.Ui;

internal partial class CleanPage : UserControl
{
    /// <summary>The kind of check that is running. Nobody asked for a quiet one, so it never gets in the way.</summary>
    enum Look { None, Shown, Quiet }

    /// <summary>What is shown counts as up to date for this many seconds.</summary>
    const int Fresh = 60;

    readonly MainWindow _window; List<RowGroup> _groups; HashSet<string> _picked; CancellationTokenSource _stop; Row _current;
    Look _look; readonly Stopwatch _since = new(); DateTime? _checked; bool _system, _after;
    readonly DispatcherTimer _draw = new() { Interval = TimeSpan.FromMilliseconds(60) };
    bool _quiet, _showEmpty = Settings.ShowEmpty; List<string> _log = new(); CleanReport _report; string _trouble;

    IEnumerable<Row> Rows => _groups.SelectMany(g => g.Rows);

    public CleanPage(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        foreach (string p in new[] { "recommended", "thorough", "none", "custom" }) Preset.Items.Add(new ComboBoxItem { Content = Text.Get("preset." + p), Tag = p, ToolTip = Text.Find("preset." + p + ".about") });
        Rebuild();
        _draw.Tick += (_, _) => { _draw.Stop(); Update(); };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) return;
            _showEmpty = Settings.ShowEmpty; Update(); Refresh();
        };
    }

    public void Rebuild()
    {
        _picked = Settings.Selection ?? Catalog.Preset(_window.Engine.Items, Level.Recommended);
        _groups = _window.Engine.Items.GroupBy(i => i.Group).Select(g => new RowGroup { Id = g.Key, Rows = g.Select(i => new Row(i, Ticked)).ToList() }).ToList();
        _quiet = true; foreach (Row r in Rows) r.On = _picked.Contains(r.Item.Id); _quiet = false;
        Groups.ItemsSource = _groups;
        Update();
    }

    /// <summary>The ticks were changed on another page.</summary>
    public void Retick()
    {
        _picked = Settings.Selection ?? Catalog.Preset(_window.Engine.Items, Level.Recommended); _report = null;
        _quiet = true; foreach (Row r in Rows) r.On = _picked.Contains(r.Item.Id); _quiet = false;
        Update();
    }

    /// <summary>Keeps the results when the page is built again in another language.</summary>
    public void TakeOver(CleanPage old)
    {
        var had = old.Rows.ToDictionary(r => r.Item.Id, StringComparer.OrdinalIgnoreCase);
        foreach (Row r in Rows) if (had.TryGetValue(r.Item.Id, out Row o)) r.Take(o);
        _checked = old._checked; _system = old._system;
        if (Rows.Any(r => r.Scan == null)) Scan(); else Update();
    }

    // --- ticks and presets

    void Ticked()
    {
        if (_quiet) return;
        _report = null; _trouble = null;
        _picked = new HashSet<string>(Rows.Where(r => r.On).Select(r => r.Item.Id), StringComparer.OrdinalIgnoreCase);
        Settings.Selection = CurrentPreset() == "recommended" ? null : _picked; Settings.Save();
        Update();
    }

    string CurrentPreset()
    {
        if (_picked.Count == 0) return "none";
        foreach (var (name, level) in new[] { ("recommended", Level.Recommended), ("thorough", Level.Thorough) }) if (_picked.SetEquals(Catalog.Preset(_window.Engine.Items, level))) return name;
        return "custom";
    }

    void PresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_quiet || (Preset.SelectedItem as ComboBoxItem)?.Tag is not string p || p == "custom") return;
        HashSet<string> want = p == "none" ? new HashSet<string>() : Catalog.Preset(_window.Engine.Items, p == "thorough" ? Level.Thorough : Level.Recommended);
        _quiet = true; foreach (Row r in Rows) r.On = want.Contains(r.Item.Id); _quiet = false;
        Ticked();
    }

    // --- showing

    void Update()
    {
        bool working = _window.Working, unlocked = _window.Engine.Unlocked;
        foreach (RowGroup g in _groups) g.Update(_showEmpty, unlocked);
        long picked = Rows.Where(r => r.On).Sum(r => r.Size), found = Rows.Sum(r => r.Size); int count = Rows.Count(r => r.On && r.Ready);
        bool shown = _look == Look.Shown, stopped = Rows.Any(r => r.Scan?.State == ScanState.Waiting);
        Native.DiskSpace(Where.Drive, out long free, out long total);

        if (_report != null) { Headline(Size.Text(Math.Max(0, _report.Bytes)), "hero.freed"); Under.Text = Gain(_report); }
        else if (!working)
        {
            bool nothing = !shown && found == 0;
            Headline(nothing ? "" : Size.Text(picked), nothing ? stopped ? "hero.stopped" : "hero.clean" : "hero.ready");
            Under.Text = shown ? Text.Get("hero.scanning") : stopped ? Text.Get("hero.stopped.about") : count == 0 && !nothing ? Text.Get("hero.nothing") + ". " + Text.Format("hero.found", Size.Text(found)) : found > picked ? Text.Format("hero.found", Size.Text(found)) : Text.Format("drive.free", Size.Text(free), Size.Text(total));
        }
        Bar.Show(total - free - picked, picked, total);
        LegendUsed.Text = Text.Format("drive.used", Size.Text(total - free - picked)); LegendPick.Text = Text.Format("drive.pick", Size.Text(picked)); LegendFree.Text = Text.Format("drive.free", Size.Text(free), Size.Text(total));
        Legend.Visibility = working ? Visibility.Hidden : Visibility.Visible; PickEntry.Visibility = picked > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(Bar, Text.Format("drive.name", Where.Drive.TrimEnd('\\')) + ": " + LegendUsed.Text + ", " + LegendPick.Text + ", " + LegendFree.Text);
        Bar.Visibility = working ? Visibility.Collapsed : Visibility.Visible; Progress.Visibility = working ? Visibility.Visible : Visibility.Collapsed;

        if (!working)
        {
            var open = Rows.Where(r => r.Checking).ToList();
            Status.Text = _trouble ?? (open.Count is 1 or 2 && (shown || _after) ? Text.Format("bar.last", string.Join(", ", open.Select(r => r.Title))) : shown ? Text.Format("bar.scanning", Rows.Count() - open.Count, Rows.Count())
                : _after && open.Count > 0 ? Text.Get("bar.left") : Text.Count("bar.selected", count));
            CleanButton.Content = picked > 0 ? Text.Get("do.clean") + "  " + Size.Text(picked) : Text.Get("do.clean"); CleanButton.IsEnabled = count > 0 && !Unknown;
            ScanButton.Content = Text.Get(shown ? "do.cancel" : "do.scan"); ScanButton.IsEnabled = true;
        }
        CleanButton.SetResourceReference(StyleProperty, working ? typeof(Button) : "AccentButton"); PresetBox.IsEnabled = !working; Result.Visibility = _report != null ? Visibility.Visible : Visibility.Collapsed;
        int empty = Rows.Count(r => r.HasNothing && (unlocked || !r.Item.Admin));
        EmptyButton.Visibility = !shown && !working && empty > 0 ? Visibility.Visible : Visibility.Collapsed; EmptyButton.Content = _showEmpty ? Text.Get("empty.hide") : Text.Count("empty.show", empty);
        _quiet = true; string now = CurrentPreset(); foreach (ComboBoxItem i in Preset.Items) { if ((string)i.Tag == now) Preset.SelectedItem = i; if ((string)i.Tag == "custom") i.Visibility = now == "custom" ? Visibility.Visible : Visibility.Collapsed; } _quiet = false;
    }

    void Headline(string number, string caption) { Number.Text = number; Gap.Text = number.Length > 0 ? "  " : ""; Caption.Text = Text.Get(caption); }

    /// <summary>What Windows says about the drive now. That is the number that counts; the sum of file sizes can differ.</summary>
    public static string Gain(CleanReport r) => r.Gained > 0 ? Text.Format("result.gain", Where.Drive.TrimEnd('\\'), Size.Text(r.FreeAfter), Size.Text(r.Gained)) : Text.Format("result.drive", Where.Drive.TrimEnd('\\'), Size.Text(r.FreeAfter));

    void RowClicked(object sender, MouseButtonEventArgs e) { if (((FrameworkElement)sender).DataContext is Row r && e.OriginalSource is not CheckBox) r.Open = !r.Open; }
    void ToggleEmpty(object sender, RoutedEventArgs e) { _showEmpty = !_showEmpty; Update(); }
    async void ShowLog(object sender, RoutedEventArgs e) => await _window.Ask(Text.Get("result.log"), MainWindow.LogView(_log), Text.Get("do.close"));

    // --- checking

    /// <summary>A ticked item was never checked so far. Cleaning now would leave it out without a word.</summary>
    bool Unknown => Rows.Any(r => r.On && r.Checking && r.Scan == null);

    // A double click must not stop the check that its first click has started.
    void ScanClicked(object sender, RoutedEventArgs e) { if (_look != Look.Shown) Scan(); else if (_since.ElapsedMilliseconds > 600) { EndCheck(); Update(); } }
    public void Stop() => _stop?.Cancel();

    /// <summary>Checks everything, because the user wants to know.</summary>
    /// <param name="quick">Not because of this button, so what can't have changed needn't be measured again.</param>
    public void Scan(bool quick = false) => Check(Rows.ToList(), Look.Shown, quick);
    public void ScanAgain() { if (_look != Look.Shown) Scan(); }

    /// <summary>Something else has changed what is on the drive.</summary>
    public void Outdated() { if (_checked != null) _checked = DateTime.MinValue; }

    /// <summary>
    /// The window or this page came back to the front. Files come and go meanwhile, so everything is checked again by itself if
    /// that was a while ago. Whether an app is still open is always looked at, because people go and close it.
    /// </summary>
    public void Refresh()
    {
        if (_checked is not DateTime last || !IsVisible || _look != Look.None || _window.Working || _window.Paused || _window.Asking) return;
        double age = (DateTime.UtcNow - last).TotalSeconds; bool unlocked = _window.Engine.Unlocked;
        if (!unlocked) _system = false;
        Check(age is < 0 or > Fresh ? Rows.ToList() : Rows.Where(r => r.Scan?.Open.Count > 0 || r.Result?.Problem == "problem.running" || r.Scan?.State == ScanState.Waiting || (r.Item.Admin && unlocked && !_system)).ToList(), Look.Quiet);
    }

    /// <summary>Ends the check that is running. What was known before stays on show.</summary>
    void EndCheck() { Stop(); _draw.Stop(); _stop = null; _look = Look.None; _after = false; foreach (Row r in Rows) r.Stop(); }

    async void Check(List<Row> rows, Look how, bool quick = true, bool after = false)
    {
        if (_window.Working || _window.Paused || _window.Gone || rows.Count == 0) return;
        EndCheck();
        var stop = _stop = new CancellationTokenSource(); var byItem = rows.ToDictionary(r => r.Item); DateTime now = DateTime.UtcNow;
        _look = how; _after = after; _since.Restart(); if (how == Look.Shown) { _report = null; _trouble = null; }
        // From here on, system files count as looked at. Otherwise some that stay unreadable would be checked for ever.
        if (_window.Engine.Unlocked && Rows.Where(r => r.Item.Admin).All(rows.Contains)) _system = true;
        foreach (Row r in rows) r.Look(how == Look.Shown);
        Update();
        try
        {
            await _window.Engine.Scan(rows.Select(r => r.Item), (item, o) => Dispatcher.BeginInvoke(() =>
            {
                if (stop.IsCancellationRequested) return;
                byItem[item].Set(o, after);
                // Drawing waits a moment for more results. A quiet check changes the list in one go, so that nothing jumps around under the mouse.
                if (how == Look.Shown || !rows.Any(r => r.Checking && !r.Item.Slow)) _draw.Start();
            }), stop.Token, quick);
        }
        catch (OperationCanceledException) { }
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (_stop != stop) return;                                             // stopped, or something else took over
        if (rows.Count == Rows.Count() && !stop.IsCancellationRequested) _checked = now;
        EndCheck(); Update();
    }

    async void Unlock(object sender, RoutedEventArgs e)
    {
        var b = (Button)sender; b.IsEnabled = false;
        bool ok = false; string problem = Text.Get("unlock.no");
        try { ok = await _window.Engine.Unlock(); } catch (Exception x) when (x is IOException or System.ComponentModel.Win32Exception) { problem = x.Message; }
        b.IsEnabled = true;
        if (ok) Check(Rows.Where(r => r.Item.Admin || r.Checking || r.Scan == null || r.Scan.State == ScanState.Waiting).ToList(), Look.Shown, false); else { _trouble = problem; Update(); }
    }

    // --- cleaning

    async void CleanClicked(object sender, RoutedEventArgs e)
    {
        if (_window.Working) { Stop(); CleanButton.IsEnabled = false; Status.Text = Text.Get(_current?.Item is HandlerItem { Key: Updates.Key } ? "bar.stopping.windows" : "bar.stopping"); return; }
        var rows = Rows.Where(r => r.On && r.Ready).ToList();
        if (rows.Count == 0 || Unknown || _window.Paused) return;
        EndCheck(); Update();

        // 1. Programs that are open and hold on to their caches.
        var held = await Paused(() => rows.Select(r => (r, files: r.Item.LockFiles().ToArray(), apps: r.Item is ScriptItem s ? s.Script.Apps.Where(Shell.IsRunning).ToArray() : new string[0])).Where(x => x.files.Length + x.apps.Length > 0).Select(x => (x.r, x.files, x.apps, names: Locks.Holders(x.files).Concat(x.apps).ToArray())).ToList());
        if (held.Count > 0)
        {
            var body = new StackPanel(); body.Children.Add(MainWindow.Line(Text.Get("open.text")));
            foreach (string name in held.SelectMany(h => h.names.Length > 0 ? h.names : new[] { h.r.Title }).Distinct(StringComparer.OrdinalIgnoreCase)) body.Children.Add(MainWindow.Line("•  " + name, top: 8));
            int answer = await _window.Ask(Text.Get("open.title"), body, Text.Get("open.close"), Text.Get("open.skip"), Text.Get("do.cancel"));
            if (answer == 2) { Refresh(); return; }
            if (answer == 0)
            {
                Status.Text = Text.Get("open.closing");
                await Paused(() => { foreach (var h in held) { if (h.files.Length > 0) Locks.Release(h.files); foreach (string a in h.apps) Shell.Close(a); } return true; });
            }
            // Scripts expect their app to be closed. Our own items check that themselves, app by app.
            rows.RemoveAll(r => r.Item is ScriptItem s && s.Script.Apps.Any(Shell.IsRunning));
        }

        // 2. Things that can't be undone.
        var agreed = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var ask = rows.Where(r => r.Item.Confirm).ToList();
        if (ask.Count > 0)
        {
            var body = new StackPanel(); body.Children.Add(MainWindow.Line(Text.Get("sure.text")));
            foreach (Row r in ask)
            {
                TextBlock title = MainWindow.Line(r.Title + (r.Size > 0 ? "  –  " + r.Amount : ""), top: 14); title.FontWeight = FontWeights.SemiBold; body.Children.Add(title);
                if (r.Caution != null) body.Children.Add(MainWindow.Line(r.Caution, true, 2));
                if (r.Item is ScriptItem s)
                {
                    foreach (ScriptStep x in s.Script.Steps.Where(x => x.Verb is Verb.Exec or Verb.Start)) body.Children.Add(MainWindow.Line(CleanScript.Say(x), true, 2));
                    foreach (ScriptStep x in s.Script.Steps.Where(x => x.Deletes && x.Verdict == Verdict.Ask && (x.Folder == null || Native.FolderExists(x.Folder)))) body.Children.Add(MainWindow.Line(CleanScript.Say(x), true, 2));
                }
            }
            int answer = await _window.Ask(Text.Get("sure.title"), body, Text.Get("sure.yes"), Text.Get("sure.no"), Text.Get("do.cancel"));
            if (answer == 2) { Refresh(); return; }
            if (answer == 0) agreed.UnionWith(ask.Select(r => r.Item.Id)); else rows.RemoveAll(ask.Contains);
        }
        if (rows.Count > 0 && !_window.Gone) await Run(rows, agreed); else Refresh();
    }

    /// <summary>Does something in the background that decides how to go on, so nothing else may start meanwhile.</summary>
    async Task<T> Paused<T>(Func<T> work) { _window.Pause(true); try { return await Task.Run(work); } finally { _window.Pause(false); } }

    async Task Run(List<Row> rows, HashSet<string> agreed)
    {
        var stop = _stop = new CancellationTokenSource(); var byItem = rows.ToDictionary(r => r.Item); var log = new List<string> { DateTime.Now.ToString("F", Text.Culture) };
        long total = Math.Max(1, rows.Sum(r => r.Size)), before = 0; _current = null;
        _report = null; _trouble = null; _window.SetWorking(true); foreach (Row r in Rows) r.Freeze(true);
        Update();
        Headline("", "hero.cleaning"); ScanButton.IsEnabled = false; CleanButton.Content = Text.Get("do.cancel"); CleanButton.IsEnabled = true;
        Progress.IsIndeterminate = false; Progress.Value = 0; _window.TaskbarItemInfo ??= new TaskbarItemInfo(); _window.TaskbarItemInfo.ProgressState = TaskbarItemProgressState.Normal;
        void Show(double done, string detail)
        {
            Progress.Value = _window.TaskbarItemInfo.ProgressValue = Math.Min(1, done / total);
            if (!stop.IsCancellationRequested) Status.Text = _current == null ? "" : Text.Format("bar.cleaning", _current.Title);
            Under.Text = detail ?? "";
        }
        CleanReport report = null; string failure = null;
        try
        {
            report = await _window.Engine.Clean(rows.Select(r => r.Item).ToList(), agreed,
                (item, done, of, status) => Dispatcher.BeginInvoke(() => { _current = byItem[item]; Show(before + Math.Min(done, _current.Size), status); }),
                (item, o) => Dispatcher.BeginInvoke(() => { before += byItem[item].Size; byItem[item].Set(o); Show(before, null); }),
                line => { lock (log) log.Add(line); }, stop.Token);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException) { failure = e.Message; log.Add(e.Message); }
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);

        _window.TaskbarItemInfo.ProgressState = TaskbarItemProgressState.None; _window.SetWorking(false); foreach (Row r in Rows) r.Freeze(false);
        _log = log; SaveLog(log); _report = report;
        if (report != null)
        {
            long left = report.Items.Sum(i => i.outcome.InUse + i.outcome.Denied + i.outcome.Special); var lines = new List<string>();
            if (report.Cancelled) lines.Add(Text.Get("result.cancelled"));
            if (report.Declined) lines.Add(Text.Get("result.declined"));
            if (left > 0) lines.Add(Text.Count("result.skipped", left));
            if (lines.Count == 0) lines.Add(Text.Get(report.Bytes > 0 || report.Items.Any(i => i.outcome.Files + i.outcome.Commands > 0) ? "row.done" : "result.none"));
            ResultText.Text = string.Join("\n", lines);
        }
        _trouble = failure; Update();
        if (report is { Cancelled: false } && Settings.After.Trim().Length > 0) RunAfter();
        CommandManager.InvalidateRequerySuggested();
        // The list shows right away what is left, instead of what was there before.
        Check(Rows.ToList(), Look.Quiet, after: true);
    }

    static void SaveLog(IEnumerable<string> log)
    {
        try { Directory.CreateDirectory(Settings.DataFolder); File.WriteAllLines(Path.Combine(Settings.DataFolder, "last-cleanup.log"), log, new UTF8Encoding(true)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static void RunAfter()
    {
        try { using var p = Process.Start(new ProcessStartInfo(Shell.Tool("cmd.exe"), "/d /s /c \"" + Settings.After + "\"") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Settings.AppFolder }); }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { }
    }
}
