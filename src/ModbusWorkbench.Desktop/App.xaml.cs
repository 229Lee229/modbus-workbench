using System.Windows;
using System.Windows.Threading;

namespace ModbusWorkbench.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs args)
    {
        base.OnStartup(args);

        var window = new MainWindow();
        MainWindow = window;
        if (args.Args.Contains("--verify-startup", StringComparer.Ordinal))
        {
            window.Loaded += (_, _) => Dispatcher.InvokeAsync(
                () => Shutdown(),
                DispatcherPriority.ApplicationIdle);
        }
        window.Show();
    }
}
