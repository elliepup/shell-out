using System.Windows;
using ShellOut.Core;

namespace shell_out;

/// <summary>Adds or edits a custom role. It has been saved if the dialog returns true.</summary>
public partial class RoleWindow : AppWindow
{
    private readonly ServerClient _server;
    private readonly Role _original;
    private readonly PermissionChoice[] _choices;

    public sealed class PermissionChoice(Permission permission, bool isAllowed)
    {
        public Permission Permission => permission;
        public string Text { get; } = Role.Describe(permission);
        public string? Warning { get; } = Role.GetWarning(permission);
        public bool IsAllowed { get; set; } = isAllowed;
    }

    public RoleWindow(Role role, ServerClient server)
    {
        InitializeComponent();
        (_original, _server) = (role, server);
        Title = role.Id == "" ? "Add role" : "Edit role";
        NameBox.Text = role.Name;
        PermissionList.ItemsSource = _choices = [.. Enum.GetValues<Permission>().Select(p => new PermissionChoice(p, role.Permissions.Contains(p)))];
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        SaveButton.IsEnabled = false;
        ErrorText.Text = "";
        try
        {
            await _server.SaveRoleAsync(_original with
            {
                Name = NameBox.Text, Permissions = [.. _choices.Where(c => c.IsAllowed).Select(c => c.Permission)]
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
