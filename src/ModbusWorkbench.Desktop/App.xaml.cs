using System.Windows;

namespace ModbusWorkbench.Desktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs args)
    {
        base.OnStartup(args);

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }
}
