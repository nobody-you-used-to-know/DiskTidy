using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DiskTidy.Core;

namespace DiskTidy.Ui;

internal partial class MainWindow : Window
{
    public readonly Engine Engine;
    CleanPage _clean; SpacePage _space;
    TaskCompletionSource<int> _asking; int _cancelAnswer; IInputElement _before; bool _closeWhenDone;
    public bool Asking => _asking != null;

    /// <summary>Something is being cleaned or changed. The window then stays on its page and asks before it closes.</summary>
    public bool Working { get; private set; }

    /// <summary>The window was closed. Nothing may start any more.</summary>
    public bool Gone { get; private set; }

    /// <summary>For a moment nothing can be pressed, but without the whole window turning grey.</summary>
    public bool Paused { get; private set; }
    public void Pause(bool on) { Paused = on; Main.IsHitTestVisible = !on; }

    public MainWindow(Engine engine, bool start = true)
    {
        Engine = engine;
        Theme.Attach(this);
        InitializeComponent();
        double w = Number("WindowWidth"), h = Number("WindowHeight");
        if (w >= MinWidth && h >= MinHeight) { Width = Math.Min(w, SystemParameters.WorkArea.Width); Height = Math.Min(h, SystemParameters.WorkArea.Height); }
        else { Width = Math.Min(Width, SystemParameters.WorkArea.Width); Height = Math.Min(Height, SystemParameters.WorkArea.Height); }
        if (Settings.Get("WindowState", "") == "max") WindowState = WindowState.Maximized;
        Page.Content = _clean = new CleanPage(this);
        if (start) Loaded += (_, _) => _clean.Scan();
        PreviewKeyDown += (_, e) => { if (Paused) e.Handled = true; else if (e.Key == Key.Escape && _asking != null) { e.Handled = true; Answer(_cancelAnswer); } else if (e.Key == Key.F5 && _asking == null && !Working && Page.Content == _clean) { e.Handled = true; _clean.ScanAgain(); } };
        Closing += (_, e) =>
        {
            if (Working) { e.Cancel = true; if (_asking == null) AskBeforeClosing(); return; }
            if (WindowState == WindowState.Normal) { Settings.Set("WindowWidth", ((int)Width).ToString()); Settings.Set("WindowHeight", ((int)Height).ToString()); }
            Settings.Set("WindowState", WindowState == WindowState.Maximized ? "max" : "");
            Settings.Save();
        };
        Closed += (_, _) => { Gone = true; _clean.Stop(); Engine.Dispose(); };
    }

    protected override void OnActivated(EventArgs e) { base.OnActivated(e); _clean?.Refresh(); }

    async void AskBeforeClosing()
    {
        // A cleanup can stop after the current file. Windows' own servicing tools should not be interrupted.
        bool cleaning = Page.Content == _clean;
        int answer = cleaning ? await Ask(Text.Get("stop.title"), Text.Get("stop.text"), Text.Get("stop.yes"), Text.Get("stop.no")) : await Ask(Text.Get("busy.title"), Text.Get("busy.text"), Text.Get("do.close"));
        if (!cleaning || answer != 0) return;
        if (Working) { _closeWhenDone = true; _clean.Stop(); } else Close();
    }

    static double Number(string key) => double.TryParse(Settings.Get(key, ""), out double d) ? d : 0;

    void Go(object sender, RoutedEventArgs e)
    {
        if (Page == null || _clean == null) return;
        Page.Content = sender == NavClean ? _clean : sender == NavSpace ? _space ??= new SpacePage(this) : sender == NavScripts ? new ScriptsPage(this) : new SettingsPage(this);
    }

    public void SetWorking(bool on)
    {
        Working = on;
        foreach (RadioButton r in new[] { NavClean, NavSpace, NavScripts, NavSettings }) r.IsEnabled = !on || r.IsChecked == true;
        if (!on && _closeWhenDone) Dispatcher.BeginInvoke(Close);
    }

    /// <summary>Scripts or their ticks changed.</summary>
    public void ItemsChanged() { Engine.Reload(); _clean.Rebuild(); _clean.Scan(quick: true); }

    /// <summary>Another page freed space or used some, so the first page has to look again.</summary>
    public void DiskChanged() => _clean.Outdated();

    /// <summary>Only the ticks changed, so the results on the first page still hold.</summary>
    public void TicksChanged() => _clean.Retick();

    public void ShowScripts() => Page.Content = new ScriptsPage(this);

    /// <summary>The language changed: build the pages again in the new one.</summary>
    public void Rebuild()
    {
        NavClean.Content = Text.Get("nav.clean"); NavSpace.Content = Text.Get("nav.space"); NavScripts.Content = Text.Get("nav.scripts"); NavSettings.Content = Text.Get("nav.settings");
        _space = null; _clean.Stop(); CleanPage old = _clean; _clean = new CleanPage(this); _clean.TakeOver(old);
        Page.Content = new SettingsPage(this);
    }

    /// <summary>Asks a question on top of the window. Returns the number of the pressed button; Escape means the last one.</summary>
    public async Task<int> Ask(string title, object body, params string[] buttons)
    {
        while (_asking != null) await _asking.Task;                            // one question at a time
        // Kept in a variable of its own: a quick answer clears the field before the last lines below have run.
        var asking = _asking = new TaskCompletionSource<int>(); _before = Keyboard.FocusedElement; _cancelAnswer = buttons.Length - 1;
        AskTitle.Text = title; AutomationProperties.SetName(Overlay, title);
        AskBody.Content = body is string s ? new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap, LineHeight = 20 } : body;
        AskButtons.Children.Clear();
        for (int i = 0; i < buttons.Length; i++)
        {
            int answer = i;
            var b = new Button { Content = buttons[i], MinWidth = 96, Margin = new Thickness(i == 0 ? 0 : 8, 0, 0, 0), IsDefault = i == 0 && buttons.Length < 3 };
            if (i == 0) b.SetResourceReference(StyleProperty, "AccentButton");
            b.Click += (_, _) => Answer(answer);
            AskButtons.Children.Add(b);
        }
        Main.IsEnabled = false; Overlay.Visibility = Visibility.Visible;
        var first = (Button)AskButtons.Children[buttons.Length > 2 ? buttons.Length - 1 : 0];
        await Dispatcher.InvokeAsync(() => { if (_asking == asking) first.Focus(); }, System.Windows.Threading.DispatcherPriority.Input);
        return await asking.Task;
    }

    void Answer(int i)
    {
        TaskCompletionSource<int> asking = _asking;
        if (asking == null) return;
        _asking = null; Overlay.Visibility = Visibility.Collapsed; Main.IsEnabled = true; AskBody.Content = null;
        if (_before is UIElement u) u.Focus();
        asking.TrySetResult(i);
    }

    // --- small pieces that several pages use

    public static TextBlock Line(string text, bool soft = false, double top = 0) 
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0) };
        if (soft) t.SetResourceReference(StyleProperty, "Soft");
        t.Margin = new Thickness(0, top, 0, 0);
        return t;
    }

    public static FrameworkElement LogView(IEnumerable<string> lines)
    {
        var box = new TextBox { Text = string.Join("\r\n", lines).Trim(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top, Padding = new Thickness(8), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 380, FontSize = 12 };
        AutomationProperties.SetName(box, Text.Get("result.log"));
        return box;
    }
}
