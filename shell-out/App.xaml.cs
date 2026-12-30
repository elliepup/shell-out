using System.Windows;
using ShellOut.Core;

namespace shell_out;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var settings = AppSettings.Read(AppSettings.DefaultPath);
        Theme.Follow(this, settings.Appearance);

        // Show unexpected errors instead of vanishing.
        DispatcherUnhandledException += (_, error) =>
        {
            error.Handled = true;
            MessageBox.Show($"Something went wrong: {error.Exception.Message}", "Shell Out",
                MessageBoxButton.OK, MessageBoxImage.Error);
        };

        new MainWindow(new MainViewModel(new ServerClient(settings.Server), settings.CollapsedGroups), computer => new ServerClient(computer),
            AppSettings.DefaultPath).Show();
    }
}
