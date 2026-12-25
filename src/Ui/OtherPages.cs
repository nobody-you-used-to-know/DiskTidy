using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using DiskTidy.Core;
using Microsoft.Win32;
using Text = DiskTidy.Core.Text;

namespace DiskTidy.Ui;

internal sealed class ScriptsPage : CardPage
{
    public ScriptsPage(MainWindow window) : base(window, "nav.scripts", "scripts.intro")
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 14) };
        bar.Children.Add(Command("scripts.add", Add)); bar.Children.Add(Command("scripts.import", Import)); bar.Children.Add(Command("scripts.folder", (_, _) => { try { Directory.CreateDirectory(Settings.ScriptFolder); SpacePage.Open(Settings.ScriptFolder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }));
        List.Children.Add(bar);
        var scripts = window.Engine.Items.OfType<ScriptItem>().ToList();
        if (scripts.Count == 0) { List.Children.Add(Card(new StackPanel { Children = { MainWindow.Line(Text.Get("scripts.none")), MainWindow.Line(Text.Get("scripts.none.about"), true, 2) } })); return; }
        HashSet<string> ticked = Settings.Selection ?? Catalog.Preset(window.Engine.Items, Level.Recommended);
        foreach (ScriptItem s in scripts) List.Children.Add(Show(s, ticked.Contains(s.Id)));
    }

    Border Show(ScriptItem s, bool on)
    {
        CleanScript c = s.Script; int refused = c.Steps.Count(x => x.Deletes && x.Verdict == Verdict.Refused);
        var box = new CheckBox { IsChecked = on, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 16, 0) }; AutomationProperties.SetName(box, s.Title);
        // Not Click: a screen reader changes the tick without clicking.
        void Ticked()
        {
            HashSet<string> t = Settings.Selection ?? Catalog.Preset(Window.Engine.Items, Level.Recommended);
            if (box.IsChecked == true) t.Add(s.Id); else t.Remove(s.Id);
            Settings.Selection = t; Settings.Save(); Window.TicksChanged();
        }
        box.Checked += (_, _) => Ticked(); box.Unchecked += (_, _) => Ticked();
        var marks = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        void Mark(string text) { var b = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 1, 7, 2), Margin = new Thickness(0, 0, 6, 0), Child = MainWindow.Line(text, true) }; b.SetResourceReference(Border.BackgroundProperty, "SubtleHover"); marks.Children.Add(b); }
        Mark(Text.Format("scripts.rules", c.Steps.Count)); if (c.NeedsAdmin) Mark(Text.Get("scripts.admin")); if (c.RunsCommands) Mark(Text.Get("scripts.commands")); if (s.Confirm) Mark(Text.Get("scripts.asks"));
        var text = new StackPanel { Children = { MainWindow.Line(s.Title), MainWindow.Line(s.About, true, 1), marks } };
        if (refused > 0) text.Children.Add(MainWindow.Line(Text.Count("scripts.refused", refused), true, 6));
        Button view = Command("scripts.view", (_, _) => Process.Start(Path.Combine(Where.Windows, "notepad.exe"), "\"" + c.File + "\"")?.Dispose()), remove = Command("scripts.remove", (_, _) => { if (Actions.Recycle(c.File)) { Window.ItemsChanged(); Window.ShowScripts(); } });
        AutomationProperties.SetName(view, Text.Get("scripts.view") + ": " + s.Title); AutomationProperties.SetName(remove, Text.Get("scripts.remove") + ": " + s.Title); remove.Margin = new Thickness(0);
        var g = new Grid(); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0), Children = { view, remove } };
        Grid.SetColumn(text, 1); Grid.SetColumn(buttons, 2); g.Children.Add(box); g.Children.Add(text); g.Children.Add(buttons);
        return Card(g);
    }

    async void Add(object sender, RoutedEventArgs e)
    {
        var pick = new OpenFileDialog { Filter = "Cleanmgr+ (*.csc)|*.csc", Multiselect = true };
        if (pick.ShowDialog(Window) != true) return;
        try { Importer.Copy(pick.FileNames); Window.ItemsChanged(); Window.ShowScripts(); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { await Window.Ask(Text.Get("scripts.add"), x.Message, Text.Get("do.close")); }
    }

    async void Import(object sender, RoutedEventArgs e)
    {
        var pick = new OpenFileDialog { Title = Text.Get("scripts.pick"), Filter = "Cleanmgr+|Cleanmgr*.exe;cleanmgr*.ini" };
        if (pick.ShowDialog(Window) != true) return;
        Importer.Outcome o;
        try { o = Importer.TakeOver(pick.FileName, Window.Engine.Items); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { await Window.Ask(Text.Get("scripts.import"), x.Message, Text.Get("do.close")); return; }
        if (o == null) { await Window.Ask(Text.Get("scripts.import"), Text.Get("import.wrong"), Text.Get("do.close")); return; }
        Window.ItemsChanged(); Window.ShowScripts();
        await Window.Ask(Text.Get("import.title"), Report(o), Text.Get("do.close"));
    }

    internal static StackPanel Report(Importer.Outcome o)
    {
        var body = new StackPanel { Children = { MainWindow.Line(Text.Count("import.scripts", o.Copied) + (o.Selection ? " " + Text.Get("import.selection") : "")) } };
        foreach (var (key, names) in new[] { ("import.left", o.Risky), ("import.own", o.Own) })
        {
            if (names.Count == 0) continue;
            body.Children.Add(MainWindow.Line(Text.Get(key), top: 14)); foreach (string n in names) body.Children.Add(MainWindow.Line("•  " + n, true, 3));
        }
        body.Children.Add(MainWindow.Line(Text.Get("import.unchanged"), true, 14));
        return body;
    }
}

internal sealed class SettingsPage : CardPage
{
    public SettingsPage(MainWindow window) : base(window, "nav.settings", null)
    {
        List.Children.Add(Head("set.look"));
        List.Children.Add(Setting(Text.Get("set.theme"), null, Choice(new[] { "system", "light", "dark" }, v => Text.Get("set.theme." + v), Settings.Theme, v => { Settings.Theme = v; Theme.Refresh(); })));
        List.Children.Add(Setting(Text.Get("set.language"), null, Choice(new[] { "system", "en", "de" }, v => v == "en" ? "English" : v == "de" ? "Deutsch" : Text.Get("set.theme.system"), Settings.Language, v => { Settings.Language = v; Text.Use(v); Dispatcher.BeginInvoke(Window.Rebuild); })));

        List.Children.Add(Head("set.cleaning"));
        List.Children.Add(Setting(Text.Get("set.temp"), Text.Get("set.temp.about"), Choice(new[] { 1, 3, 7, 14, 30 }, v => Text.Count("set.days", v), Settings.TempDays, v => { Settings.TempDays = v; Window.ItemsChanged(); })));
        List.Children.Add(Setting(Text.Get("set.downloads"), null, Choice(new[] { 30, 60, 90, 180, 365 }, v => Text.Count("set.days", v), Settings.DownloadDays, v => { Settings.DownloadDays = v; Window.ItemsChanged(); })));
        var empty = new CheckBox { IsChecked = Settings.ShowEmpty }; empty.SetResourceReference(StyleProperty, "Switch"); void Empty() { Settings.ShowEmpty = empty.IsChecked == true; Settings.Save(); } empty.Checked += (_, _) => Empty(); empty.Unchecked += (_, _) => Empty();
        List.Children.Add(Setting(Text.Get("set.empty"), null, empty));
        var after = new TextBox { Text = Settings.After, Width = 280 }; after.TextChanged += (_, _) => Settings.After = after.Text; after.LostFocus += (_, _) => Settings.Save();
        List.Children.Add(Setting(Text.Get("set.after"), Text.Get("set.after.about"), after));

        List.Children.Add(Head("set.about"));
        List.Children.Add(Setting(Text.Get("set.folder"), Settings.DataFolder, Command("scripts.folder", (_, _) => SpacePage.Open(Settings.DataFolder))));
        List.Children.Add(Card(new StackPanel { Children = { MainWindow.Line(Text.Format("set.about.text", typeof(SettingsPage).Assembly.GetName().Version.ToString(3))), MainWindow.Line(Text.Get("set.private"), true, 6) } }));
    }

    static ComboBox Choice<TValue>(IReadOnlyList<TValue> values, Func<TValue, string> name, TValue now, Action<TValue> set)
    {
        var all = values.Contains(now) ? values.ToList() : values.Concat(new[] { now }).OrderBy(v => v).ToList();
        var box = new ComboBox { MinWidth = 180 };
        foreach (TValue v in all) box.Items.Add(new ComboBoxItem { Content = name(v), Tag = v, IsSelected = v.Equals(now) });
        box.SelectionChanged += (_, _) => { if (box.SelectedItem is ComboBoxItem { Tag: TValue v }) { set(v); Settings.Save(); } };
        return box;
    }
}

/// <summary>
/// Shown by the elevated helper itself before any script gets administrator rights. A program without those rights can't
/// press its buttons, and it lists the content the helper has just read, not what the window claims.
/// </summary>
internal sealed class ApproveWindow : Window
{
    public ApproveWindow(IReadOnlyList<CleanScript> scripts)
    {
        Title = "DiskTidy"; Width = 640; SizeToContent = SizeToContent.Height; MaxHeight = 640; WindowStartupLocation = WindowStartupLocation.CenterScreen; ResizeMode = ResizeMode.CanResize; Topmost = true; UseLayoutRounding = true; FontSize = 14;
        Theme.Attach(this); Theme.Apply(Resources); Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/DiskTidy;component/Ui/Styles.xaml") });
        SetResourceReference(BackgroundProperty, "Window"); SetResourceReference(ForegroundProperty, "Text"); SetResourceReference(FontFamilyProperty, "Font");
        var lines = new List<string>();
        foreach (CleanScript s in scripts)
        {
            lines.Add(s.Title); foreach (ScriptStep x in s.Steps.Where(x => x.Deletes ? x.NeedsAdmin : x.Verb is Verb.Exec or Verb.Start)) lines.Add("   " + CleanScript.Say(x)); lines.Add("");
        }
        Button yes = new() { Content = Text.Get("approve.yes"), MinWidth = 110, Margin = new Thickness(0, 0, 8, 0) }, no = new() { Content = Text.Get("approve.no"), MinWidth = 110, IsCancel = true, IsDefault = true };
        yes.Click += (_, _) => DialogResult = true;
        var title = new TextBlock { Text = Text.Get("approve.title"), FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap }; title.SetResourceReference(TextBlock.FontFamilyProperty, "FontTitle");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { yes, no } };
        var top = new StackPanel { Children = { title, MainWindow.Line(Text.Get("approve.text"), top: 8) } }; var dock = new DockPanel { Margin = new Thickness(24, 20, 24, 20) }; FrameworkElement log = MainWindow.LogView(lines); log.Margin = new Thickness(0, 12, 0, 0);
        DockPanel.SetDock(top, Dock.Top); DockPanel.SetDock(buttons, Dock.Bottom); dock.Children.Add(top); dock.Children.Add(buttons); dock.Children.Add(log); Content = dock;
        Loaded += (_, _) => { Activate(); no.Focus(); };
    }
}
