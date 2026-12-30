using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using Microsoft.Win32;
using ShellOut.Core;

namespace shell_out;

/// <summary>Adds or edits a package. <see cref="Package"/> holds the result if the dialog returns true.</summary>
public partial class PackageWindow : Window
{
    public PackageWindow(Package package)
    {
        InitializeComponent();
        Package = package;
        Title = package.Id == 0 ? "Add package" : "Edit package";
        (NameBox.Text, InstallerBox.Text, OptionsBox.Text) = (package.Name, package.MsiPath, package.Arguments);
        NameBox.SelectAll();
    }

    public Package Package { get; private set; }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Windows Installer packages (*.msi)|*.msi" };
        if (dialog.ShowDialog(this) != true) return;
        InstallerBox.Text = dialog.FileName;
        if (NameBox.Text.Trim() == "") NameBox.Text = Path.GetFileNameWithoutExtension(dialog.FileName);
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var path = InstallerBox.Text.Trim().Trim('"');

        if (name == "") ShowError("Enter a name.", NameBox);
        else if (!path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)) ShowError("Choose an MSI file.", InstallerBox);
        else if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) ShowError("Couldn't find that installer.", InstallerBox);
        else
        {
            Package = Package with { Name = name, MsiPath = NetworkPath.ToUnc(path), Arguments = OptionsBox.Text.Trim() };
            DialogResult = true;
        }
    }

    private void ShowError(string message, TextBox field)
    {
        ErrorText.Text = message;
        field.Focus();
        UIElementAutomationPeer.CreatePeerForElement(ErrorText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
