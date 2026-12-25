using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using DiskTidy.Core;
using Text = DiskTidy.Core.Text;
using Size = DiskTidy.Core.Size;

namespace DiskTidy.Ui;

/// <summary>A page made of a title and cards.</summary>
internal abstract class CardPage : UserControl
{
    protected readonly MainWindow Window; protected readonly StackPanel List = new() { MaxWidth = 900, Margin = new Thickness(28, 22, 28, 24) };

    protected CardPage(MainWindow window, string title, string intro)
    {
        Window = window; Focusable = false;
        var head = new TextBlock { Text = Text.Get(title), Margin = new Thickness(0, 0, 0, intro == null ? 8 : 4) }; head.SetResourceReference(StyleProperty, "PageTitle"); head.Margin = new Thickness(0, 0, 0, intro == null ? 4 : 2);
        AutomationProperties.SetHeadingLevel(head, AutomationHeadingLevel.Level1); List.Children.Add(head);
        if (intro != null) { TextBlock t = MainWindow.Line(Text.Get(intro)); t.SetResourceReference(TextBlock.ForegroundProperty, "TextSoft"); t.Margin = new Thickness(0, 0, 0, 18); List.Children.Add(t); }
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = List }; scroll.SetResourceReference(ForegroundProperty, "Text"); Content = scroll;
    }

    protected static TextBlock Head(string key) { var t = new TextBlock { Text = Text.Get(key) }; t.SetResourceReference(StyleProperty, "Head"); AutomationProperties.SetHeadingLevel(t, AutomationHeadingLevel.Level2); return t; }
    protected static Border Card(UIElement content) { var b = new Border { Child = content }; b.SetResourceReference(StyleProperty, "Card"); return b; }
    protected static Button Command(string key, RoutedEventHandler click, string style = null) { var b = new Button { Content = Text.Get(key), Margin = new Thickness(0, 0, 8, 0) }; if (style != null) b.SetResourceReference(StyleProperty, style); b.Click += click; return b; }

    /// <summary>Text on the left, something to press on the right, like in Windows' own settings.</summary>
    protected static Border Setting(string title, string about, UIElement control)
    {
        var g = new Grid(); g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 20, 0) }; TextBlock name = MainWindow.Line(title); text.Children.Add(name);
        if (about != null) text.Children.Add(MainWindow.Line(about, true, 1));
        Grid.SetColumn(control, 1); ((FrameworkElement)control).VerticalAlignment = VerticalAlignment.Center; ((FrameworkElement)control).Margin = new Thickness(0); AutomationProperties.SetName(control, title);
        g.Children.Add(text); g.Children.Add(control);
        return Card(g);
    }
}

/// <summary>Hibernation, CompactOS and the component store.</summary>
internal sealed class SpacePage : CardPage
{
    sealed class Option
    {
        public TextBlock State; public WrapPanel Buttons; public StackPanel Busy; public ProgressBar Bar; public TextBlock Line; public Button Output; public string Said; public Border Card;
    }

    readonly Option _hibernation, _compact, _store; readonly CheckBox _reset = new(); CancellationTokenSource _stop; Savers.StoreReport _report;

    public SpacePage(MainWindow window) : base(window, "nav.space", "space.intro")
    {
        _hibernation = Add("\uE708", "hib"); _compact = Add("\uE73F", "compact"); _store = Add("\uE74C", "store");
        _reset.Content = new StackPanel { Children = { MainWindow.Line(Text.Get("store.reset")), MainWindow.Line(Text.Get("store.reset.note"), true, 1) } }; _reset.VerticalContentAlignment = VerticalAlignment.Center; _reset.Margin = new Thickness(0, 12, 0, 0);
        ((StackPanel)((Grid)_store.Card.Child).Children[1]).Children.Insert(3, _reset);
        List.Children.Add(Setting(Text.Get("storage.title"), Text.Get("storage.about"), Command("storage.open", (_, _) => Open("ms-settings:storagesense"))));
        Loaded += async (_, _) => await Refresh();
    }

