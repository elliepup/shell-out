using System.Windows;
using System.Windows.Controls;
using ShellOut.Core;

namespace shell_out;

/// <summary>Adds or edits a group of PCs. The group has been saved if the dialog returns true.</summary>
public partial class ComputerGroupWindow : AppWindow
{
    private readonly ServerClient _server;
    private readonly ComputerGroup _original;
    private int _searches, _lookups;

    public ComputerGroupWindow(ComputerGroup group, ServerClient server)
    {
        InitializeComponent();
        (_original, _server) = (group, server);
        Title = group.Id == 0 ? "Add computer group" : "Edit computer group";
        NameBox.Text = group.Name;
        if (group.Directory is { } source)
        {
            DirectoryList.ItemsSource = new[] { source };
            DirectoryList.SelectedIndex = 0;
            DirectoryChoice.IsChecked = true;
        }
        else
        {
            ComputersBox.Text = string.Join(Environment.NewLine, group.Computers);
            TypedChoice.IsChecked = true;
        }
        ShowCount();
    }

    private string[] Computers => BatchDeployer.ParseComputers(ComputersBox.Text);

    private void OnSourceChosen(object sender, RoutedEventArgs e)
    {
        var isTyped = sender == TypedChoice;
        TypedPanel.Visibility = isTyped ? Visibility.Visible : Visibility.Collapsed;
        DirectoryPanel.Visibility = isTyped ? Visibility.Collapsed : Visibility.Visible;
        ErrorText.Text = "";
        if (!isTyped && DirectoryText.Text == "") DirectoryText.Text = "Type part of its name.";
    }

    private void OnComputersChanged(object sender, TextChangedEventArgs e) => ShowCount();

    private void ShowCount() => TypedText.Text = "One per line, or separated by commas."
        + (Computers.Length == 0 ? "" : $" {Friendly.Count(Computers.Length)} so far.");

    private async void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        var search = ++_searches;
        await Task.Delay(250); // Waits for a pause in typing.
        if (search != _searches) return;
        var text = DirectorySearch.Text.Trim();
        if (text == "")
        {
            DirectoryText.Text = "Type part of its name.";
            return;
        }
        DirectoryGroup[] found = [];
        var status = "";
        try
        {
            found = await _server.SearchDirectoryAsync(text);
            status = found.Length == 0 ? "No matches." : "Choose one to see how many PCs are in it.";
        }
        catch (ServerException ex)
        {
            status = ex.Message;
        }
        if (search != _searches) return; // The text has changed since.
        ++_lookups;
        DirectoryList.ItemsSource = found;
        DirectoryText.Text = status;
    }

    private async void OnDirectoryChosen(object sender, SelectionChangedEventArgs e)
    {
        if (DirectoryList.SelectedItem is not DirectoryGroup group) return;
        var lookup = ++_lookups;
        ErrorText.Text = "";
        DirectoryText.Text = "Counting PCs…";
        string status;
        try
        {
            var computers = await _server.GetDirectoryComputersAsync(group);
            status = computers.Length == 0 ? "There are no PCs in it now."
                : $"{Friendly.Count(computers.Length)} now: {string.Join(", ", computers.Take(5))}{(computers.Length > 5 ? "…" : "")}";
            status += "\nLooked up again whenever you deploy, so it follows changes in Active Directory.";
        }
        catch (ServerException ex)
        {
            status = ex.Message;
        }
        if (lookup == _lookups) DirectoryText.Text = status;
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var source = DirectoryChoice.IsChecked == true ? DirectoryList.SelectedItem as DirectoryGroup : null;
        if (DirectoryChoice.IsChecked == true && source is null)
        {
            ErrorText.Text = "Choose a group or organizational unit.";
            return;
        }
        SaveButton.IsEnabled = false;
        ErrorText.Text = "";
        try
        {
            await _server.SaveComputerGroupAsync(_original with
            {
                Name = NameBox.Text, Directory = source, Computers = source is null ? Computers : []
            });
            if (IsVisible) DialogResult = true;
        }
        catch (ServerException ex)
        {
            ErrorText.Text = ex.Message;
            SaveButton.IsEnabled = true;
        }
    }
}
