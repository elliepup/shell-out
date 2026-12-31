using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using ShellOut.Core;

namespace shell_out;

/// <summary>A person or group that can use the server, worded for display.</summary>
public sealed class AccessRow(AccessEntry entry, Role? role)
{
    public AccessEntry Entry => entry;
    public string Name { get; } = Friendly.Account(entry.Name);
    public string Account => entry.Name;
    public string RoleName { get; } = role?.Name ?? "No role";
    public string RoleDescription { get; } = role?.Describe() ?? "Their role was removed, so they can't connect.";
}

/// <summary>A role, worded for display.</summary>
public sealed class RoleRow(Role role, int uses)
{
    public Role Role => role;
    public string Name => role.Name;
    public string Description { get; } = role.Describe();
    public string Uses { get; } = uses == 0 ? "Not used" : uses == 1 ? "Used once" : $"Used {uses} times";
    public bool IsCustom => !role.IsBuiltIn;
}

/// <summary>Who can use the server, for the page that shows and changes it.</summary>
/// <param name="getServer">The server in use now, since that can change.</param>
/// <param name="refresh">Loads everything again after a change.</param>
public sealed class AccessModel(Func<ServerClient> getServer, Func<Task> refresh)
{
    public ServerClient Server => getServer();
    public ObservableCollection<AccessRow> Entries { get; } = [];
    public ObservableCollection<RoleRow> Roles { get; } = [];

    public void Show(AccessState access)
    {
        Entries.Clear();
        foreach (var entry in access.Entries) Entries.Add(new(entry, access.Roles.FirstOrDefault(r => r.Id == entry.RoleId)));
        Roles.Clear();
        foreach (var role in access.Roles) Roles.Add(new(role, access.Entries.Count(e => e.RoleId == role.Id)));
    }

    public Task RefreshAsync() => refresh();
}

/// <summary>Lists and changes who has access. Its data context is an <see cref="AccessModel"/>.</summary>
public partial class AccessView : UserControl
{
    public AccessView() => InitializeComponent();

    private AccessModel Model => (AccessModel)DataContext;
    private Window Owner => Window.GetWindow(this)!;

    private async void OnAddAccess(object sender, RoutedEventArgs e) => await EditAccessAsync(null);

    private async void OnEditAccess(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is AccessRow { Entry: var entry }) await EditAccessAsync(entry);
    }

    private async Task EditAccessAsync(AccessEntry? entry)
    {
        var dialog = new AccessWindow(entry, [.. Model.Roles.Select(r => r.Role)], Model.Server) { Owner = Owner };
        if (dialog.ShowDialog() == true) await Model.RefreshAsync();
    }

    private async void OnRemoveAccess(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccessRow { Entry: var entry }) return;
        if (MessageWindow.Ask(Owner, $"Remove access for {entry.Name}?",
                "They can't use the server anymore, unless another entry includes them. Deployments they scheduled keep running.", "Remove"))
            await TryAsync(() => Model.Server.RemoveAccessAsync(entry.Sid));
    }

    private async void OnAddRole(object sender, RoutedEventArgs e) => await EditRoleAsync(new("", "", []));

    private async void OnEditRole(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RoleRow { IsCustom: true, Role: var role }) await EditRoleAsync(role);
    }

    private async Task EditRoleAsync(Role role)
    {
        if (new RoleWindow(role, Model.Server) { Owner = Owner }.ShowDialog() == true) await Model.RefreshAsync();
    }

    private async void OnRemoveRole(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not RoleRow { IsCustom: true, Role: var role }) return;
        if (MessageWindow.Ask(Owner, $"Remove the {role.Name} role?", "Nobody can be given it anymore.", "Remove"))
            await TryAsync(() => Model.Server.RemoveRoleAsync(role.Id));
    }

    private async Task TryAsync(Func<Task> change)
    {
        try
        {
            await change();
        }
        catch (ServerException ex)
        {
            MessageWindow.Tell(Owner, "That didn't work", ex.Message);
        }
        await Model.RefreshAsync();
    }
}
