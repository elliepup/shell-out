using System.Windows;
using System.Windows.Controls;
using ShellOut.Core;

namespace shell_out;

/// <summary>Gives a person or group a role, or changes it. It has been saved if the dialog returns true.</summary>
public partial class AccessWindow : AppWindow
{
    private const string StartText = "Type part of a name, or a full account name such as DOMAIN\\name. Groups are easier to look after than people.";
    private readonly ServerClient _server;
    private readonly AccessEntry? _original;
    private int _searches;

    /// <param name="entry">What to change, or null to add one.</param>
    public AccessWindow(AccessEntry? entry, Role[] roles, ServerClient server)
    {
        InitializeComponent();
        (_original, _server) = (entry, server);
        Title = entry is null ? "Give access" : $"Change the role of {Friendly.Account(entry.Name)}";
        SearchText.Text = StartText;
        if (entry is not null) SearchPanel.Visibility = Visibility.Collapsed;
        RoleList.ItemsSource = roles;
        // Not Admin, so nobody gets more than they need by accident.
        RoleList.SelectedItem = roles.FirstOrDefault(r => r.Id == (entry?.RoleId ?? Role.Operator.Id));
        Loaded += (_, _) => (entry is null ? AccountSearch : (Control)RoleList).Focus();
        OnChanged(this, new());
    }

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        if (SaveButton is null) return; // Still loading.
        ErrorText.Text = "";
        var role = RoleList.SelectedItem as Role;
        RoleText.Text = role is null ? "" : string.Join(" ", new[] { role.Describe() }
            .Concat(role.Permissions.Contains(Permission.Packages) || role.Permissions.Contains(Permission.Sequences) || role.Permissions.Contains(Permission.Access)
                ? ["That's close to full control of every PC the server can reach."] : Array.Empty<string>()));
        SaveButton.IsEnabled = role is not null && (_original is not null || AccountList.SelectedItem is AccountMatch);
    }

    private async void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        var search = ++_searches;
        await Task.Delay(250); // Waits for a pause in typing.
        if (search != _searches) return;
        var text = AccountSearch.Text.Trim();
        AccountMatch[] found = [];
        var status = StartText;
        if (text != "")
        {
            try
            {
                found = await _server.FindAccountsAsync(text);
                status = found.Length == 0 ? "No matches." : found.Length >= 50 ? "Showing the first 50. Type more to narrow it down." : "";
            }
            catch (ServerException ex)
            {
                status = ex.Message;
            }
            if (search != _searches) return; // The text has changed since.
        }
        AccountList.ItemsSource = found;
        if (found.Length == 1) AccountList.SelectedIndex = 0;
        SearchText.Text = status;
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (RoleList.SelectedItem is not Role role) return;
        var entry = _original ?? (AccountList.SelectedItem is AccountMatch match ? new(match.Sid, match.Account, match.IsGroup, "") : null);
        if (entry is null) return;
        SaveButton.IsEnabled = false;
        try
        {
            await _server.SaveAccessAsync(entry with { RoleId = role.Id });
            if (IsVisible) DialogResult = true;
        }
        catch (ServerException ex)
        {
            ErrorText.Text = ex.Message;
            SaveButton.IsEnabled = true;
        }
    }
}
