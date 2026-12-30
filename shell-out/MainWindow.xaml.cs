using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using ShellOut.Core;

namespace shell_out;

public partial class MainWindow : AppWindow
{
    private readonly MainViewModel _model;
    private readonly CancellationTokenSource _closed = new();

    private readonly Func<string, ServerClient> _createClient;
    private readonly string _settingsPath;
    private AppSettings _settings;

    public MainWindow(MainViewModel model, Func<string, ServerClient> createClient, string settingsPath)
    {
        InitializeComponent();
        (_createClient, _settingsPath) = (createClient, settingsPath);
        DataContext = _model = model;
        _settings = AppSettings.Read(settingsPath);
        foreach (var choice in AppearanceChoices.Children.OfType<RadioButton>())
            choice.IsChecked = (Appearance)choice.Tag == _settings.Appearance;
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
        SaveSettings(_settings with { Server = dialog.Client!.Computer });
    }

    private void OnAppearanceChosen(object sender, RoutedEventArgs e)
    {
        var appearance = (Appearance)((RadioButton)sender).Tag;
        if (appearance == _settings.Appearance) return; // Showing the current choice.
        Theme.Choose(Application.Current, appearance);
        SaveSettings(_settings with { Appearance = appearance });
    }

    private void SaveSettings(AppSettings settings)
    {
        _settings = settings;
        try
        {
            settings.Save(_settingsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageWindow.Tell(this, "That won't be remembered", $"It works for now, but couldn't be saved for next time: {ex.Message}");
        }
    }

    private async void OnOptionChosen(object sender, SelectionChangedEventArgs e)
    {
        var list = (ComboBox)sender;
        if (list.SelectedValue is not int value) return;
        var options = list == ParallelList ? _model.Options with { MaxParallel = value }
            : list == TimeoutList ? _model.Options with { TimeoutMinutes = value }
            : _model.Options with { UpdateCheckHours = value };
        if (options != _model.Options) await TryAsync(() => _model.SaveOptionsAsync(options));
    }

    private async void OnCheckUpdates(object sender, RoutedEventArgs e) => await TryAsync(_model.CheckForUpdatesAsync);

    private async void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (_model.SelectedRow is not PackageRow { Package: var package }) return;
        var dialog = new UpdateWindow(package, _model.Server) { Owner = this };
        if (dialog.ShowDialog() == true)
            await TryAsync(async () =>
            {
                await _model.Server.SavePackageAsync(dialog.Package);
                await _model.ShowSavedAsync(ItemKind.Package, package.Id);
            });
    }

    private async void OnDeploy(object sender, RoutedEventArgs e) => await TryAsync(_model.DeployAsync);

    private async void OnSchedule(object sender, RoutedEventArgs e)
    {
        if (!_model.CanSchedule) return;
        var dialog = new ScheduleWindow(_model.SelectedRow!, BatchDeployer.ParseComputers(_model.Computers), _model.Force,
            _model.Server) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        await _model.RefreshAsync();
        Tabs.SelectedItem = ScheduledTab; // Shows that it worked.
    }

    private async void OnRemoveSchedule(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ScheduleRow { Schedule: var schedule }) return;
        var goAhead = schedule.State switch
        {
            ScheduleState.Ended => true, // Nothing to lose.
            ScheduleState.Running => MessageWindow.Ask(this, "Cancel this deployment?",
                $"{schedule.Name} is being deployed now.", "Cancel deployment"),
            _ => MessageWindow.Ask(this, "Remove this schedule?", $"{schedule.Name} won't be deployed.", "Remove")
        };
        if (goAhead)
            await TryAsync(() => _model.RemoveScheduleAsync(schedule));
    }

    private async void OnRetry(object sender, RoutedEventArgs e) => await TryAsync(_model.RetryAsync);

    private async void OnCancel(object sender, RoutedEventArgs e) => await TryAsync(_model.CancelAsync);

    private async void OnAdd(object sender, RoutedEventArgs e) => await EditPackageAsync(new Package(0, "", "", ""), null);

    private async void OnEdit(object sender, RoutedEventArgs e)
    {
        if (_model.SelectedRow is PackageRow { Package: var package }) await EditPackageAsync(package, null);
        else if (_model.SelectedRow is SequenceRow { Sequence: var sequence }) await EditSequenceAsync(sequence);
    }

    private async void OnAddSequence(object sender, RoutedEventArgs e) => await EditSequenceAsync(new(0, "", []));

    private async Task EditSequenceAsync(Sequence sequence)
    {
        var dialog = new SequenceWindow(sequence, _model.Items.OfType<PackageRow>().Select(r => r.Package), _model.Server) { Owner = this };
        if (dialog.ShowDialog() == true) await _model.ShowSavedAsync(ItemKind.Sequence, dialog.Sequence.Id);
    }

    private void OnShowChange(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ChangeRow { Details: { } details } change)
            new LogWindow($"{change.Account}, {change.AtExactly}", details) { Owner = this, Title = change.Subject }.Show();
    }

    /// <param name="newInstaller">An installer on this PC to start with.</param>
    private async Task EditPackageAsync(Package package, string? newInstaller)
    {
        var dialog = new PackageWindow(package, _model.Server, newInstaller) { Owner = this };
        if (dialog.ShowDialog() == true) await _model.ShowSavedAsync(ItemKind.Package, dialog.Package.Id);
    }

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        if (_model.SelectedRow is not { } item) return;
        var kept = item is SequenceRow ? "Its deployment history will be kept, and its scripts will be listed on the Changes page."
            : "Its installer file and deployment history will be kept.";
        if (MessageWindow.Ask(this, $"Remove {item.Name}?", kept, "Remove"))
            await TryAsync(() => _model.DeleteAsync(item));
    }

    private async Task TryAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (ServerException ex)
        {
            MessageWindow.Tell(this, "That didn't work", ex.Message);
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
        await OpenLogAsync((sender as FrameworkElement)?.DataContext switch
        {
            TargetRow target => target.LogPath,
            HistoryRow entry => entry.LogPath,
            _ => null
        });

    private async Task OpenLogAsync(string? path)
    {
        if (path is null) return;
        await TryAsync(async () => new LogWindow(path, await _model.Server.GetLogAsync(path)) { Owner = this }.Show());
    }
}
