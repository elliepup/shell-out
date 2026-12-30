using System.Windows;
using ShellOut.Core;

namespace shell_out;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Show unexpected errors instead of vanishing.
        DispatcherUnhandledException += (_, error) =>
        {
            error.Handled = true;
            MessageBox.Show($"Something went wrong: {error.Exception.Message}", "Shell Out",
                MessageBoxButton.OK, MessageBoxImage.Error);
        };

        new MainWindow(new MainViewModel(new ServerClient())).Show();
    }
}
