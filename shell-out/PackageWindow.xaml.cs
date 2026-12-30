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
        (NameBox.Text, OptionsBox.Text, InstallerBox.Text) = (package.Name, package.Arguments, package.InstallerPath);
        ShowOptionsHint();
        CodesBox.Text = string.Join(", ", package.SuccessCodes);
        if (package.Id == 0 && package.InstallerPath != "") SuggestOptions(package.InstallerPath);
        CheckList.ItemsSource = _checks = [.. package.Checks];
        CheckList.SelectedIndex = 0;
        NameBox.SelectAll();
    }

    public Package Package { get; private set; }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Installers (*.msi;*.exe)|*.msi;*.exe" };
        if (dialog.ShowDialog(this) != true) return;
        InstallerBox.Text = dialog.FileName;
        if (NameBox.Text.Trim() == "") NameBox.Text = Path.GetFileNameWithoutExtension(dialog.FileName);
        SuggestOptions(dialog.FileName);
    }

    private void OnInstallerChanged(object sender, TextChangedEventArgs e) => ShowOptionsHint();

    private void ShowOptionsHint() =>
        OptionsHint.Text = InstallerBox.Text.Trim().Trim('"').EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? "EXE installers need a silent option. Common ones are /S, /quiet, and /VERYSILENT."
            : "Optional for an MSI, which already installs silently. For example: ALLUSERS=1.";

    /// <summary>Fills in the silent option if we recognize the installer. Never replaces what's there.</summary>
    private void SuggestOptions(string path)
    {
        if (OptionsBox.Text.Trim() != "" || InstallerType.Detect(path) is not { } type) return;
        OptionsBox.Text = type.SilentOptions;
        OptionsHint.Text = $"Recognized as {type.Name}, so its usual silent option was filled in.";
    }

    private static bool TryParseCodes(string text, out int[] codes)
    {
        var parts = text.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries);
        codes = [.. parts.Select(p => int.TryParse(p, out var code) ? code : (int?)null).OfType<int>()];
        return codes.Length == parts.Length;
    }

    /// <summary>The installer runs where nobody can see it, so a window would leave it waiting.</summary>
    private bool ConfirmNoOptions(string path) =>
        InstallerType.IsMsi(path) || OptionsBox.Text.Trim() != "" ||
        MessageBox.Show(this,
            "This EXE has no silent option. If it shows a window, nobody will see it, and the deployment " +
            "will wait until it times out.\n\nSave anyway?",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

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
        else if (!InstallerType.IsSupported(path)) ShowError("Choose an MSI or EXE file.", InstallerBox);
        else if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) ShowError("Couldn't find that installer.", InstallerBox);
        else if (!TryParseCodes(CodesBox.Text, out var codes)) ShowError("Success codes must be numbers, such as 5, 100.", CodesBox);
        else if (!ConfirmNoOptions(path)) OptionsBox.Focus();
        else
        {
            Package = Package with
            {
                Name = name,
                InstallerPath = NetworkPath.ToUnc(path),
                Arguments = OptionsBox.Text.Trim(),
                SuccessCodes = codes,
                Checks = [.. _checks]
            };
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
