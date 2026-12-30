using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using ShellOut.Core;

namespace shell_out;

public partial class MainWindow : Window
{
    private readonly MainViewModel _model;
    private readonly CancellationTokenSource _closed = new();

    private readonly Func<string, ServerClient> _createClient;
    private readonly string _settingsPath;

    public MainWindow(MainViewModel model, Func<string, ServerClient> createClient, string settingsPath)
    {
        InitializeComponent();
        (_createClient, _settingsPath) = (createClient, settingsPath);
        DataContext = _model = model;
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Summary))
                UIElementAutomationPeer.CreatePeerForElement(SummaryText)
                    ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await _model.WatchAsync(_closed.Token);

    /// <summary>Deployments keep going on the server.</summary>
    private void OnClosed(object? sender, EventArgs e) => _closed.Cancel();

    private async void OnChooseServer(object sender, RoutedEventArgs e)
    {
        var dialog = new ServerWindow(_model.Server.Computer, _createClient) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        await _model.UseServerAsync(dialog.Client!);
        try
        {
            new AppSettings(dialog.Client!.Computer).Save(_settingsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Connected, but the choice couldn't be saved for next time: {ex.Message}", Title,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnCheckUpdates(object sender, RoutedEventArgs e) => await TryAsync(_model.CheckForUpdatesAsync);

    private async void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (_model.SelectedPackage is not { } package) return;
        var dialog = new UpdateWindow(package, _model.Server) { Owner = this };
        if (dialog.ShowDialog() == true)
            await TryAsync(async () => await _model.ShowSavedAsync(await _model.Server.SavePackageAsync(dialog.Package)));
    }

    private async void OnDeploy(object sender, RoutedEventArgs e) => await TryAsync(_model.DeployAsync);

    private async void OnSchedule(object sender, RoutedEventArgs e)
    {
        if (!_model.CanSchedule) return;
        var dialog = new ScheduleWindow(_model.SelectedPackage!, BatchDeployer.ParseComputers(_model.Computers), _model.Force,
            _model.Server) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        await _model.RefreshAsync();
        Tabs.SelectedItem = ScheduledTab; // Shows that it worked.
    }

    private async void OnRemoveSchedule(object sender, RoutedEventArgs e)
    {
        if (_model.SelectedSchedule is not { Schedule: var schedule }) return;
        var question = schedule.State switch
        {
            ScheduleState.Ended => null, // Nothing to lose.
            ScheduleState.Running => $"{schedule.PackageName} is being deployed now. Cancel it?",
            _ => $"Remove the scheduled deployment of {schedule.PackageName}?"
        };
        if (question is null || MessageBox.Show(this, question, Title, MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) == MessageBoxResult.Yes)
            await TryAsync(() => _model.RemoveScheduleAsync(schedule));
    }

    private async void OnRetry(object sender, RoutedEventArgs e) => await TryAsync(_model.RetryAsync);

    private async void OnCancel(object sender, RoutedEventArgs e) => await TryAsync(_model.CancelAsync);

    private async void OnAdd(object sender, RoutedEventArgs e) => await EditPackageAsync(new Package(0, "", "", ""), null);

    private async void OnEdit(object sender, RoutedEventArgs e)
    {
        if (_model.SelectedPackage is { } package) await EditPackageAsync(package, null);
    }

    /// <param name="newInstaller">An installer on this PC to start with.</param>
    private async Task EditPackageAsync(Package package, string? newInstaller)
    {
        var dialog = new PackageWindow(package, _model.Server, newInstaller) { Owner = this };
        if (dialog.ShowDialog() == true) await _model.ShowSavedAsync(dialog.Package);
    }

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        if (_model.SelectedPackage is not { } package) return;
        var answer = MessageBox.Show(this,
            $"Remove {package.Name}? Its installer file and deployment history will be kept.",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) await TryAsync(() => _model.DeletePackageAsync(package));
    }

    private async Task TryAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (ServerException ex)
        {
            MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        // Leave text dragged into the computers box alone.
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = DroppedInstaller(e) is null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (DroppedInstaller(e) is { } path)
            await EditPackageAsync(new Package(0, Path.GetFileNameWithoutExtension(path), "", ""), path);
    }

    private string? DroppedInstaller(DragEventArgs e) =>
        _model.IsConnected && e.Data.GetData(DataFormats.FileDrop) is string[] and [var path]
        && InstallerType.IsSupported(path) ? path : null;

    private async void OnOpenLog(object sender, RoutedEventArgs e) =>
        await OpenLogAsync(((sender as FrameworkElement)?.DataContext as TargetRow)?.LogPath);

    private async void OnOpenHistoryLog(object sender, RoutedEventArgs e) =>
        await OpenLogAsync((HistoryList.SelectedItem as HistoryRow)?.LogPath);

    private async Task OpenLogAsync(string? path)
    {
        if (path is null) return;
        await TryAsync(async () => new LogWindow(path, await _model.Server.GetLogAsync(path)) { Owner = this }.Show());
    }
}
