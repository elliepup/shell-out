using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using ShellOut.Core;

namespace shell_out;

public partial class MainWindow : Window
{
    private readonly MainViewModel _model;

    public MainWindow(MainViewModel model)
    {
        InitializeComponent();
        DataContext = _model = model;
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Summary))
                UIElementAutomationPeer.CreatePeerForElement(SummaryText)
                    ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await _model.CheckForUpdatesIfDueAsync();

    private async void OnCheckUpdates(object sender, RoutedEventArgs e) => await _model.CheckForUpdatesAsync();

    private void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (_model.SelectedPackage is not { } package) return;
        var dialog = new UpdateWindow(package, _model.Downloader, InstallerDownloader.DefaultFolder) { Owner = this };
        if (dialog.ShowDialog() == true) _model.SavePackage(dialog.Package);
    }

    private async void OnDeploy(object sender, RoutedEventArgs e) => await _model.DeployAsync();

    private async void OnRetry(object sender, RoutedEventArgs e) => await _model.RetryAsync();

    private void OnCancel(object sender, RoutedEventArgs e) => _model.Cancel();

    private void OnAdd(object sender, RoutedEventArgs e) => EditPackage(new Package(0, "", "", ""));

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (_model.SelectedPackage is { } package) EditPackage(package);
    }

    private void EditPackage(Package package)
    {
        var dialog = new PackageWindow(package, _model.Catalog, _model.Downloader, InstallerDownloader.DefaultFolder) { Owner = this };
        if (dialog.ShowDialog() == true) _model.SavePackage(dialog.Package);
        else _model.ShowUpdates(); // The catalog may have been downloaded to search it.
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (_model.SelectedPackage is not { } package) return;
        var answer = MessageBox.Show(this,
            $"Remove {package.Name}? Its installer file and deployment history will be kept.",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) _model.DeletePackage(package);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        // Leave text dragged into the computers box alone.
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = DroppedInstaller(e) is null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (DroppedInstaller(e) is { } path)
            EditPackage(new Package(0, Path.GetFileNameWithoutExtension(path), path, ""));
    }

    private static string? DroppedInstaller(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] and [var path]
        && InstallerType.IsSupported(path) ? path : null;

    private void OnOpenLog(object sender, RoutedEventArgs e) =>
        OpenLog(((sender as FrameworkElement)?.DataContext as TargetRow)?.LogPath);

    private void OnOpenHistoryLog(object sender, RoutedEventArgs e) =>
        OpenLog((HistoryList.SelectedItem as HistoryRow)?.LogPath);

    private void OpenLog(string? path)
    {
        if (path is null) return;
        try
        {
            new LogWindow(path) { Owner = this }.Show();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Couldn't open the log: {ex.Message}", Title,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_model.IsRunning) return;
        var answer = MessageBox.Show(this,
            "Deployments are still running. If you close now, you won't see their results, " +
            "and temporary files may be left on the other PCs.\n\nClose anyway?",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        e.Cancel = answer != MessageBoxResult.Yes;
    }
}
