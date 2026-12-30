using System.Windows;

namespace shell_out;

/// <summary>Shows exactly which PCs are in the chosen groups before deploying to them.</summary>
public partial class ConfirmDeployWindow : AppWindow
{
    public ConfirmDeployWindow(string item, string[] computers, bool force)
    {
        InitializeComponent();
        var count = Friendly.Count(computers.Length);
        Title = $"Deploy {item} to {count}?";
        MessageText.Text = "These are the PCs in the chosen groups right now, and any you typed."
            + (force ? " Packages are reinstalled on PCs that already have them." : "");
        ComputersBox.Text = string.Join(", ", computers);
        DeployButton.Content = $"_Deploy to {count}";
    }

    private void OnDeploy(object sender, RoutedEventArgs e) => DialogResult = true;
}
