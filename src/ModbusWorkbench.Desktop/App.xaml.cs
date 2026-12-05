using System.Windows;
using System.Windows.Threading;

namespace ModbusWorkbench.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs args)
    {
        base.OnStartup(args);
        if (!args.Args.Contains("--verify-startup", StringComparer.Ordinal))
        {
            return;
        }

        StartupUri = null;
        var window = new MainWindow();
        MainWindow = window;
        window.Loaded += (_, _) => Dispatcher.InvokeAsync(
            () => Shutdown(),
            DispatcherPriority.ApplicationIdle);
        window.Show();
    }
}
