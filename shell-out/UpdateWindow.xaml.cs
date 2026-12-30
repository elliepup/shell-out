using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using ShellOut.Core;

namespace shell_out;

/// <summary>
/// Downloads and verifies an installer, then waits for approval before using it.
/// Works for updates, and for new packages that don't have an installer yet.
/// <see cref="Package"/> holds the updated package if the dialog returns true.
/// </summary>
public partial class UpdateWindow : Window
{
    private readonly InstallerDownloader _downloader;
    private readonly string _folder;
    private readonly CancellationTokenSource _cancel = new();
    private AppRelease? _release;
    private string? _downloaded;

    public UpdateWindow(Package package, InstallerDownloader downloader, string folder)
    {
        InitializeComponent();
        Package = package;
        _downloader = downloader;
        _folder = folder;
        Title = $"{(IsNew ? "Get" : "Update")} {package.Name}";
        VersionText.Text = package.Name;
    }

    public Package Package { get; private set; }

    private bool IsNew => Package.InstallerPath == "";

    private AppInstaller? Installer => InstallerList.SelectedItem as AppInstaller;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        ShowStatus("Getting the details…");
        try
        {
            _release = await _downloader.GetLatestAsync(Package, _cancel.Token);
            VersionText.Text = IsNew
                ? $"{Package.Name} {_release.Version}"
                : $"{Package.Name}: {(Package.Version == "" ? "unknown version" : Package.Version)} to {_release.Version}";
            var checks = Package.Checks.Count(c => AppRelease.FollowsVersion(c, Package));
            ChecksText.Text = checks == 0 ? "" : $"{checks} of this package's checks will look for {_release.Version} instead.";
            Choices.IsEnabled = true;
            InstallerList.ItemsSource = _release.Installers;
            InstallerList.SelectedItem = _release.FindClosest(Package);
        }
        catch (CatalogException ex)
        {
            ShowStatus(ex.Message);
        }
        catch (OperationCanceledException)
        {
            // The window was closed.
        }
    }

    private void OnInstallerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Installer is not { } installer) return;
        _downloaded = null;
        UrlText.Text = $"From {installer.Url}";
        OptionsBox.Text = AppRelease.GetOptions(Package, installer);
        ActionButton.Content = "_Download";
        ActionButton.IsEnabled = true;
        ShowStatus(IsNew ? "" : "Nothing changes until you approve the download.");
    }

    private async void OnAction(object sender, RoutedEventArgs e)
    {
        if (_release is null || Installer is not { } installer) return;
        if (_downloaded is null)
        {
            await DownloadAsync(_release, installer);
            return;
        }
        if (!installer.IsMsi && OptionsBox.Text.Trim() == "" && MessageBox.Show(this,
                "This EXE has no silent option. If it shows a window, nobody will see it, and the deployment " +
                "will wait until it times out.\n\nUse it anyway?",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        Package = _release.ApplyTo(Package, installer, _downloaded, OptionsBox.Text.Trim());
        DialogResult = true;
    }

    private async Task DownloadAsync(AppRelease release, AppInstaller installer)
    {
        Choices.IsEnabled = ActionButton.IsEnabled = false;
        (Progress.Value, Progress.Visibility) = (0, Visibility.Visible);
        ShowStatus("Downloading…");
        try
        {
            var path = await _downloader.DownloadAsync(release, installer, _folder,
                new Progress<double>(value => Progress.Value = value), _cancel.Token);
            // Checking signatures reads the whole file, and the current one may be on a slow share.
            var (signer, oldSigner, fileVersion) = await Task.Run(() => (InstallerSignature.GetSigner(path),
                InstallerSignature.GetSigner(Package.InstallerPath), InstallerType.ReadVersion(path)));
            _downloaded = path;
            ActionButton.Content = IsNew ? "_Use installer" : "_Update package";
            ShowStatus(installer.Sha256 is not null
                ? $"Downloaded, and it matches the hash winget published. {DescribeSigner(signer, oldSigner)}"
                : $"Downloaded. {DescribeSigner(signer, oldSigner)} {DescribeWebDownload(signer, release.Version, fileVersion)}");
        }
        catch (CatalogException ex)
        {
            ShowStatus(ex.Message);
        }
        catch (OperationCanceledException)
        {
            return; // The window was closed.
        }
        Progress.Visibility = Visibility.Hidden;
        Choices.IsEnabled = ActionButton.IsEnabled = true;
    }

    private static string DescribeSigner(string? signer, string? oldSigner)
    {
        if (oldSigner is not null && signer != oldSigner)
            return $"Be careful: the current installer is signed by {oldSigner}, but this one is "
                + (signer is null ? "not signed." : $"signed by {signer}.");
        return signer is null ? "It isn't signed, so its publisher can't be confirmed." : $"Signed by {signer}.";
    }

    /// <summary>A page has no hash to compare with, so point out anything that looks off.</summary>
    private static string DescribeWebDownload(string? signer, string version, string? fileVersion) =>
        (signer is null ? "There's no published hash either, so only use it if you trust the site. " : "")
        + (fileVersion is not null && VersionNumber.IsValid(version) && VersionNumber.Compare(fileVersion, version) != 0
            ? $"The file says it's version {fileVersion}, but the page says {version}."
            : "");

    private void ShowStatus(string text)
    {
        StatusText.Text = text;
        UIElementAutomationPeer.CreatePeerForElement(StatusText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OnClosed(object? sender, EventArgs e) => _cancel.Cancel();
}
