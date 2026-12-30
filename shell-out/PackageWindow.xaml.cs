using System.Collections.ObjectModel;
using System.ComponentModel;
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
    private ObservableCollection<Check> _checks;

    private readonly WingetCatalog _catalog;
    private readonly InstallerDownloader _downloader;
    private readonly string _downloadFolder;
    private WebRule? _web;
    private string _webVersion = "";

    /// <param name="downloadFolder">Where to keep installers downloaded from winget.</param>
    public PackageWindow(Package package, WingetCatalog catalog, InstallerDownloader downloader, string downloadFolder)
    {
        InitializeComponent();
        (_catalog, _downloader, _downloadFolder) = (catalog, downloader, downloadFolder);
        Package = package;
        Title = package.Id == 0 ? "Add package" : "Edit package";
        (NameBox.Text, OptionsBox.Text, InstallerBox.Text) = (package.Name, package.Arguments, package.InstallerPath);
        ShowOptionsHint();
        CodesBox.Text = string.Join(", ", package.SuccessCodes);
        (VersionBox.Text, WingetBox.Text) = (package.Version, package.WingetId);
        UseWebPage(package.Web, package.WebVersion);
        if (package.Id == 0 && package.InstallerPath != "") SuggestDetails(package.InstallerPath);
        // Packages saved before versions were recorded.
        else if (package.Version == "") VersionBox.Text = InstallerType.ReadVersion(package.InstallerPath) ?? "";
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
        SuggestDetails(dialog.FileName);
    }

    /// <summary>Finds an app, downloads its installer, and fills in everything we know about it.</summary>
    private void OnGetFromWinget(object sender, RoutedEventArgs e)
    {
        var search = new WingetWindow(_catalog, NameBox.Text.Trim()) { Owner = this };
        if (search.ShowDialog() != true) return;

        TryParseCodes(CodesBox.Text, out var codes);
        var draft = Package with
        {
            Name = NameBox.Text.Trim() is { Length: > 0 } name ? name : search.Selected!.Name,
            InstallerPath = InstallerBox.Text.Trim().Trim('"'),
            Arguments = OptionsBox.Text.Trim(),
            Version = VersionBox.Text.Trim(),
            WingetId = search.Selected!.Id,
            Web = null,
            SuccessCodes = codes,
            Checks = [.. _checks]
        };
        var download = new UpdateWindow(draft, _downloader, _downloadFolder) { Owner = this };
        if (download.ShowDialog() != true) return;

        var result = download.Package;
        (NameBox.Text, InstallerBox.Text, OptionsBox.Text) = (result.Name, result.InstallerPath, result.Arguments);
        (VersionBox.Text, WingetBox.Text) = (result.Version, result.WingetId);
        CodesBox.Text = string.Join(", ", result.SuccessCodes);
        CheckList.ItemsSource = _checks = [.. result.Checks];
        CheckList.SelectedIndex = 0;
        ErrorText.Text = "";
    }

    private void OnFindWinget(object sender, RoutedEventArgs e)
    {
        var dialog = new WingetWindow(_catalog, NameBox.Text.Trim()) { Owner = this };
        if (dialog.ShowDialog() == true) WingetBox.Text = dialog.Selected!.Id;
    }

    private void OnWebPage(object sender, RoutedEventArgs e)
    {
        var dialog = new WebRuleWindow(_web, _downloader.Web) { Owner = this };
        if (dialog.ShowDialog() == true) UseWebPage(dialog.Rule, dialog.Version);
    }

    /// <summary>A package checks either winget or a page, so choosing one clears the other.</summary>
    private void UseWebPage(WebRule? rule, string version)
    {
        if (rule is not null) WingetBox.Text = "";
        (_web, _webVersion) = (rule, version);
        WebText.Text = rule is null ? "Not in winget? Use a web page instead." : $"Checks {rule.PageUrl}";
    }

    private void OnWingetChanged(object sender, TextChangedEventArgs e)
    {
        if (WingetBox.Text.Trim() != "") UseWebPage(null, "");
    }

    /// <summary>Fills in what we can learn from a newly chosen installer.</summary>
    private void SuggestDetails(string path)
    {
        SuggestOptions(path);
        VersionBox.Text = InstallerType.ReadVersion(path) ?? "";
        if (WingetBox.Text.Trim() != "" || _web is not null || !InstallerType.IsMsi(path)) return;
        try
        {
            WingetBox.Text = _catalog.FindByMsi(MsiInfo.Read(path))?.Id ?? "";
        }
        catch (Exception ex) when (ex is Win32Exception or CatalogException)
        {
            // Only a suggestion, so it can stay blank.
        }
    }

    /// <summary>Corrects the ID's capitalization, and rejects it if we know it doesn't exist.</summary>
    private bool TryGetWingetId(out string id)
    {
        id = WingetBox.Text.Trim();
        try
        {
            if (id == "" || _catalog.DownloadedAt is null) return true;
            if (_catalog.Find(id) is not { } match) return false;
            id = match.Id;
        }
        catch (CatalogException)
        {
            // Can't tell, so accept it.
        }
        return true;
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
        else if (VersionBox.Text.Trim() != "" && !VersionNumber.IsValid(VersionBox.Text))
            ShowError("Enter a version number, such as 3.0.21.", VersionBox);
        else if (!TryGetWingetId(out var wingetId))
            ShowError("Winget doesn't have an app with that ID. Use Find to look it up.", WingetBox);
        else if (!ConfirmNoOptions(path)) OptionsBox.Focus();
        else
        {
            Package = Package with
            {
                Name = name,
                InstallerPath = NetworkPath.ToUnc(path),
                Arguments = OptionsBox.Text.Trim(),
                Version = VersionBox.Text.Trim(),
                WingetId = wingetId,
                Web = _web,
                WebVersion = _webVersion,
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
