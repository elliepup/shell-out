using System.Windows;
using ShellOut.Core;

namespace shell_out;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Theme.Follow(this);

        // Show unexpected errors instead of vanishing.
        DispatcherUnhandledException += (_, error) =>
        {
            error.Handled = true;
            MessageBox.Show($"Something went wrong: {error.Exception.Message}", "Shell Out",
                MessageBoxButton.OK, MessageBoxImage.Error);
        };

        var settings = AppSettings.Read(AppSettings.DefaultPath);
        new MainWindow(new MainViewModel(new ServerClient(settings.Server)), computer => new ServerClient(computer),
            AppSettings.DefaultPath).Show();
    }
}
