using System.Windows;

namespace shell_out;

/// <summary>Asks for a group's name. <see cref="Group"/> holds it if the dialog returns true.</summary>
public partial class GroupWindow : AppWindow
{
    public GroupWindow(string title, string hint, string group, IEnumerable<string> groups)
    {
        InitializeComponent();
        (Title, HintText.Text) = (title, hint);
        GroupBox.ItemsSource = groups;
        GroupBox.Text = group;
    }

    public string Group => GroupBox.Text.Trim();

    private void OnSave(object sender, RoutedEventArgs e) => DialogResult = true;
}
