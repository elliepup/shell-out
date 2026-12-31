using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using shell_out;
using ShellOut.Core;

namespace ShellOut.Manager;

/// <summary>Controls the server on this PC. Needs an administrator.</summary>
public partial class ControlWindow : AppWindow
{
    private readonly ControlModel _model;
    private readonly CancellationTokenSource _closed = new();

    public ControlWindow(ControlModel model)
    {
        InitializeComponent();
        DataContext = _model = model;
        var version = FileVersionInfo.GetVersionInfo(typeof(ControlWindow).Assembly.Location).ProductVersion ?? "";
        VersionText.Text = $"Version {version.Split('+')[0]}";
        TrayBox.IsChecked = TrayIcon.IsOn;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await _model.WatchAsync(_closed.Token);

    private void OnClosed(object? sender, EventArgs e) => _closed.Cancel();

    private void OnPageChosen(object sender, RoutedEventArgs e)
    {
        if (AccessPage is null) return; // Still loading.
        var isServer = ServerChoice.IsChecked == true;
        ServerPage.Visibility = isServer ? Visibility.Visible : Visibility.Collapsed;
        AccessPage.Visibility = isServer ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnStart(object sender, RoutedEventArgs e) => await RunAsync("Starting…", "start");

    private async void OnStop(object sender, RoutedEventArgs e)
    {
        if (MessageWindow.Ask(this, "Stop the server?",
                "Deployments that are running now are cancelled, and scheduled ones don't start until the server is running again.", "Stop"))
            await RunAsync("Stopping…", "stop");
    }

    private async void OnRestart(object sender, RoutedEventArgs e)
    {
        if (MessageWindow.Ask(this, "Restart the server?", "Deployments that are running now are cancelled.", "Restart"))
            await RunAsync("Restarting…", "restart");
    }

    private void OnChangeAccount(object sender, RoutedEventArgs e) => new AccountWindow(_model) { Owner = this }.ShowDialog();

    private async void OnChangeRemote(object sender, RoutedEventArgs e)
    {
        if (_model.Status.AllowRemote == true)
        {
            if (MessageWindow.Ask(this, "Turn off connections from other PCs?", "Only the app on this PC will be able to connect.", "Turn off"))
                await RunAsync("Changing…", "remote", "off");
        }
        else if (MessageWindow.Ask(this, "Allow connections from other PCs?",
                     "Windows file sharing on this PC will require signing, which stops others on the network from taking over a connection. "
                     + "Every supported version of Windows can sign, but check first if old devices, such as scanners, save files here.", "Allow"))
            await RunAsync("Changing…", "remote", "on", "--require-signing");
    }

    private async Task RunAsync(string busyText, params string[] arguments)
    {
        var result = await _model.RunAsync(busyText, arguments);
        if (!result.Succeeded && IsVisible) MessageWindow.Tell(this, "That didn't work", result.Output);
    }

    private void OnTrayChanged(object sender, RoutedEventArgs e)
    {
        TrayIcon.IsOn = TrayBox.IsChecked == true; // The icon notices by itself if it's turned off.
        TrayIcon.Start();
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e) => Open("explorer.exe", $"\"{DataFolder.ForService.Root}\"");

    private void OnOpenEvents(object sender, RoutedEventArgs e) => Open(Path.Combine(Environment.SystemDirectory, "eventvwr.exe"), "/c:Application");

    private void Open(string program, string arguments)
    {
        try
        {
            Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception ex)
        {
            MessageWindow.Tell(this, "That didn't work", ex.Message);
        }
    }
}
