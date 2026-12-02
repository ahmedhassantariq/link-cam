using System.Threading;
using System.Windows;

namespace LinkCam;

public partial class App : Application
{
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Only one LinkCam may own the virtual camera and the phone connection.
        _singleInstance = new Mutex(true, @"Local\LinkCam.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            MessageBox.Show("LinkCam is already running.", "LinkCam", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
