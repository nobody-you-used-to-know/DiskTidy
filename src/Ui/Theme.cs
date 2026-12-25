using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using DiskTidy.Core;
using Microsoft.Win32;

namespace DiskTidy.Ui;

/// <summary>Colors for light, dark and high contrast, and the Windows 11 window material.</summary>
internal static class Theme
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr window, ref Margins margins);
    [StructLayout(LayoutKind.Sequential)] struct Margins { public int Left, Right, Top, Bottom; }

    public static bool Dark { get; private set; }
    static readonly List<WeakReference<Window>> Windows = new();
    static bool _listening;

    static readonly (string key, string light, string dark)[] Palette =
    {
        ("Window", "#F3F3F3", "#202020"), ("Layer", "#80FFFFFF", "#4C3A3A3A"), ("Popup", "#F9F9F9", "#2C2C2C"), ("Smoke", "#4D000000", "#70000000"),
        ("Text", "#E4000000", "#FFFFFFFF"), ("TextSoft", "#A6000000", "#C8FFFFFF"), ("TextOff", "#5C000000", "#5DFFFFFF"),
        ("CardFill", "#B3FFFFFF", "#0DFFFFFF"), ("CardLine", "#14000000", "#33000000"), ("Divider", "#0F000000", "#15FFFFFF"),
        ("Control", "#B3FFFFFF", "#0FFFFFFF"), ("ControlHover", "#80F0F0F0", "#1AFFFFFF"), ("ControlPress", "#4DE8E8E8", "#08FFFFFF"), ("ControlLine", "#24000000", "#18FFFFFF"), ("BoxLine", "#9C000000", "#8BFFFFFF"),
        ("SubtleHover", "#0A000000", "#0FFFFFFF"), ("SubtlePress", "#06000000", "#0AFFFFFF"),
        ("Good", "#0F7B0F", "#6CCB5F"), ("GoodFill", "#DFF6DD", "#393D1B"), ("Caution", "#9D5D00", "#FCE100"), ("CautionFill", "#FFF4CE", "#433519"), ("Bad", "#C42B1C", "#FF99A4"),
        // Checked for color blindness and contrast; these two only ever appear in the storage bar, next to their names.
        ("MeterUsed", "#257DE0", "#338CED"), ("MeterPick", "#F47230", "#E76624"), ("MeterTrack", "#1F000000", "#26FFFFFF"),
    };

    static bool SystemDark { get { using RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"); return k?.GetValue("AppsUseLightTheme") is 0; } }

    public static void Apply(ResourceDictionary to)
    {
        bool contrast = SystemParameters.HighContrast;
        Dark = !contrast && (Settings.Theme == "dark" || (Settings.Theme != "light" && SystemDark));
        foreach (var (key, light, dark) in Palette) to[key] = Brush((Color)ColorConverter.ConvertFromString(Dark ? dark : light));
        (Color accent, Color hover) = Accent(Dark);
        to["Accent"] = Brush(accent); to["AccentHover"] = Brush(Fade(accent, 0.9)); to["AccentPress"] = Brush(Fade(accent, 0.8)); to["AccentOff"] = Brush((Color)ColorConverter.ConvertFromString(Dark ? "#28FFFFFF" : "#37000000"));
        to["Link"] = Brush(hover); to["OnAccent"] = Brush(Luminance(accent) > 0.179 ? Colors.Black : Colors.White);
        if (contrast) HighContrast(to);
        to["Font"] = new FontFamily("Segoe UI Variable Text, Segoe UI"); to["FontTitle"] = new FontFamily("Segoe UI Variable Display, Segoe UI"); to["Icons"] = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
    }

    static void HighContrast(ResourceDictionary to)
    {
        void Set(Color c, params string[] keys) { foreach (string k in keys) to[k] = Brush(c); }
        Set(SystemColors.WindowColor, "Window", "Layer", "Popup", "CardFill", "Control", "GoodFill", "CautionFill");
        Set(SystemColors.WindowTextColor, "Text", "TextSoft", "CardLine", "Divider", "ControlLine", "BoxLine", "Good", "Caution", "Bad", "MeterUsed");
        Set(SystemColors.GrayTextColor, "TextOff", "AccentOff", "MeterTrack"); Set(SystemColors.HighlightColor, "Accent", "AccentHover", "AccentPress", "MeterPick"); Set(SystemColors.HighlightTextColor, "OnAccent");
        Set(SystemColors.HotTrackColor, "Link"); Set(SystemColors.ControlColor, "ControlHover", "ControlPress", "SubtleHover", "SubtlePress");
    }

    static SolidColorBrush Brush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    static Color Fade(Color c, double alpha) => Color.FromArgb((byte)(255 * alpha), c.R, c.G, c.B);
    static double Luminance(Color c) { static double L(byte v) { double x = v / 255.0; return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); } return 0.2126 * L(c.R) + 0.7152 * L(c.G) + 0.0722 * L(c.B); }

    /// <summary>The user's accent color in the shade Windows uses for this theme.</summary>
    static (Color fill, Color text) Accent(bool dark)
    {
        using RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
        if (k?.GetValue("AccentPalette") is byte[] p && p.Length >= 28)
        {
            Color C(int i) => Color.FromRgb(p[i * 4], p[i * 4 + 1], p[i * 4 + 2]);         // light 3, 2, 1, accent, dark 1, 2, 3
            return dark ? (C(1), C(0)) : (C(4), C(5));
        }
        return dark ? (Color.FromRgb(0x60, 0xCD, 0xFF), Color.FromRgb(0x99, 0xEB, 0xFF)) : (Color.FromRgb(0x00, 0x5F, 0xB8), Color.FromRgb(0x00, 0x3E, 0x92));
    }

    public static void Refresh()
    {
        if (Application.Current == null) return;
        Apply(Application.Current.Resources);
        Windows.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var w in Windows) if (w.TryGetTarget(out Window window)) Dress(window);
    }

    /// <summary>Gives a window the Mica material and a title bar in the right color, and keeps both up to date.</summary>
    public static void Attach(Window w)
    {
        Windows.Add(new WeakReference<Window>(w));
        w.SourceInitialized += (_, _) => Dress(w);
        if (_listening) return;
        _listening = true;
        SystemEvents.UserPreferenceChanged += (_, e) => { if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.Accessibility) Application.Current?.Dispatcher.BeginInvoke(Refresh); };
    }

    static void Dress(Window w)
    {
        IntPtr handle = new WindowInteropHelper(w).Handle;
        if (handle == IntPtr.Zero) return;
        int dark = Dark ? 1 : 0, mica = 2, none = 1;
        DwmSetWindowAttribute(handle, 20, ref dark, 4);                                    // immersive dark mode
        var whole = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 }; var nothing = new Margins();
        bool material = !SystemParameters.HighContrast && DwmSetWindowAttribute(handle, 38, ref mica, 4) == 0 && DwmExtendFrameIntoClientArea(handle, ref whole) == 0;
        if (!material) { DwmSetWindowAttribute(handle, 38, ref none, 4); DwmExtendFrameIntoClientArea(handle, ref nothing); }
        if (material) { w.Background = Brushes.Transparent; if (HwndSource.FromHwnd(handle)?.CompositionTarget is { } t) t.BackgroundColor = Colors.Transparent; }
        else w.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "Window");
    }
}
