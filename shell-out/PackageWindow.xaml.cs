using System.Collections.ObjectModel;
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
    private readonly ObservableCollection<Check> _checks;

    public PackageWindow(Package package)
    {
        InitializeComponent();
        Package = package;
        Title = package.Id == 0 ? "Add package" : "Edit package";
        (NameBox.Text, InstallerBox.Text, OptionsBox.Text) = (package.Name, package.MsiPath, package.Arguments);
        CheckList.ItemsSource = _checks = [.. package.Checks];
        CheckList.SelectedIndex = 0;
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

    private void OnAddCheck(object sender, RoutedEventArgs e)
    {
        var dialog = new CheckWindow(new Check()) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        _checks.Add(dialog.Check);
        CheckList.SelectedItem = dialog.Check;
    }

    private void OnEditCheck(object sender, RoutedEventArgs e)
    {
        var index = CheckList.SelectedIndex;
        if (index < 0) return;
        var dialog = new CheckWindow(_checks[index]) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        _checks[index] = dialog.Check;
        CheckList.SelectedIndex = index;
    }

    private void OnRemoveCheck(object sender, RoutedEventArgs e)
    {
        var index = CheckList.SelectedIndex;
        if (index < 0) return;
        _checks.RemoveAt(index);
        CheckList.SelectedIndex = Math.Min(index, _checks.Count - 1);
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
            Package = Package with { Name = name, MsiPath = NetworkPath.ToUnc(path), Arguments = OptionsBox.Text.Trim(), Checks = [.. _checks] };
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
