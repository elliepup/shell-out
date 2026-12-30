using System.Windows;
using System.Windows.Controls;
using ShellOut.Core;

namespace shell_out;

/// <summary>Searches the winget catalog. <see cref="Selected"/> holds the choice if the dialog returns true.</summary>
public partial class WingetWindow : Window
{
    private readonly WingetCatalog _catalog;

    public WingetWindow(WingetCatalog catalog, string searchFor)
    {
        InitializeComponent();
        _catalog = catalog;
        SearchBox.Text = searchFor;
        SearchBox.SelectAll();
    }

    public WingetPackage? Selected { get; private set; }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_catalog.DownloadedAt is null)
            {
                StatusText.Text = "Downloading the winget catalog…";
                await _catalog.DownloadAsync();
            }
            Search();
        }
        catch (CatalogException ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded && _catalog.DownloadedAt is not null) Search();
    }

    private void Search()
    {
        try
        {
            var results = _catalog.Search(SearchBox.Text);
            ResultList.ItemsSource = results;
            ResultList.SelectedIndex = 0;
            StatusText.Text = SearchBox.Text.Trim() == "" ? "Type part of the app's name."
                : results.Count == 0 ? "No matches. Try fewer words." : "";
        }
        catch (CatalogException ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private void OnSelect(object sender, RoutedEventArgs e)
    {
        if (ResultList.SelectedItem is not WingetPackage package) return;
        Selected = package;
        DialogResult = true;
    }
}
