using System.Security.Principal;
using System.Windows;
using shell_out;
using ShellOut.Core;

namespace ShellOut.Manager;

/// <summary>Opens the control panel, or with "--tray", shows an icon in the notification area.</summary>
public partial class App : Application
{
    private Mutex? _running;
    private TrayIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Theme.Follow(this, Appearance.System);
        DispatcherUnhandledException += (_, error) =>
        {
            error.Handled = true;
            MessageBox.Show($"Something went wrong: {error.Exception.Message}", "Shell Out Server", MessageBoxButton.OK, MessageBoxImage.Error);
        };

        var isTray = e.Args is ["--tray"];
        _running = new(false, $@"Local\ShellOutServer{(isTray ? "Tray" : "Panel")}");
        if (isTray)
        {
            if (!TrayIcon.IsWanted || !_running.WaitOne(0)) Shutdown();
            else _tray = new(this);
        }
        else if (!IsElevated)
        {
            // The panel changes the service, which needs an administrator. The icon doesn't.
            ServerProgram.OpenPanel();
            Shutdown();
        }
        else if (!_running.WaitOne(0)) Shutdown(); // It's already open.
        else
        {
            TrayIcon.Start();
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            MainWindow = new ControlWindow(new(new ServerClient(), ServerProgram.RunAsync, ServiceStatus.Read));
            MainWindow.Show();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        base.OnExit(e);
    }

    private static bool IsElevated => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
}
