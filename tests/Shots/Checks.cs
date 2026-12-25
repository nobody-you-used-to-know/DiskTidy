using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DiskTidy.Core;
using DiskTidy.Ui;
using Text = DiskTidy.Core.Text;
using Size = DiskTidy.Core.Size;

namespace DiskTidy.Shots;

/// <summary>Presses the buttons of the window with made-up results. Scans nothing and cleans nothing.</summary>
internal static class Checks
{
    static int _failed;

    static void That(bool ok, string what) { Console.WriteLine((ok ? "  ok    " : "  FAIL  ") + what); if (!ok) _failed++; }
    static void Pump() { for (int i = 0; i < 4; i++) Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle); }

    static IEnumerable<T> All<T>(DependencyObject o) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) { DependencyObject c = VisualTreeHelper.GetChild(o, i); if (c is T t) yield return t; foreach (T x in All<T>(c)) yield return x; }
    }

    /// <summary>Presses a button the way a screen reader does, so this also proves that it can.</summary>
    static void Press(DependencyObject root, string label)
    {
        Button b = All<Button>(root).First(x => x.IsVisible && (x.Content as string)?.StartsWith(label) == true);
        ((IInvokeProvider)new ButtonAutomationPeer(b).GetPattern(PatternInterface.Invoke)).Invoke(); Pump();
    }

    public static int Run(MainWindow w, CleanPage page)
    {
        // As in the running program, where everything after an "await" comes back to the window's own thread.
        System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        w.ShowActivated = false; w.ShowInTaskbar = false; w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = -8000; w.Show(); Pump();
        T F<T>(string n) => (T)Shots.Field(page, n);
        Row R(string id) => Shots.Rows(page).First(r => r.Item.Id == id);
        string Headline() => ((System.Windows.Documents.Run)Shots.Field(page, "Number")).Text;
        long Sum() => Shots.Rows(page).Where(r => r.On).Sum(r => r.Size);

        // --- ticks and presets
        var preset = F<ComboBox>("Preset"); string Preset() => (string)((ComboBoxItem)preset.SelectedItem).Tag;
        That(Preset() == "recommended" && Headline() == Size.Text(Sum()), "starts with the recommended selection and its size");
        long before = Sum(); preset.SelectedItem = preset.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == "thorough"); Pump();
        That(Sum() > before && Headline() == Size.Text(Sum()) && R("shader").On && !R("bin").On, "'Thorough' adds caches, but neither the Recycle Bin nor your own files");
        That(!R("downloads").On && !R("prefetch").On && !R("dns").On, "things that must be ticked by hand stay unticked");
        R("bin").On = true; Pump(); That(Preset() == "custom" && Settings.Selection.Contains("bin"), "ticking something by hand makes it a selection of its own, and that is saved");
        preset.SelectedItem = preset.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == "none"); Pump(); That(Sum() == 0 && !F<Button>("CleanButton").IsEnabled, "nothing ticked: 'Clean up' can't be pressed");
        preset.SelectedItem = preset.Items.Cast<ComboBoxItem>().First(i => (string)i.Tag == "recommended"); Pump(); That(Settings.Selection == null, "'Recommended' follows later versions instead of a fixed list");

        // --- rows
        int visible = Shots.Rows(page).Count(r => r.Visible); Press(page, (string)F<Button>("EmptyButton").Content); That(Shots.Rows(page).Count(r => r.Visible) > visible, "items without a find can be shown");
        Press(page, Text.Get("empty.hide")); That(Shots.Rows(page).Count(r => r.Visible) == visible, "and hidden again");
        That(Shots.Rows(page).Where(r => r.Item.Admin && r.Item is not ScriptItem).All(r => !r.Visible), "system files stay hidden until they are unlocked");
        That(All<CheckBox>(page).Where(c => c.IsVisible).All(c => !string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(c))), "every tick box has a spoken name");

        // --- questions
        Task<int> q = w.Ask("?", "text", "a", "b", "c"); Pump(); Press(w, "b"); That(q.IsCompleted && q.Result == 1, "a question returns the pressed button");
        void Escape() => w.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(w), 0, System.Windows.Input.Key.Escape) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
        q = w.Ask("?", "text", "a", "b", "c"); Escape(); Pump(); That(q.Status == TaskStatus.RanToCompletion && q.Result == 2, "an answer that comes faster than the question can settle isn't lost");
        q = w.Ask("?", "text", "a", "b", "c"); Task<int> second = w.Ask("?", "text", "a", "b"), third = w.Ask("?", "text", "a"); Pump(); Escape(); Pump(); Escape(); Pump(); Escape(); Pump();
        That(new[] { q, second, third }.All(t => t.Status == TaskStatus.RanToCompletion) && q.Result == 2 && second.Result == 1 && third.Result == 0, "questions that come up together are asked one after another");
        q = w.Ask("?", "text", "a", "b", "c"); Pump(); Escape(); Pump();
        That(q.IsCompleted && q.Result == 2, "Escape means the last button, which never deletes anything");
        w.SetWorking(true); w.Close(); Pump(); That(w.IsVisible && All<Button>(w).Any(b => b.IsVisible && (b.Content as string) == Text.Get("stop.no")), "closing in the middle of a cleanup asks first");
        Press(w, Text.Get("stop.no")); That(w.IsVisible, "'Keep going' keeps the window"); w.SetWorking(false);

        // --- other pages
        foreach (string name in new[] { "NavSpace", "NavScripts", "NavSettings", "NavClean" }) { ((RadioButton)Shots.Field(w, name)).IsChecked = true; Pump(); }
        That(w.Page.Content == page, "all pages open and the first one comes back with its results");
        ((RadioButton)Shots.Field(w, "NavScripts")).IsChecked = true; Pump();
        CheckBox first = All<CheckBox>(w.Page).First(); ((IToggleProvider)new CheckBoxAutomationPeer(first).GetPattern(PatternInterface.Toggle)).Toggle(); Pump();
        That(Shots.Rows(page).Any(r => r.Item is ScriptItem && r.On), "a script ticked on its page is ticked on the first page");
        string mine = Settings.Language, other = mine == "de" ? "en" : "de"; Text.Use(other); w.Rebuild(); Pump(); page = (CleanPage)Shots.Field(w, "_clean");
        That((string)((RadioButton)Shots.Field(w, "NavClean")).Content == (other == "de" ? "Aufräumen" : "Clean up") && Headline() != "" && R("temp").Scan != null, "switching the language keeps the results"); Text.Use(mine); w.Rebuild(); Pump(); page = (CleanPage)Shots.Field(w, "_clean");

        // --- taking over an old Cleanmgr+, from an imitation of its folder
        Import(w);
        w.Close(); Pump();
        Places();

        Flow();
        Current();
        Slow();
        Console.WriteLine(_failed == 0 ? "all passed" : _failed + " failed");
        return _failed;
    }

    /// <summary>An item that only pretends: it finds a size and "cleans" by counting up. No file is touched.</summary>
    sealed class Pretend : CleanItem
    {
        public long Mb, KeptMb, LeavesMb; public int Steps = 5, LookMs = 30; public bool Breaks; public string Opens; public int Cleaned, Looked;
        public override IEnumerable<string> LockFiles() { if (Id == "one") System.Threading.Thread.Sleep(300); yield break; }   // looking for open apps can take a moment
        public override string Title => Id; public override string About => "Pretends to be cleaned."; public override string Caution => Confirm ? "Can't be undone." : null;
        public override async Task<ScanOutcome> Scan(ScanContext c)
        {
            await Task.Delay(LookMs, c.Token); Looked++;
            var o = new ScanOutcome { State = Mb > 0 ? ScanState.Ready : ScanState.Nothing, Size = Mb << 20, Files = Mb, Kept = KeptMb << 20 }; if (Opens != null) o.Open.Add(Opens);
            return o;
        }
        public override CleanOutcome Clean(CleanContext c)
        {
            Cleaned++; if (Breaks) throw new IOException("Broken on purpose"); if (Opens != null) return new CleanOutcome { InUse = 1, Problem = "problem.running" };
            int i = 0; long had = Mb;
            for (; i < Steps && !c.Token.IsCancellationRequested; i++) { System.Threading.Thread.Sleep(15); c.Progress?.Invoke((had << 20) * i / Steps, had << 20, "step " + i); }
            c.Log?.Invoke("pretended " + Id); if (i == Steps) Mb = LeavesMb;
            return new CleanOutcome { Files = had * i / Steps, Bytes = ((had << 20) - (Mb << 20)) * i / Steps, InUse = Id == "one" ? 2 : 0 };
        }
    }

    /// <summary>Where the engine may delete. Only compares paths, no file is touched.</summary>
    static void Places()
    {
        string win = Where.Windows, documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments); Verdict On(string p) => Guard.Check(p, null, true, out _);
        That(new[] { @"\Logs", @"\Logs\CBS", @"\System32\LogFiles", @"\System32\LogFiles\Scm", @"\System32\LogFiles\SAM", @"\LiveKernelReports", @"\Debug" }.All(p => On(win + p) == Verdict.Allowed && Guard.FoldersStay(win + p)), "Windows' log folders: files may go, folders stay");
        That(new[] { @"\Temp", @"\SystemTemp", @"\SoftwareDistribution\Download", @"\Installer\$PatchCache$\Managed" }.All(p => On(win + p) == Verdict.Allowed && !Guard.FoldersStay(win + p)), "Windows' temporary folders: everything may go");
        That(new[] { win, win + @"\System32", win + @"\WinSxS", win + @"\Installer", win + @"\Logs\MeasuredBoot", @"C:\inetpub", Where.Profile, Where.Local }.All(p => On(p) == Verdict.Refused), "off limits stays off limits"); That(Guard.Stays(win + @"\Logs").Contains("MeasuredBoot"), "boot records stay when the log folder is cleaned");
        That(On(Path.Combine(Where.Roaming, @"SomeApp\Reports")) == Verdict.Ask, "an app's 'Reports' folder asks first");
        // An item that the rules stop would show a size and then clean nothing.
        var stopped = Catalog.Build(false).OfType<FolderItem>().SelectMany(i => i.Spots(7).Where(s => s.Folder != null && Guard.Check(s.Folder, s.Pattern, s.Recurse, out _) != Verdict.Allowed).Select(s => i.Id + ": " + Path.Combine(s.Folder, s.Pattern.Text))).ToList();
        That(stopped.Count == 0, "every place of a built-in item may be cleaned without another question" + string.Concat(stopped.Select(s => "\n          " + s)));
        That(new[] { "GPUCache", "Code Cache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "GrShaderCache", "GraphiteDawnCache", @"Cache\Cache_Data", "cache2", "startupCache", "thumbnails", "jumpListCache", "shader-cache", "OfflineCache" }.All(n => On(Path.Combine(Where.Local, @"Vendor\App\User Data\Default", n)) == Verdict.Allowed), "and so may every kind of web cache");
        bool Leads(string p, bool agreed = false) => Guard.MayLeadTo(p, Wildcard.All, true, agreed);
        That(Leads(@"D:\Temp") && !Leads(documents) && !Leads(documents + @"\x") && !Leads(Where.Downloads) && !Leads(Where.Profile) && Leads(documents + @"\x", true) && !Leads(win + @"\System32", true), "a junk folder that is a link never leads into your own files");
        string me = Path.GetDirectoryName(Rights.Program); That(Guard.Stays(me).Contains(Path.GetFileName(Rights.Program)) && Guard.Stays(me).Contains("DiskTidy.ini") && Guard.Stays(Path.GetDirectoryName(me)).SetEquals(new[] { Path.GetFileName(me) }), "the program leaves itself alone wherever it was started from");
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), temp = Path.Combine(Where.Local, "Temp");
        That(new[] { desktop, documents, Where.Downloads, @"E:\", temp + @"\1a2b_DiskTidy-1.0.0.zip\DiskTidy", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\DiskTidy" }.All(Settings.Unsuited), "dropped onto the desktop, into Downloads or straight onto a stick, it leaves no files next to itself");
        That(!new[] { desktop + @"\DiskTidy", documents + @"\Tools\DiskTidy", @"E:\DiskTidy", @"D:\Tools", @"\\server\share\DiskTidy" }.Any(Settings.Unsuited), "in a folder of its own, its settings travel with it");
        string pipe = "disktidy-check-" + Guid.NewGuid().ToString("N"); using var server = new System.IO.Pipes.NamedPipeServerStream(pipe, System.IO.Pipes.PipeDirection.InOut); using var client = new System.IO.Pipes.NamedPipeClientStream(".", pipe, System.IO.Pipes.PipeDirection.InOut); client.Connect(5000);
        That(Rights.ServedByUs(client), "the helper recognizes its own program");
    }

    static bool Wait(Func<bool> until, int ms = 8000)
    {
        var end = DateTime.Now.AddMilliseconds(ms); var frame = new DispatcherFrame(); var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        t.Tick += (_, _) => { if (until() || DateTime.Now > end) { t.Stop(); frame.Continue = false; } }; t.Start(); Dispatcher.PushFrame(frame); Pump();
        return until();
    }

    /// <summary>The whole way from checking to the result, with items that only pretend.</summary>
    static void Flow()
    {
        Settings.Selection = null; string after = Path.Combine(Settings.DataFolder, "after.txt"); Settings.After = "echo finished>\"" + after + "\"";
        Pretend one = new() { Id = "one", Group = "windows", Mb = 300 }, broken = new() { Id = "broken", Group = "windows", Mb = 50, Breaks = true }, ask = new() { Id = "ask", Group = "apps", Mb = 100, Confirm = true }, none = new() { Id = "none", Group = "apps", KeptMb = 3 }, waits = new() { Id = "waits", Group = "windows", KeptMb = 10_000 }, byHand = new() { Id = "by hand", Group = "personal", Mb = 900, Level = Level.ByHand }, slow = new() { Id = "slow", Group = "privacy", Mb = 200, Steps = 100000, Level = Level.ByHand };
        var w = new MainWindow(new Engine(new List<CleanItem> { one, broken, ask, none, waits, byHand, slow })) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -8000 };
        w.Show(); var page = (CleanPage)Shots.Field(w, "_clean"); Row R(string id) => Shots.Rows(page).First(r => r.Item.Id == id);
        string Number() => ((System.Windows.Documents.Run)Shots.Field(page, "Number")).Text; string Result() => ((TextBlock)Shots.Field(page, "ResultText")).Text; bool Scanning() => Busy(page);
        That(Wait(() => !Scanning() && R("one").Scan != null) && Number() == Size.Text(450L << 20), "the window checks by itself and adds up the ticked items: " + Number());
        That(!R("none").Visible && R("by hand").Visible && !R("by hand").On, "an empty item is hidden, a risky one is shown unticked");
        That(R("waits").Visible && !R("waits").CanCheck && R("waits").Note?.Contains(Size.Text(10_000L << 20)) == true, "a full Temp folder in which everything is recent is shown and explained: " + R("waits").Note);

        Press(page, Text.Get("do.clean")); bool paused = w.Paused; Press(page, Text.Get("do.scan")); Press(page, Text.Get("do.clean")); That(paused && !Scanning() && R("one").Scan != null, "while it looks for open apps, a second click does nothing");
        That(Wait(() => All<Button>(w).Any(b => b.IsVisible && (b.Content as string) == Text.Get("sure.yes"))) && !w.Paused && one.Cleaned == 0, "what can't be undone asks before anything starts");
        Press(w, Text.Get("sure.no")); That(Wait(() => R("one").Result != null && !w.Working), "cleaning runs to the end");
        That(one.Cleaned == 1 && broken.Cleaned == 1 && ask.Cleaned == 0 && byHand.Cleaned == 0, "only what was ticked and agreed to was cleaned");
        That(R("broken").Result.Problem == "Broken on purpose" && Number() == Size.Text(300L << 20), "an error in one item stops nothing else: " + Number() + " freed");
        That(Result() == Text.Count("result.skipped", 2), "what stayed is reported: " + Result());
        That(File.Exists(Path.Combine(Settings.DataFolder, "last-cleanup.log")) && File.ReadAllText(Path.Combine(Settings.DataFolder, "last-cleanup.log")).Contains("pretended one"), "the log is saved");
        That(Wait(() => File.Exists(after)), "the command for afterwards ran"); Settings.After = "";
        That(!R("one").CanCheck && !((Button)Shots.Field(page, "CleanButton")).IsEnabled == !Shots.Rows(page).Any(r => r.On && r.Ready), "cleaned items can't be cleaned twice without a new check");

        Press(page, Text.Get("do.scan")); Wait(() => !Scanning()); foreach (Row r in Shots.Rows(page)) r.On = r.Item == ask; Pump();
        Press(page, Text.Get("do.clean")); Wait(() => All<Button>(w).Any(b => b.IsVisible && (b.Content as string) == Text.Get("sure.yes"))); Press(w, Text.Get("sure.yes")); Wait(() => R("ask").Result != null && !w.Working); That(ask.Cleaned == 1, "after a yes it is cleaned");

        Press(page, Text.Get("do.scan")); Wait(() => !Scanning()); foreach (Row r in Shots.Rows(page)) r.On = r.Item == slow; Pump();
        Press(page, Text.Get("do.clean")); Wait(() => slow.Cleaned == 1, 3000); That(w.Working && !((RadioButton)Shots.Field(w, "NavSettings")).IsEnabled, "while it works, the other pages are locked");
        Press(page, Text.Get("do.cancel")); That(Wait(() => !w.Working, 3000) && Result().StartsWith(Text.Get("result.cancelled")), "Cancel stops at once: " + Result());

        none.LookMs = 3000; Press(page, Text.Get("do.scan")); Wait(() => false, 750); Press(page, Text.Get("do.cancel")); Wait(() => !Scanning()); none.LookMs = 30;
        That(((System.Windows.Documents.Run)Shots.Field(page, "Caption")).Text != Text.Get("hero.clean"), "a check that was stopped never claims that all is clean");

        one.Mb = 300; Press(page, Text.Get("do.scan")); Wait(() => !Scanning()); foreach (Row r in Shots.Rows(page)) r.On = r.Item == one; Pump(); int times = one.Cleaned;
        Press(page, Text.Get("do.clean")); paused = w.Paused; w.Close(); Wait(() => one.Cleaned > times, 800);
        That(paused && !w.IsVisible && one.Cleaned == times, "closing the window right after 'Clean up' cleans nothing");
    }

    static bool Busy(CleanPage p) => Shots.Field(p, "_look").ToString() != "None";
    static void Click(Button b) { ((IInvokeProvider)new ButtonAutomationPeer(b).GetPattern(PatternInterface.Invoke)).Invoke(); Pump(); }

    /// <summary>The list has to show what is true now, without anybody pressing "Check again" over and over.</summary>
    static void Current()
    {
        Settings.Selection = null;
        Pretend big = new() { Id = "big", Group = "windows", Mb = 300, LeavesMb = 40 }, one = new() { Id = "one", Group = "windows", Mb = 20, LeavesMb = 10 }, browser = new() { Id = "browser", Group = "browsers", Mb = 200, Opens = "Brave" }, other = new() { Id = "other", Group = "apps", Mb = 100 }, slow = new() { Id = "slow", Group = "apps", Mb = 60 }, system = new() { Id = "system", Group = "system", Mb = 500, Admin = true };
        var w = new MainWindow(new Engine(new List<CleanItem> { big, one, browser, other, slow, system })) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -8000 };
        w.Show(); var page = (CleanPage)Shots.Field(w, "_clean"); Row R(string id) => Shots.Rows(page).First(r => r.Item.Id == id); var scan = (Button)Shots.Field(page, "ScanButton");
        string Number() => ((System.Windows.Documents.Run)Shots.Field(page, "Number")).Text; string Mb(long n) => Size.Text(n << 20); bool Idle(int ms = 5000) => Wait(() => !Busy(page), ms);
        void ComesBack() => typeof(Window).GetMethod("OnActivated", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(w, new object[] { EventArgs.Empty });
        void Later() => page.GetType().GetField("_checked", BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(page, DateTime.UtcNow.AddHours(-1));
        void Go(string to) { ((RadioButton)Shots.Field(w, to)).IsChecked = true; Pump(); }
        void Only(params Pretend[] items) { foreach (Row r in Shots.Rows(page)) r.On = items.Contains(r.Item); Pump(); }
        Wait(() => !Busy(page) && R("big").Scan != null);

        // --- "Check again"
        slow.LookMs = 1200; int looked = slow.Looked; Click(scan); That(Number() == Mb(680) && R("slow").Amount == Mb(60), "while it checks again, the numbers stay where they are: " + Number() + ", " + R("slow").Amount);
        Click(scan); Idle(); That(slow.Looked == looked + 1, "a double click on 'Check again' doesn't stop the check it has just started");
        looked = slow.Looked; Click(scan); Wait(() => false, 750); Click(scan); bool stopped = Idle(400); That(stopped && slow.Looked == looked && R("slow").Size == 60L << 20 && Number() == Mb(680), "stopping a check later keeps what was known: " + R("slow").Amount);
        slow.LookMs = 30; Click(scan); Idle();

        // --- coming back to the window
        string before = R("browser").Note; browser.Opens = null; Wait(() => false, 100); ComesBack(); That(before == Text.Format("row.open", "Brave") && Wait(() => R("browser").Note == null, 2000), "an app that was closed meanwhile isn't called open any more");
        other.Mb = 700; ComesBack(); Wait(() => false, 300); Idle(); That(R("other").Size == 100L << 20, "coming back right away doesn't check everything again");
        Later(); ComesBack(); That(Wait(() => R("other").Size == 700L << 20, 2000) && Number() == Mb(1280), "coming back later shows what is there now: " + Number());

        // --- after cleaning
        Only(big, one); other.Mb = 800; Press(page, Text.Get("do.clean")); Wait(() => R("big").Result != null && !w.Working); Idle();
        That(R("big").Ready && R("big").Size == 40L << 20 && Number() == Mb(270), "after cleaning, what is left can be cleaned right away, and what was freed stays on show: " + R("big").Amount + ", " + R("big").Note);
        That(R("other").Size == 800L << 20, "the rest of the list is up to date as well"); That(!R("one").Ready && R("one").Amount == Text.Format("row.freed", Mb(10)) && R("one").Note?.Contains(Mb(10)) == true, "what was in use a moment ago isn't offered again at once: " + R("one").Note);
        Idle(); Later(); ComesBack(); That(Wait(() => R("one").Ready, 2000), "but it is later, when it may be free");

        // --- a check that runs by itself
        slow.LookMs = 1500; Later(); ComesBack(); bool background = Busy(page) && (string)scan.Content == Text.Get("do.scan"); Only(other); int times = other.Cleaned; Press(page, Text.Get("do.clean")); That(background && Wait(() => other.Cleaned == times + 1, 1000), "a check in the background never stands in the way of cleaning"); slow.LookMs = 30; Wait(() => !w.Working); Idle();

        // --- things that happen on other pages
        other.Mb = 900; MethodInfo changed = w.GetType().GetMethod("DiskChanged"); changed?.Invoke(w, null); Go("NavSpace"); Go("NavClean"); That(changed != null && Wait(() => R("other").Size == 900L << 20, 2000), "after 'More space' has done something, the first page is checked again"); Idle();
        if (!Rights.Elevated)
        {
            FieldInfo link = typeof(Engine).GetField("_system", BindingFlags.NonPublic | BindingFlags.Instance); bool hidden = !R("system").Visible;
            link.SetValue(w.Engine, System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(HelperLink))); Go("NavSpace"); Go("NavClean");
            That(hidden && Wait(() => R("system").Scan is { State: not ScanState.Locked }, 2000), "administrator rights that were given on another page unlock the list by themselves"); Idle(); link.SetValue(w.Engine, null);
        }
        w.Close();
    }

    /// <summary>Windows Update cleanup takes about ten seconds to check. Nobody should have to guess what the window is waiting for.</summary>
    static void Slow()
    {
        Settings.Selection = null;
        Pretend quick = new() { Id = "quick", Group = "windows", Mb = 100 }, update = new() { Id = "update", Group = "windows", Mb = 190, LookMs = 1500, Slow = true }, dns = new() { Id = "dns", Group = "windows", Mb = 1, LeavesMb = 1, FreesSpace = false }, ask = new() { Id = "ask", Group = "apps", Mb = 5, Confirm = true };
        var w = new MainWindow(new Engine(new List<CleanItem> { quick, update, dns, ask })) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -8000 };
        w.Show(); var page = (CleanPage)Shots.Field(w, "_clean"); Row R(string id) => Shots.Rows(page).First(r => r.Item.Id == id); var clean = (Button)Shots.Field(page, "CleanButton"); string Status() => ((TextBlock)Shots.Field(page, "Status")).Text;
        Wait(() => R("quick").Scan != null && Shots.Rows(page).Count(r => r.Checking) == 1); Wait(() => false, 150); bool waits = !clean.IsEnabled; string shown = R("update").Amount;
        That(R("update").Visible && shown == Text.Get("row.busy") && Status() == Text.Format("bar.last", "update"), "what takes long is on the list from the start, and the window says that it waits for it: " + Status());
        That(waits && Wait(() => clean.IsEnabled, 3000) && R("update").Size == 190L << 20, "'Clean up' waits until every ticked item is known, so none is left out");
        int looked = quick.Looked; Click((Button)Shots.Field(page, "ScanButton")); Wait(() => quick.Looked > looked); That(clean.IsEnabled, "checking again doesn't lock it"); page.ScanAgain(); Wait(() => !Busy(page)); That(quick.Looked == looked + 1, "F5 during a check doesn't start it over"); update.LookMs = 30;

        foreach (Row r in Shots.Rows(page)) r.On = r.Item == dns; Pump(); Press(page, Text.Get("do.clean")); Wait(() => R("dns").Result != null && !w.Working); Wait(() => !Busy(page));
        That(R("dns").Amount == Text.Get("row.done") && !R("dns").CanCheck, "what doesn't free space is done once it is done"); Press(page, Text.Get("do.scan")); Wait(() => !Busy(page)); That(R("dns").CanCheck, "and can be done again after a new check");

        foreach (Row r in Shots.Rows(page)) r.On = r.Item == ask; Pump(); update.LookMs = 400; page.GetType().GetField("_checked", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(page, DateTime.UtcNow.AddHours(-1)); page.Refresh(); looked = update.Looked;
        Press(page, Text.Get("do.clean")); Wait(() => All<Button>(w).Any(b => b.IsVisible && (b.Content as string) == Text.Get("sure.yes"))); bool paused = !Busy(page); Press(w, Text.Get("do.cancel")); That(paused && Wait(() => update.Looked > looked, 2000) && ask.Cleaned == 0, "after a 'no', the check in the background that it interrupted is made up for");
        w.Close(); Pump();

        // Windows' plug-ins can report an error, or hold on to something for good
        var plugin = new Row(new HandlerItem { Id = "win:x", Key = "x" }, () => { }); var broken = new ScanOutcome { State = ScanState.Failed }; plugin.Look(true); plugin.Set(broken); bool mute = plugin.HasNothing;
        plugin.Look(true); plugin.Set(new ScanOutcome { State = ScanState.Ready, Size = 5 << 20 }); plugin.Look(false); plugin.Set(broken); That(mute && !plugin.HasNothing && plugin.Amount == Text.Get("row.failed"), "a plug-in that always fails is no news, but one that had something is");
        var old = new UpdateList(); old.Old.Add(new OldUpdate { Package = "Package_for_KB1~x", Kb = "KB1", Base = true }); var updates = new Row(new HandlerItem { Id = "win:" + Updates.Key, Key = Updates.Key }, () => { });
        updates.Set(Updates.Explain(Updates.Flat, old, new string[0])); That(updates.HasNothing && updates.Note == Text.Format("row.keeps", Size.Text(Updates.Flat)) && updates.Calm && updates.More.Contains(Text.Get("row.keeps.more")), "what Windows never gives away isn't offered, only explained: " + updates.Note);
        old.Restart = true; old.Old[0].Base = false; updates.Set(Updates.Explain(Updates.Flat, old, new string[0])); That(!updates.HasNothing && !updates.CanCheck && updates.Note == Text.Format("row.restart", Size.Text(Updates.Flat)), "a restart that is missing is said on the list: " + updates.Note);
        updates.Set(broken); That(!updates.HasNothing, "an update cleanup that couldn't be checked stays on the list");
        updates.Set(new CleanOutcome { Commands = 1, Problem = "problem.finish" }); updates.Set(Updates.Explain(Updates.Flat, old, new string[0]), after: true);
        That(updates.Amount == Text.Get("row.done") && updates.Note == Text.Get("problem.finish") && !updates.CanCheck, "what only needs a restart now counts as done: " + updates.Amount + ", " + updates.Note);
    }

    /// <summary>This PC's real files, in a window off to the side of the screen. Only looks, never cleans. Shows how long each kind of check takes.</summary>
    public static int Real(bool system)
    {
        System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var engine = new Engine(); if (system) typeof(Engine).GetField("_system", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(engine, HelperLink.Start(false).Result);
        var clock = System.Diagnostics.Stopwatch.StartNew(); var w = new MainWindow(engine) { ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -8000 }; w.Show();
        var page = (CleanPage)Shots.Field(w, "_clean"); void Say(string what) { Wait(() => !Busy(page), 60000); Console.WriteLine($"{what,-34}{clock.ElapsedMilliseconds,7} ms   {((System.Windows.Documents.Run)Shots.Field(page, "Number")).Text}, {Shots.Rows(page).Count(r => r.Visible)} items shown, {Shots.Rows(page).Count(r => r.Scan?.State == ScanState.Failed)} failed"); clock.Restart(); }
        void Later() => page.GetType().GetField("_checked", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(page, DateTime.UtcNow.AddHours(-1));
        Say("first check"); page.Refresh(); Say("back within a minute"); Later(); page.Refresh(); Say("back later"); Later(); page.Refresh(); Say("back later again"); page.Scan(); Say("'Check again'");
        foreach (Row r in Shots.Rows(page).Where(r => r.Visible)) Console.WriteLine($"  {r.Amount,16}  {r.Title}{(r.Note != null ? "  (" + r.Note + ")" : "")}{(r.Item is HandlerItem { Key: Updates.Key } ? string.Concat(r.Places.Select(p => "\n" + new string(' ', 20) + p.Path + "  " + p.Size)) + "\n" + new string(' ', 20) + r.More : "")}");
        w.Close(); Pump(); return 0;
    }

    static readonly string[] Names =
    {
        "Google Chrome Cache", "Google Chrome History", "Microsoft Edge Cache", "Mozilla Firefox Cache", "Opera Cache", "Vivaldi Cache", "Waterfox Cache", "Windows Defender", "Windows Downloads", "Windows Error Reporting", "Windows Event Viewer Logs",
        "Windows Font Cache", "Windows Icon Cache", "Windows Installer Cache", "Windows Logs", "Windows MUICache", "Windows Remote Desktop Cache", "Windows Shadow Copies", "Windows Sidebar Cache", "Windows Update Logs"
    };

    static void Import(MainWindow w)
    {
        string root = Path.Combine(Settings.DataFolder, "old Cleanmgr"), scripts = Path.Combine(root, "scripts"), bin = Path.Combine(root, "bin"); Directory.CreateDirectory(scripts); Directory.CreateDirectory(bin);
        foreach (string n in Names)
        {
            string step = n switch { "Windows Downloads" => @"DeleteFile|%UserProfile%\Downloads\*.*|RECURSE", "Google Chrome History" => @"DeleteFile|%LocalAppData%\Google\Chrome\User Data\Default\History*", "Windows Shadow Copies" => "Exec|vssadmin delete shadows /all", _ => @"DeleteFile|%LocalAppData%\Example\Cache\*.*" };
            File.WriteAllText(Path.Combine(scripts, n + ".csc"), "[Info]\r\nTitle=" + n + "\r\nDescription=Imitation for a test.\r\n[Files]\r\nFile1=" + step + "\r\n");
        }
        void Ini(string s, string win) => File.WriteAllText(Path.Combine(bin, "cleanmgr+.ini"), "[Items]\r\nScripts=" + s + "\r\nWindows=" + win + "\r\n");
        string exe = Path.Combine(root, "Cleanmgr+.exe"), ticked = string.Join(",", Names.Select(_ => "-1"));
        string[] before = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(f => f + File.GetLastWriteTimeUtc(f).Ticks).ToArray();
        List<CleanItem> items = w.Engine.Items;

        Ini(ticked, string.Join(",", Enumerable.Repeat("-1", 26)) + ",0"); before = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(f => f + File.GetLastWriteTimeUtc(f).Ticks).ToArray();
        Importer.Outcome o = Importer.TakeOver(exe, items); HashSet<string> s = Settings.Selection;
        That(o.Copied == 20 && o.Selection, "all 20 scripts are copied and the ticks are read");
        That(o.Risky.OrderBy(x => x).SequenceEqual(new[] { "Google Chrome History", "Windows Downloads", "Windows Shadow Copies" }), "history, downloads and restore points are not ticked: " + string.Join(", ", o.Risky));
        That(!s.Contains("script:Windows Downloads.csc") && !s.Contains("script:Windows Shadow Copies.csc") && !s.Contains("downloads"), "their ticks are really off");
        That(s.Contains("script:Windows Icon Cache.csc") && !s.Contains("script:Google Chrome Cache.csc"), "other scripts keep their tick, browser caches use the built-in item");
        That(s.Contains("temp") && s.Contains("bin") && s.Contains("dns") && s.Contains("win:Update Cleanup"), "ticks of the Windows list are carried over");
        That(Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(f => f + File.GetLastWriteTimeUtc(f).Ticks).SequenceEqual(before), "the old folder is untouched");
        _ = w.Ask(Text.Get("import.title"), ScriptsPage.Report(o), Text.Get("do.close")); Pump(); Shots.Save(w, "import-" + Settings.Language); w.Close(); Pump();

        // one tick each, to prove that every tick lands on the right name
        bool right = true;
        for (int i = 0; i < Names.Length; i++)
        {
            Ini(string.Join(",", Names.Select((_, n) => n == i ? "-1" : "0")), string.Join(",", Enumerable.Repeat("0", 27))); o = Importer.TakeOver(exe, items); s = Settings.Selection;
            right &= o.Risky.Contains(Names[i]) || o.Own.Contains(Names[i]) || s.SetEquals(new[] { "script:" + Names[i] + ".csc" });
        }
        That(right, "each single tick lands on its own script");
        Settings.Selection = null; Ini("-1,-1", "-1"); o = Importer.TakeOver(exe, items); That(!o.Selection && Settings.Selection == null, "a list of unknown length is ignored instead of guessed at");
        That(Importer.TakeOver(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location), "x.exe"), items) == null, "a folder without scripts is recognized");
    }
}
