using System.Windows;
using ShellOut.Core;

namespace shell_out;

/// <summary>Chooses a server and makes sure it works. <see cref="Client"/> is connected to it if the dialog returns true.</summary>
public partial class ServerWindow : AppWindow
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly Func<string, ServerClient> _createClient;

    /// <param name="createClient">Makes a client for a computer name, which is blank for this PC.</param>
    public ServerWindow(string current, Func<string, ServerClient> createClient)
    {
        InitializeComponent();
        _createClient = createClient;
        NameBox.Text = current;
        NameBox.SelectAll();
    }

    public ServerClient? Client { get; private set; }

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim().TrimStart('\\');
        if (name.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) name = "";
        if (name != "" && !Deployer.IsValidName(name))
        {
            StatusText.Text = "Enter a computer name, such as SERVER-01.";
            return;
        }

        NameBox.IsEnabled = ConnectButton.IsEnabled = false;
        StatusText.Text = "Connecting…";
        var client = _createClient(name);
        try
        {
            await client.GetStateAsync(null, _cancel.Token);
            _cancel.Token.ThrowIfCancellationRequested();
            Client = client;
            DialogResult = true;
        }
        catch (ServerException ex)
        {
            client.Dispose();
            StatusText.Text = ex.Message;
            NameBox.IsEnabled = ConnectButton.IsEnabled = true;
            NameBox.Focus();
        }
        catch (OperationCanceledException)
        {
            client.Dispose(); // The window was closed.
        }
    }

    private void OnClosed(object? sender, EventArgs e) => _cancel.Cancel();
}
