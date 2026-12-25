using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using DiskTidy.Core;
using DiskTidy.Ui;

// Look for Windows libraries in System32 only, never next to this program.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
[assembly: ThemeInfo(ResourceDictionaryLocation.None, ResourceDictionaryLocation.SourceAssembly)]

namespace DiskTidy;

/// <summary>One program, three roles: the window, the helper process and the command line.</summary>
internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        Settings.Load(); Text.Use(Settings.Language);
        if (args.Length == 2 && args[0] == "/helper")
        {
            Helper.Approve = AskAsAdministrator;
            return Helper.Run(args[1]);
        }
        if (Rights.Elevated) Native.EnableRedirectionGuard();
        if (args.Length > 0) return Cli.Run(args);

        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        Theme.Apply(app.Resources);
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/DiskTidy;component/Ui/Styles.xaml") });
        app.DispatcherUnhandledException += (_, e) => { e.Handled = true; MessageBox.Show(e.Exception.Message, "DiskTidy", MessageBoxButton.OK, MessageBoxImage.Warning); };
        return app.Run(new MainWindow(new Engine()));
    }

    static bool AskAsAdministrator(IReadOnlyList<CleanScript> scripts)
    {
        bool yes = false;
        var t = new Thread(() => { if (Application.Current == null) _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown }; yes = new ApproveWindow(scripts).ShowDialog() == true; });
        t.SetApartmentState(ApartmentState.STA); t.Start(); t.Join();
        return yes;
    }
}
