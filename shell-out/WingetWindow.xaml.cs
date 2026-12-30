using System.Windows;
using System.Windows.Controls;
using ShellOut.Core;

namespace shell_out;

/// <summary>Searches the winget catalog. <see cref="Selected"/> holds the choice if the dialog returns true.</summary>
public partial class WingetWindow : AppWindow
{
    private readonly ServerClient _server;
    private int _searches;

    public WingetWindow(ServerClient server, string searchFor)
    {
        InitializeComponent();
        _server = server;
        SearchBox.Text = searchFor;
        SearchBox.SelectAll();
    }

    public WingetPackage? Selected { get; private set; }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "Searching…"; // The first search can take a while, because the server downloads the catalog.
        await SearchAsync();
    }

    private async void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) await SearchAsync();
    }

    private async Task SearchAsync()
    {
        var search = ++_searches;
        WingetPackage[] results = [];
        var status = "";
        try
        {
            results = await _server.SearchWingetAsync(SearchBox.Text);
            status = SearchBox.Text.Trim() == "" ? "Type part of the app's name."
                : results.Length == 0 ? "No matches. Try fewer words." : "";
        }
        catch (ServerException ex)
        {
            status = ex.Message;
        }
        if (search != _searches) return; // The text has changed since.
        ResultList.ItemsSource = results;
        ResultList.SelectedIndex = 0;
        StatusText.Text = status;
    }

    private void OnSelect(object sender, RoutedEventArgs e)
    {
        if (ResultList.SelectedItem is not WingetPackage package) return;
        Selected = package;
        DialogResult = true;
    }
}
