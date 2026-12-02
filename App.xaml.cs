using System.Windows;
using System.Windows.Threading;
using VSGit.Util;

namespace VSGit;

public partial class App : Application
{
    public static AppSettings Settings { get; private set; } = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        // Built-in WPF Fluent dark theme for all standard controls.
        ThemeMode = ThemeMode.Dark;
        base.OnStartup(e);

        DispatcherUnhandledException += OnUnhandled;
        Settings = AppSettings.Load();

        var startPath = e.Args.Length > 0 ? e.Args[0] : Environment.CurrentDirectory;
        var window = new MainWindow(startPath);
        MainWindow = window;
        window.Show();
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, "vsg - unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
