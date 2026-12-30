using System.Windows;
using ShellOut.Core;

namespace shell_out;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Show unexpected errors instead of vanishing, and stay open so running deployments can finish.
        DispatcherUnhandledException += (_, error) =>
        {
            error.Handled = true;
            MessageBox.Show($"Something went wrong: {error.Exception.Message}", "Shell Out",
                MessageBoxButton.OK, MessageBoxImage.Error);
        };

        try
        {
            new MainWindow(new MainViewModel(new Store(Store.DefaultPath), new WingetCatalog(WingetCatalog.DefaultPath))).Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Couldn't open {Store.DefaultPath}: {ex.Message}", "Shell Out",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
