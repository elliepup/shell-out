using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using Microsoft.Win32;
using ShellOut.Core;

namespace shell_out;

/// <summary>Adds or edits a package. <see cref="Package"/> holds the saved package if the dialog returns true.</summary>
public partial class PackageWindow : AppWindow
{
    private ObservableCollection<Check> _checks;

    private readonly ServerClient _server;
    private readonly CancellationTokenSource _cancel = new();
    private WebRule? _web;
    private string _webVersion = "";
    /// <summary>An installer the server already has, so it doesn't need to be uploaded.</summary>
    private string _serverPath;
    private (string Local, string Server)? _uploaded;

    /// <param name="groups">Groups to suggest.</param>
    /// <param name="newInstaller">An installer on this PC to start with.</param>
    public PackageWindow(Package package, ServerClient server, IEnumerable<string> groups, string? newInstaller = null)
    {
        InitializeComponent();
        _server = server;
        _serverPath = package.InstallerPath;
        Package = package;
        Title = package.Id == 0 ? "Add package" : "Edit package";
        (NameBox.Text, OptionsBox.Text, InstallerBox.Text) = (package.Name, package.Arguments, newInstaller ?? package.InstallerPath);
        GroupBox.ItemsSource = groups;
        GroupBox.Text = package.Group;
        ShowOptionsHint();
        CodesBox.Text = string.Join(", ", package.SuccessCodes);
        (VersionBox.Text, WingetBox.Text) = (package.Version, package.WingetId);
        UseWebPage(package.Web, package.WebVersion);
        CheckList.ItemsSource = _checks = [.. package.Checks];
        CheckList.SelectedIndex = 0;
        NameBox.SelectAll();
        if (newInstaller is not null) Loaded += async (_, _) => await SuggestDetailsAsync(newInstaller);
    }

    public Package Package { get; private set; }

    private async void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Installers (*.msi;*.exe)|*.msi;*.exe" };
        if (dialog.ShowDialog(this) != true) return;
        InstallerBox.Text = dialog.FileName;
        if (NameBox.Text.Trim() == "") NameBox.Text = Path.GetFileNameWithoutExtension(dialog.FileName);
        await SuggestDetailsAsync(dialog.FileName);
    }

    /// <summary>Finds an app, downloads its installer, and fills in everything we know about it.</summary>
    private void OnGetFromWinget(object sender, RoutedEventArgs e)
    {
        var search = new WingetWindow(_server, NameBox.Text.Trim()) { Owner = this };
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
        var download = new UpdateWindow(draft, _server) { Owner = this };
        if (download.ShowDialog() != true) return;

        var result = download.Package;
        _serverPath = result.InstallerPath;
        (NameBox.Text, InstallerBox.Text, OptionsBox.Text) = (result.Name, result.InstallerPath, result.Arguments);
        (VersionBox.Text, WingetBox.Text) = (result.Version, result.WingetId);
        CodesBox.Text = string.Join(", ", result.SuccessCodes);
        CheckList.ItemsSource = _checks = [.. result.Checks];
        CheckList.SelectedIndex = 0;
        ErrorText.Text = "";
    }

    private void OnFindWinget(object sender, RoutedEventArgs e)
    {
        var dialog = new WingetWindow(_server, NameBox.Text.Trim()) { Owner = this };
        if (dialog.ShowDialog() == true) WingetBox.Text = dialog.Selected!.Id;
    }

    private void OnWebPage(object sender, RoutedEventArgs e)
    {
        var dialog = new WebRuleWindow(_web, _server) { Owner = this };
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
    private async Task SuggestDetailsAsync(string path)
    {
        SuggestOptions(path);
        VersionBox.Text = InstallerType.ReadVersion(path) ?? "";
        if (WingetBox.Text.Trim() != "" || _web is not null || !InstallerType.IsMsi(path)) return;
        try
        {
            var match = await _server.MatchMsiAsync(MsiInfo.Read(path), _cancel.Token);
            // Things may have changed while waiting.
            if (match is not null && WingetBox.Text.Trim() == "" && _web is null && InstallerBox.Text == path)
                WingetBox.Text = match.Id;
        }
        catch (Exception ex) when (ex is Win32Exception or ServerException or OperationCanceledException)
        {
            // Only a suggestion, so it can stay blank.
        }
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
        MessageWindow.Ask(this, "Save without a silent option?",
            "If this EXE shows a window, nobody will see it, and the deployment will wait until it times out.", "Save anyway");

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

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var path = InstallerBox.Text.Trim().Trim('"');
        var isOnServer = path != "" && path.Equals(_serverPath, StringComparison.OrdinalIgnoreCase);

        if (name == "") ShowError("Enter a name.", NameBox);
        else if (!InstallerType.IsSupported(path)) ShowError("Choose an MSI or EXE file.", InstallerBox);
        else if (!isOnServer && (!Path.IsPathFullyQualified(path) || !File.Exists(path)))
            ShowError("Couldn't find that installer.", InstallerBox);
        else if (!TryParseCodes(CodesBox.Text, out var codes)) ShowError("Success codes must be numbers, such as 5, 100.", CodesBox);
        else if (VersionBox.Text.Trim() != "" && !VersionNumber.IsValid(VersionBox.Text))
            ShowError("Enter a version number, such as 3.0.21.", VersionBox);
        else if (!ConfirmNoOptions(path)) OptionsBox.Focus();
        else
        {
            await SaveAsync(path, isOnServer, Package with
            {
                Name = name,
                Group = GroupBox.Text.Trim(),
                Arguments = OptionsBox.Text.Trim(),
                Version = VersionBox.Text.Trim(),
                WingetId = WingetBox.Text.Trim(),
                Web = _web,
                WebVersion = _webVersion,
                SuccessCodes = codes,
                Checks = [.. _checks]
            });
        }
    }

    private async Task SaveAsync(string path, bool isOnServer, Package package)
    {
        Fields.IsEnabled = SaveButton.IsEnabled = false;
        ErrorText.Text = "";
        try
        {
            var installer = isOnServer ? path : await SendInstallerAsync(path);
            var saved = await _server.SavePackageAsync(package with { InstallerPath = installer }, _cancel.Token);
            if (_cancel.IsCancellationRequested) return;
            Package = saved;
            DialogResult = true;
        }
        catch (ServerException ex)
        {
            Fields.IsEnabled = SaveButton.IsEnabled = true;
            ShowError(ex.Message, null);
        }
        catch (OperationCanceledException)
        {
            // The window was closed.
        }
        finally
        {
            Progress.Visibility = Visibility.Hidden;
        }
    }

    /// <summary>Copies an installer from this PC to the server. Ones on a network share stay there.</summary>
    /// <returns>The path the server should use.</returns>
    private async Task<string> SendInstallerAsync(string path)
    {
        path = NetworkPath.ToUnc(path);
        if (path.StartsWith(@"\\")) return path;
        // Don't send it again if only the save failed.
        if (_uploaded is { } uploaded && uploaded.Local == path) return uploaded.Server;
        (Progress.Value, Progress.Visibility) = (0, Visibility.Visible);
        var result = await _server.UploadAsync(path, new Progress<double>(value => Progress.Value = value), _cancel.Token);
        _uploaded = (path, result);
        return result;
    }

    private void ShowError(string message, TextBox? field)
    {
        ErrorText.Text = message;
        field?.Focus();
        UIElementAutomationPeer.CreatePeerForElement(ErrorText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OnClosed(object? sender, EventArgs e) => _cancel.Cancel();
}
