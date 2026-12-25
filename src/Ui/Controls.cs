using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using DiskTidy.Core;

namespace DiskTidy.Ui;

/// <summary>{u:T key} puts a text into XAML.</summary>
public sealed class T : MarkupExtension
{
    readonly string _key;
    public T(string key) { _key = key; }
    public override object ProvideValue(IServiceProvider services) => Text.Get(_key);
}

/// <summary>Visible when the value is true, not empty, or not zero. Parameter "not" turns it around.</summary>
public sealed class ShowIf : IValueConverter
{
    public object Convert(object value, Type type, object parameter, CultureInfo culture)
    {
        bool yes = value switch { null => false, bool b => b, string s => s.Length > 0, int n => n != 0, System.Collections.ICollection c => c.Count > 0, _ => true };
        return yes != (parameter as string == "not") ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type type, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler PropertyChanged;
    protected void Changed([CallerMemberName] string name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<TValue>(ref TValue field, TValue value, [CallerMemberName] string name = null)
    {
        if (EqualityComparer<TValue>.Default.Equals(field, value)) return false;
        field = value; Changed(name);
        return true;
    }
}

/// <summary>Shows a path. Without enough room it loses its beginning, because the end says what it is.</summary>
public sealed class PathText : Decorator
{
    public static readonly DependencyProperty PathProperty = DependencyProperty.Register("Path", typeof(string), typeof(PathText), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure));
    public string Path { get => (string)GetValue(PathProperty); set => SetValue(PathProperty, value); }
    readonly TextBlock _text = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    public PathText() { Child = _text; }

    protected override System.Windows.Size MeasureOverride(System.Windows.Size room)
    {
        string path = Path ?? ""; string[] parts = path.Split('\\'); var free = new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity);
        _text.Text = path; _text.Measure(free);
        if (path.Length > 3 && path[1] == ':')
            for (int skip = 1; _text.DesiredSize.Width > room.Width && skip < parts.Length; skip++) { _text.Text = "\u2026\\" + string.Join("\\", parts, skip, parts.Length - skip); _text.Measure(free); }
        return base.MeasureOverride(room);
    }
}

/// <summary>The drive as one bar: other files, what would be cleaned, free space.</summary>
public sealed class StorageBar : FrameworkElement
{
    static DependencyProperty Register<TValue>(string name, TValue value) => DependencyProperty.Register(name, typeof(TValue), typeof(StorageBar), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty UsedProperty = Register("Used", 0.0), PickProperty = Register("Pick", 0.0), TotalProperty = Register("Total", 1.0),
        UsedBrushProperty = Register<Brush>("UsedBrush", null), PickBrushProperty = Register<Brush>("PickBrush", null), TrackProperty = Register<Brush>("Track", null);
    public double Used { get => (double)GetValue(UsedProperty); set => SetValue(UsedProperty, value); }
    public double Pick { get => (double)GetValue(PickProperty); set => SetValue(PickProperty, value); }
    public double Total { get => (double)GetValue(TotalProperty); set => SetValue(TotalProperty, value); }
    public Brush UsedBrush { get => (Brush)GetValue(UsedBrushProperty); set => SetValue(UsedBrushProperty, value); }
    public Brush PickBrush { get => (Brush)GetValue(PickBrushProperty); set => SetValue(PickBrushProperty, value); }
    public Brush Track { get => (Brush)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }

    /// <summary>Lets the bar glide to its new values, unless the user switched animations off in Windows.</summary>
    public void Show(double used, double pick, double total)
    {
        Total = Math.Max(1, total);
        foreach (var (p, v) in new[] { (UsedProperty, used), (PickProperty, pick) })
        {
            if (!SystemParameters.ClientAreaAnimation || !IsVisible) { BeginAnimation(p, null); SetValue(p, v); }
            else BeginAnimation(p, new DoubleAnimation(v, TimeSpan.FromMilliseconds(350)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
    }

    protected override System.Windows.Size MeasureOverride(System.Windows.Size s) => new(double.IsInfinity(s.Width) ? 200 : s.Width, 8);

    protected override void OnRender(DrawingContext d)
    {
        const double gap = 2, least = 4; double w = ActualWidth, h = 8;
        if (w < 20) return;
        // A sliver would be invisible, so a part that isn't zero is at least a dot.
        double pick = Pick <= 0 ? 0 : Math.Max(least, w * Pick / Total), used = Used <= 0 ? 0 : Math.Max(least, w * Used / Total - (pick > least ? 0 : pick));
        var round = new RectangleGeometry(new Rect(0, 0, w, h), h / 2, h / 2); round.Freeze();
        d.PushClip(round);
        double x = 0;
        foreach (var (size, brush) in new[] { (used, UsedBrush), (pick, PickBrush), (double.MaxValue, Track) })
        {
            if (size <= 0) continue;
            double right = Math.Min(w, size == double.MaxValue ? w : x + size);
            if (right > x) d.DrawRectangle(brush, null, new Rect(x, 0, right - x, h));
            x = right + gap;
        }
        d.Pop();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
    sealed class Peer : FrameworkElementAutomationPeer { public Peer(FrameworkElement e) : base(e) { } protected override string GetClassNameCore() => "StorageBar"; protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image; protected override bool IsControlElementCore() => true; }
}