    public static void Open(string target) { try { using var p = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { } }

    Option Add(string icon, string key)
    {
        var o = new Option { State = MainWindow.Line(Text.Get("space.checking"), top: 8), Buttons = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) }, Bar = new ProgressBar { Maximum = 100, IsIndeterminate = true }, Line = MainWindow.Line(Text.Get("space.working"), true, 6) };
        o.State.FontWeight = FontWeights.SemiBold; AutomationProperties.SetLiveSetting(o.State, AutomationLiveSetting.Polite);
        o.Output = Command("space.output", async (_, _) => await Window.Ask(Text.Get(key + ".title"), MainWindow.LogView(new[] { o.Said }), Text.Get("do.close")), "LinkButton"); o.Output.Visibility = Visibility.Collapsed; o.Output.Margin = new Thickness(-10, 6, 0, -4); o.Output.HorizontalAlignment = HorizontalAlignment.Left;
        o.Busy = new StackPanel { Margin = new Thickness(0, 14, 0, 0), Visibility = Visibility.Collapsed, Children = { o.Bar, o.Line } };
        var g = new Grid(); g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) }); g.ColumnDefinitions.Add(new ColumnDefinition());
        var sign = new TextBlock { Text = icon, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) }; sign.SetResourceReference(StyleProperty, "Icon"); sign.FontSize = 20; sign.VerticalAlignment = VerticalAlignment.Top;
        TextBlock title = MainWindow.Line(Text.Get(key + ".title")); AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        var text = new StackPanel { Children = { title, MainWindow.Line(Text.Get(key + ".about"), true, 1), o.State } };
        if (Text.Find(key + ".note") != null) text.Children.Add(MainWindow.Line(Text.Get(key + ".note"), true, 4));
        text.Children.Add(o.Buttons); text.Children.Add(o.Busy); text.Children.Add(o.Output);
        Grid.SetColumn(text, 1); g.Children.Add(sign); g.Children.Add(text);
        List.Children.Add(o.Card = Card(g));
        return o;
    }

    async Task Refresh()
    {
        (long file, bool compact) = await Task.Run(() => (Savers.HibernationFile(), Savers.IsCompact()));
        Show(file, compact);
    }

    internal void Show(long file, bool compact)
    {
        _hibernation.State.Text = file > 0 ? Text.Format("hib.on", Size.Text(file)) : Text.Get("hib.off"); _hibernation.Buttons.Children.Clear();
        if (file > 0) { _hibernation.Buttons.Children.Add(Command("hib.reduce", (_, _) => Run(_hibernation, "hibernate.reduced"))); _hibernation.Buttons.Children.Add(Command("hib.disable", (_, _) => Run(_hibernation, "hibernate.off"))); }
        else _hibernation.Buttons.Children.Add(Command("hib.enable", (_, _) => Run(_hibernation, "hibernate.on")));
        _compact.State.Text = Text.Get(compact ? "compact.on" : "compact.off"); _compact.Buttons.Children.Clear();
        _compact.Buttons.Children.Add(compact ? Command("compact.undo", (_, _) => Run(_compact, "compact.off")) : Command("compact.do", (_, _) => Run(_compact, "compact.on")));
        ShowStore();
    }

    void ShowStore()
    {
        _store.State.Text = _report?.Actual == null ? Text.Get("store.unknown") : Text.Format("store.state", _report.Actual, _report.Backups) + (_report.Recommended is bool r ? "\n" + Text.Get(r ? "store.yes" : "store.no") : "");
        _store.Buttons.Children.Clear();
        _store.Buttons.Children.Add(Command("store.analyze", (_, _) => Run(_store, "store.analyze")));
        _store.Buttons.Children.Add(Command("store.clean", async (_, _) =>
        {
            bool reset = _reset.IsChecked == true;
            if (reset && await Window.Ask(Text.Get("store.reset.ask"), Text.Get("store.reset.note"), Text.Get("store.clean"), Text.Get("do.cancel")) != 0) return;
            Run(_store, reset ? "store.reset" : "store.clean");
        }));
    }

    async void Run(Option o, string command)
    {
        if (Window.Working) return;
        _stop = new CancellationTokenSource(); Window.SetWorking(true); var cards = new[] { _hibernation, _compact, _store };
        foreach (Option x in cards) x.Buttons.IsEnabled = false; _reset.IsEnabled = false;
        o.Busy.Visibility = Visibility.Visible; o.Bar.IsIndeterminate = true; o.Line.Text = Text.Get("space.working"); o.Output.Visibility = Visibility.Collapsed;
        Native.DiskSpace(Where.Drive, out long before, out _); string said = null; RunResult r = null;
        try
        {
            r = await Window.Engine.Save(command, line => { if (Savers.Percent(line) is int p) Dispatcher.BeginInvoke(() => { o.Bar.IsIndeterminate = false; o.Bar.Value = p; }); }, _stop.Token);
            said = r?.Output;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or InvalidOperationException) { said = e.Message; }
        if (command == "store.analyze" && r is { Ok: true }) _report = Savers.ReadStore(said); else if (r != null) _report = null;
        if (r != null && command != "store.analyze") Window.DiskChanged();
        await Refresh();
        Native.DiskSpace(Where.Drive, out long after, out _);
        o.Busy.Visibility = Visibility.Collapsed; foreach (Option x in cards) x.Buttons.IsEnabled = true; _reset.IsEnabled = true; Window.SetWorking(false);
        if (r == null && said == null) o.State.Text = Text.Get("unlock.no");
        else if (r is not { Ok: true }) o.State.Text = r == null ? said : Text.Format("space.failed", r.Code);
        else if (command != "store.analyze") o.State.Text = (after - before > 1024 * 1024 ? Text.Format("space.done", Size.Text(after - before)) : Text.Get("space.done0")) + (r.Restart ? " " + Text.Get("space.restart") : "") + "\n" + o.State.Text;
        o.Said = said; o.Output.Visibility = !string.IsNullOrWhiteSpace(said) && command.StartsWith("store") || r is { Ok: false } ? Visibility.Visible : Visibility.Collapsed;
    }
}
