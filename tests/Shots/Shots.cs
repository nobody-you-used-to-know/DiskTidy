using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DiskTidy.Core;
using DiskTidy.Ui;
using Text = DiskTidy.Core.Text;

namespace DiskTidy.Shots;

internal static partial class Shots
{
    static string _out;

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "/helper") return Helper.Run(args[1]);
        _out = Path.GetFullPath(args[0]); Directory.CreateDirectory(_out); string theme = args[1], language = args[2]; string temp = Path.Combine(_out, "settings-" + theme + language + (args.Contains("/check") ? System.Diagnostics.Process.GetCurrentProcess().Id.ToString() : "")); Directory.CreateDirectory(temp);
        Settings.Load(temp); Settings.Theme = theme; Settings.Language = language; Text.Use(language);
        Directory.CreateDirectory(Settings.ScriptFolder);
        foreach (var (file, text) in Samples) File.WriteAllText(Path.Combine(Settings.ScriptFolder, file), text);
        if (args.Contains("/system32only")) Native.SystemDllsOnly();           // as the helper does before it shows its question
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown }; Theme.Apply(app.Resources);
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/DiskTidy;component/Ui/Styles.xaml") });
        if (args.Contains("/real")) return Checks.Real(args.Contains("/system"));
        var w = new MainWindow(new Engine(), start: false); string tag = theme + "-" + language;
        CleanPage page = (CleanPage)Field(w, "Page").As<ContentControl>().Content;

        if (args.Contains("/check")) { Fake(page, false); return Checks.Run(w, page); }
        if (args.Contains("/start"))
        {
            // Time from starting the program to a finished window, off to the side of the screen.
            w.ShowActivated = false; w.ShowInTaskbar = false; w.WindowStartupLocation = WindowStartupLocation.Manual; w.Left = -8000; w.ContentRendered += (_, _) =>
            {
                var me = System.Diagnostics.Process.GetCurrentProcess(); Console.WriteLine($"{(DateTime.Now - me.StartTime).TotalMilliseconds:0} ms, {me.WorkingSet64 / 1048576} MB working set, {me.PrivateMemorySize64 / 1048576} MB private"); w.Close(); app.Shutdown();
            };
            Fake(page, false); app.Run(w); return 0;
        }
        if (args.Contains("/window")) { Fake(page, false); return OnScreen(w, "window-" + tag); }
        Fake(page, scanning: true); Save(w, "clean-scanning-" + tag);
        Fake(page, false); Save(w, "clean-" + tag);
        foreach (Row r in Rows(page)) if (r.Item.Id is "temp" or "apps" or "shader") r.Open = true;
        Save(w, "clean-open-" + tag, 1080, 1500);
        w.Page.Content = null; w.Page.Content = page; Save(w, "clean-narrow-" + tag, 760, 620);
        foreach (Row r in Rows(page)) r.Open = false; SystemFiles(w, page, true); Save(w, "clean-system-" + tag, 1080, 1900); SystemFiles(w, page, false); Fake(page, false);

        w.Page.Content = new ScriptsPage(w); Save(w, "scripts-" + tag);
        var space = new SpacePage(w); space.Show(13_700_000_000, false); w.Page.Content = space; Save(w, "space-" + tag);
        w.Page.Content = new SettingsPage(w); Save(w, "settings-" + tag);
        w.Page.Content = page; Working(w, page, true); Save(w, "clean-working-" + tag); Fake(page, false); Working(w, page, false); Save(w, "clean-result-" + tag); Fake(page, false);
        var approve = new ApproveWindow(Directory.GetFiles(Settings.ScriptFolder, "*.csc").Select(CleanScript.Load).Where(s => s.NeedsAdmin).ToList()); Save(approve, "approve-" + tag, 640, 420);
        var body = new StackPanel(); body.Children.Add(MainWindow.Line(Text.Get("open.text"))); foreach (string n in new[] { "Brave", "Discord" }) body.Children.Add(MainWindow.Line("•  " + n, top: 8));
        _ = w.Ask(Text.Get("open.title"), body, Text.Get("open.close"), Text.Get("open.skip"), Text.Get("do.cancel")); Save(w, "ask-" + tag);
        return 0;
    }

    /// <summary>Example scripts, written for these pictures.</summary>
    static readonly (string file, string text)[] Samples =
    {
        ("Notes app backups.csc", "[Info]\nTitle=Notes app backups\nDescription=Old automatic backups of an imaginary notes app.\n[Files]\nFile1=DeleteFile|%AppData%\\NotesApp\\backup\\*.bak|RECURSE\nFile2=DeleteDir|%LocalAppData%\\NotesApp\\Cache\n"),
        ("Printer spool reset.csc", "[Info]\nTitle=Printer spool reset\nDescription=Stops the print service, empties its folder and starts it again.\nWarning=Removes every waiting print job.\n[Files]\nTask1=Exec|net stop spooler\nFile1=DeleteFile|%WinDir%\\System32\\spool\\PRINTERS\\*.*\nTask2=Exec|net start spooler\n"),
        ("Too much.csc", "[Info]\nTitle=A script that wants too much\nDescription=Asks for folders that Windows needs.\n[Files]\nFile1=DeleteDir|%WinDir%\\WinSxS\nFile2=DeleteFile|%UserProfile%\\*.*|RECURSE\nFile3=DeleteFile|%LocalAppData%\\OldTool\\logs\\*.log\n"),
    };

    /// <summary>With system files, as if the permission had been given: an old update that is stuck, one that has to stay, and a plug-in that reports an error.</summary>
    static void SystemFiles(MainWindow w, CleanPage page, bool on)
    {
        typeof(Engine).GetField("_system", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(w.Engine, on ? System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(HelperLink)) : null);
        if (!on) return;
        var old = new UpdateList(); old.Old.Add(new OldUpdate { Package = "Package_for_DotNetRollup_481~", Kb = "KB5000001", Newer = "KB5000002", Permanent = true, Replaced = true }); old.Old.Add(new OldUpdate { Package = "Package_for_RollupFix~", Kb = "KB5000003", Newer = "KB5000004", Base = true, Replaced = true });
        foreach (Row r in Rows(page).Where(r => r.Item.Admin && r.Item is not ScriptItem))
            r.Set(r.Item.Id switch { "win:Update Cleanup" => Updates.Explain(2 * Updates.Flat, old, new string[0]), "systemp" => new ScanOutcome { State = ScanState.Ready, Size = 96L << 20, Files = 41, Kept = 3L << 30 }, "syslogs" => new ScanOutcome { State = ScanState.Ready, Size = 312L << 20, Files = 220 }, "win:BranchCache" => new ScanOutcome { State = ScanState.Failed }, _ => new ScanOutcome() });
        Rows(page).First(r => r.Item.Id == "win:Update Cleanup").Open = true; page.GetType().GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(page, null);
    }

    /// <summary>The page while it cleans, or right after.</summary>
    static void Working(MainWindow w, CleanPage page, bool on)
    {
        void Update() => page.GetType().GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(page, null);
        foreach (Row r in Rows(page)) r.Open = false;
        var picked = Rows(page).Where(r => r.On && r.Ready).ToList();
        foreach (Row r in picked.Take(on ? 3 : picked.Count))
            r.Set(new CleanOutcome { Files = 5, Bytes = r.Item.Id == "browser:brave" ? 0 : r.Size, InUse = r.Item.Id == "temp" ? 12 : r.Item.Id == "browser:brave" ? 1 : 0, Problem = r.Item.Id == "browser:brave" ? "problem.running" : null });
        w.SetWorking(on); foreach (Row r in Rows(page)) r.Freeze(on);
        if (on)
        {
            Update(); object F(string n) => Field(page, n);
            page.GetType().GetMethod("Headline", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(page, new object[] { "", "hero.cleaning" }); ((ProgressBar)F("Progress")).Value = 0.43;
            ((TextBlock)F("Status")).Text = Text.Format("bar.cleaning", "Google Chrome"); ((TextBlock)F("Under")).Text = @"C:\Users\You\AppData\Local\Google\Chrome\User Data\Default\Cache"; ((Button)F("CleanButton")).Content = Text.Get("do.cancel"); ((Button)F("ScanButton")).IsEnabled = false;
            return;
        }
        // Then everything is checked again: Chrome has saved something new already, and a program holds on to temporary files.
        foreach (Row r in picked) r.Set(r.Item.Id == "browser:brave" ? r.Scan : r.Item.Id is "temp" or "browser:chrome" ? new ScanOutcome { State = ScanState.Ready, Size = 9L << 20, Files = 12 } : new ScanOutcome(), after: true);
        var report = new CleanReport { Bytes = 4_420_000_000, FreeBefore = 80_000_000_000, FreeAfter = 84_150_000_000 };
        page.GetType().GetField("_report", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(page, report); ((TextBlock)Field(page, "ResultText")).Text = Text.Count("result.skipped", 13);
        Update();
        page.GetType().GetField("_report", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(page, null);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Box box);
    struct Box { public int Left, Top, Right, Bottom; }

    /// <summary>Opens the real window for two seconds, without taking the keyboard, and photographs only its own area: title bar and material can't be drawn off screen.</summary>
    static int OnScreen(MainWindow w, string name)
    {
        w.ShowActivated = false; w.Topmost = true; w.Show();
        var until = DateTime.Now.AddSeconds(2); var frame = new DispatcherFrame();
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) }; t.Tick += (_, _) => { if (DateTime.Now > until) frame.Continue = false; }; t.Start(); Dispatcher.PushFrame(frame);
        GetWindowRect(new System.Windows.Interop.WindowInteropHelper(w).Handle, out Box b);
        // The outer 8 pixels are an invisible frame through which the desktop shows.
        int x = b.Left + 8, y = b.Top + 1, width = b.Right - b.Left - 16, height = b.Bottom - b.Top - 9;
        using (var picture = new System.Drawing.Bitmap(width, height)) { using (var g = System.Drawing.Graphics.FromImage(picture)) g.CopyFromScreen(x, y, 0, 0, picture.Size); picture.Save(Path.Combine(_out, name + ".png")); }
        w.Close();
        return 0;
    }

    internal static object Field(object o, string name) => o.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(o);
    internal static T As<T>(this object o) => (T)o;
    internal static IEnumerable<Row> Rows(CleanPage p) => ((List<RowGroup>)Field(p, "_groups")).SelectMany(g => g.Rows);

    /// <summary>Invented results, so pictures don't show anything about the PC they were made on.</summary>
    static void Fake(CleanPage page, bool scanning)
    {
        var sizes = new Dictionary<string, (long mb, string[] places, string open)>
        {
            ["temp"] = (812, new[] { @"C:\Users\You\AppData\Local\Temp\installer-7f31", @"C:\Users\You\AppData\Local\Temp\update.msi", @"C:\Users\You\AppData\Local\Temp\render-cache" }, null), ["crash"] = (146, new[] { @"C:\Users\You\AppData\Local\CrashDumps" }, null), ["store"] = (64, new string[0], null), ["bin"] = (2210, new string[0], null),
            ["win:Thumbnail Cache"] = (88, new string[0], null), ["win:D3D Shader Cache"] = (310, new string[0], null), ["win:Internet Cache Files"] = (35, new string[0], null), ["browser:edge"] = (642, new string[0], null), ["browser:chrome"] = (739, new string[0], null), ["browser:brave"] = (1040, new string[0], "Brave"), ["browser:helium"] = (0, null, null),
            ["apps"] = (1804, new[] { "Steam", "discord", "Spotify", "MSTeams" }, "discord"), ["shader"] = (1640, new[] { @"C:\Users\You\AppData\Local\NVIDIA\DXCache" }, null), ["dev"] = (1105, new[] { @"C:\Users\You\AppData\Local\npm-cache\_cacache" }, null), ["downloads"] = (5300, new[] { @"C:\Users\You\Downloads\old-installer.exe" }, null),
        };
        int i = 0;
        foreach (Row r in Rows(page))
        {
            r.Look(true); if (scanning && ++i % 3 == 0) continue;
            var o = new ScanOutcome { State = r.Item.Admin && r.Item is not ScriptItem ? ScanState.Locked : ScanState.Nothing };
            if (sizes.TryGetValue(r.Item.Id, out var s) && s.mb > 0)
            {
                o.State = ScanState.Ready; o.Size = s.mb << 20; o.Files = s.mb; if (s.open != null) o.Open.Add(s.open); if (r.Item.Id == "temp") o.Kept = 1_900_000_000;
                double part = 0.55; long left = o.Size; foreach (string p in s.places) { long x = p == s.places.Last() ? left : (long)(left * part); left -= x; o.Places.Add(new Place { Path = p, Size = x, Files = Math.Max(1, x >> 21) }); }
            }
            else if (r.Item.Id is "dns" or "clipboard" or "run") { o.State = ScanState.Ready; o.Files = 1; }
            r.Set(o);
        }
        FieldInfo look = page.GetType().GetField("_look", BindingFlags.NonPublic | BindingFlags.Instance); look.SetValue(page, Enum.Parse(look.FieldType, scanning ? "Shown" : "None"));
        page.GetType().GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(page, null);
    }

    internal static void Save(Window w, string name, int width = 1080, int height = 780)
    {
        var root = (FrameworkElement)w.Content; w.Content = null;
        var host = new Border { Width = width, Height = height, Child = root, Resources = w.Resources, UseLayoutRounding = true };
        host.SetResourceReference(Border.BackgroundProperty, "Window"); host.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Text"); host.SetResourceReference(System.Windows.Documents.TextElement.FontFamilyProperty, "Font"); System.Windows.Documents.TextElement.SetFontSize(host, 14);
        host.Measure(new System.Windows.Size(width, height)); host.Arrange(new Rect(0, 0, width, height)); host.UpdateLayout();
        for (int i = 0; i < 3; i++) Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle); host.UpdateLayout();
        var b = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); b.Render(host);
        var e = new PngBitmapEncoder(); e.Frames.Add(BitmapFrame.Create(b)); using (var f = File.Create(Path.Combine(_out, name + ".png"))) e.Save(f);
        host.Child = null; w.Content = root;
    }
}
