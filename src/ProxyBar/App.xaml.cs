using System;
using System.Linq;
using System.Threading;
using System.Windows;

namespace ProxyBar;

public partial class App : System.Windows.Application
{
    private static Mutex? _singleInstanceMutex;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            string? report = e.Args.SkipWhile(a => !string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)).Skip(1).FirstOrDefault();
            int code = await SelfTester.RunAsync(report);
            Shutdown(code);
            return;
        }

        _singleInstanceMutex = new Mutex(true, "ProxyBar_Win11_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        var win = new MainWindow();
        MainWindow = win;
        win.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch { }
        base.OnExit(e);
    }
}
