using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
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
        // Lines up with the box below the button, because the button changes width as groups are chosen.
        // The size given here leaves out the 12 px margin for the shadow, but the position includes it.
        GroupsPopup.CustomPopupPlacementCallback = (popup, target, _) =>
        {
            var margin = popup.Width * 12 / 280;
            return [new(new(target.Width - popup.Width - margin, 0), PopupPrimaryAxis.Horizontal)];
        };
        _model.History.StartedOver += () => ScrollToTop(HistoryList);
        _model.Changes.StartedOver += () => ScrollToTop(ChangeList);
        _model.CollapsedGroupsChanged += groups => SaveSettings(_settings with { CollapsedGroups = groups });
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.ItemSearch)) FilterItems();
            // The page is about to disappear.
            if (e.PropertyName == nameof(MainViewModel.Allowed) && !_model.Allowed.Access && Tabs.SelectedItem == AccessTab) Tabs.SelectedIndex = 0;
            if (e.PropertyName == nameof(MainViewModel.Summary))
                UIElementAutomationPeer.CreatePeerForElement(SummaryText)
                    ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await _model.WatchAsync(_closed.Token);

    private void OnFilterItem(object sender, FilterEventArgs e) => e.Accepted = ((ItemRow)e.Item).Matches(_model.ItemSearch);

    private void FilterItems()
    {
        var selected = _model.SelectedRow;
        ((CollectionViewSource)Resources["GroupedItems"]).View.Refresh();
        // Keeps what's chosen if it's still listed, or else chooses the first match.
        _model.SelectedRow = selected is not null && ItemList.Items.Contains(selected) ? selected : ItemList.Items.OfType<ItemRow>().FirstOrDefault();
    }

    private static void ScrollToTop(ListBox list) =>
        (list.Template?.FindName("Scroller", list) as ScrollViewer)?.ScrollToTop();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control || !_model.IsConnected) return;
        var box = Tabs.SelectedItem == HistoryTab ? HistorySearch : Tabs.SelectedItem == ChangesTab ? ChangeSearch : ItemSearch;
        if (box == ItemSearch) Tabs.SelectedIndex = 0;
        // After the page is showing, if it wasn't.
        Dispatcher.BeginInvoke(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Input);
        e.Handled = true;
    }

    private void OnClearHistoryFilters(object sender, RoutedEventArgs e) => _model.History.ClearFilters();

    private void OnClearChangeFilters(object sender, RoutedEventArgs e) => _model.Changes.ClearFilters();

    private void OnMoreHistory(object sender, RoutedEventArgs e) => _model.History.ShowMore();

    private void OnMoreChanges(object sender, RoutedEventArgs e) => _model.Changes.ShowMore();

    private void OnSeeHistory(object sender, RoutedEventArgs e) => Tabs.SelectedItem = HistoryTab;

    private void OnItemMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var context = (e.OriginalSource as FrameworkElement)?.DataContext;
        e.Handled = context switch
        {
            ItemRow { ItemKind: ItemKind.Package } => !_model.Allowed.Packages,
            ItemRow => !_model.Allowed.Sequences,
            // Renaming a group moves everything in it.
            CollectionViewGroup group => group.Items.OfType<ItemRow>().Any(i => !(i.ItemKind == ItemKind.Package ? _model.Allowed.Packages : _model.Allowed.Sequences)),
            _ => false
        };
    }

    private async void OnAddAccess(object sender, RoutedEventArgs e) => await EditAccessAsync(null);

    private async void OnEditAccess(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is AccessRow { Entry: var entry }) await EditAccessAsync(entry);
    }

    private async Task EditAccessAsync(AccessEntry? entry)
    {
        var dialog = new AccessWindow(entry, [.. _model.RoleRows.Select(r => r.Role)], _model.Server) { Owner = this };
        if (dialog.ShowDialog() == true) await _model.RefreshAsync();
    }

    private async void OnRemoveAccess(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AccessRow { Entry: var entry }) return;
        if (MessageWindow.Ask(this, $"Remove access for {entry.Name}?",
                "They can't use the server anymore, unless another entry includes them. Deployments they scheduled keep running.", "Remove"))
            await TryAsync(() => _model.RemoveAccessAsync(entry));
    }

    private async void OnAddRole(object sender, RoutedEventArgs e) => await EditRoleAsync(new("", "", []));

    private async void OnEditRole(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RoleRow { IsCustom: true, Role: var role }) await EditRoleAsync(role);
    }

    private async Task EditRoleAsync(Role role)
    {
        if (new RoleWindow(role, _model.Server) { Owner = this }.ShowDialog() == true) await _model.RefreshAsync();
    }

    private async void OnRemoveRole(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not RoleRow { IsCustom: true, Role: var role }) return;
        if (MessageWindow.Ask(this, $"Remove the {role.Name} role?", "Nobody can be given it anymore.", "Remove"))
            await TryAsync(() => _model.RemoveRoleAsync(role));
    }

    private async void OnMoveToGroup(object sender, RoutedEventArgs e)
    {
        if (_model.SelectedRow is not { } item) return;
        var dialog = new GroupWindow($"Move {item.Name}", "Choose a group or type a new one. Leave it blank for no group.", item.Group,
            _model.GroupNames) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Group == item.Group) return;
        await TryAsync(async () =>
        {
            await _model.SetGroupAsync([item], dialog.Group);
            await _model.ShowSavedAsync(item.ItemKind, item.Id);
        });
    }

    private async void OnRenameGroup(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CollectionViewGroup { Name: GroupHeader { IsCustom: true } header }) return;
        var dialog = new GroupWindow($"Rename {header.Name}", "Leave it blank to remove the group. Nothing in it is deleted.", header.Name,
            []) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Group != header.Name)
            await TryAsync(() => _model.SetGroupAsync(_model.Items.Where(i => i.Group == header.Name), dialog.Group));
    }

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
            : list == InstallerDaysList ? _model.Options with { InstallerDays = value }
            : list == HistoryDaysList ? _model.Options with { HistoryDays = value }
            : list == LeftoverDaysList ? _model.Options with { LeftoverDays = value }
            : _model.Options with { UpdateCheckHours = value };
        var isShorter = IsShorter(options.HistoryDays, _model.Options.HistoryDays);
        if ((isShorter || IsShorter(options.InstallerDays, _model.Options.InstallerDays))
            && !MessageWindow.Ask(this, isShorter ? "Delete older history?" : "Delete unused files sooner?", isShorter
                ? $"The server will delete history and logs that are more than {value} days old, for everyone. This can't be undone."
                : $"The server will delete installers and folders that nothing has used for {value} days. This can't be undone.", "Delete"))
        {
            list.GetBindingExpression(System.Windows.Controls.Primitives.Selector.SelectedValueProperty)!.UpdateTarget();
            return;
        }
        if (options != _model.Options) await TryAsync(() => _model.SaveOptionsAsync(options));
    }

    /// <summary>Whether something will be kept for less time than before. 0 is forever.</summary>
    private static bool IsShorter(int days, int before) => days != 0 && (before == 0 || days < before);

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

    private async void OnDeploy(object sender, RoutedEventArgs e) => await TryAsync(() => _model.DeployAsync(
        (item, computers, force) => new ConfirmDeployWindow(item.Name, computers, force) { Owner = this }.ShowDialog() == true));

    private async void OnAddComputerGroup(object sender, RoutedEventArgs e)
    {
        GroupsButton.IsChecked = false;
        await EditComputerGroupAsync(new(0, "", []));
    }

    private void OnManageComputerGroups(object sender, RoutedEventArgs e)
    {
        GroupsButton.IsChecked = false;
        Tabs.SelectedItem = ComputersTab;
    }

    private async void OnEditComputerGroup(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ComputerGroupRow { Group: var group }) await EditComputerGroupAsync(group);
    }

    private async Task EditComputerGroupAsync(ComputerGroup group)
    {
        if (new ComputerGroupWindow(group, _model.Server) { Owner = this }.ShowDialog() == true) await _model.RefreshAsync();
    }

    private async void OnRemoveComputerGroup(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ComputerGroupRow { Group: var group }) return;
        if (MessageWindow.Ask(this, $"Remove {group.Name}?", group.Directory is null
                ? "Nothing on the PCs changes. The Changes page keeps a record of which ones were in it."
                : "Nothing changes on the PCs or in Active Directory.", "Remove"))
            await TryAsync(() => _model.DeleteComputerGroupAsync(group));
    }

    private void OnGroupsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        GroupsButton.IsChecked = false;
        GroupsButton.Focus();
        e.Handled = true;
    }

    private async void OnSchedule(object sender, RoutedEventArgs e)
    {
        if (!_model.CanSchedule) return;
        var dialog = new ScheduleWindow(_model.SelectedRow!, BatchDeployer.ParseComputers(_model.Computers),
            _model.ChosenGroups, _model.Force,
            _model.Server) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        await _model.RefreshAsync();
        Tabs.SelectedItem = ScheduledTab; // Shows that it worked.
    }

    private async void OnEditSchedule(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ScheduleRow { CanEdit: true, Schedule: var schedule }) return;
        var dialog = new ScheduleWindow(schedule, _model.ComputerGroups.Select(g => g.Group), _model.Server) { Owner = this };
        if (dialog.ShowDialog() == true) await _model.RefreshAsync();
    }

    private async void OnRemoveSchedule(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ScheduleRow { Schedule: var schedule }) return;
        var goAhead = schedule.State switch
        {
            ScheduleState.Ended => true, // Nothing to lose.
            ScheduleState.Running => MessageWindow.Ask(this, "Cancel this deployment?",
                $"{schedule.Name} is being deployed now.", "Cancel deployment"),
            _ => MessageWindow.Ask(this, "Remove this schedule?", schedule.Repeat is null ? $"{schedule.Name} won't be deployed."
                : $"{schedule.Name} won't be deployed on this schedule anymore. A deployment that has already started keeps going.", "Remove")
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
        var dialog = new SequenceWindow(sequence, _model.Items.OfType<PackageRow>().Select(r => r.Package),
            _model.GroupNames, _model.Server) { Owner = this };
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
        var dialog = new PackageWindow(package, _model.Server, _model.GroupNames, newInstaller) { Owner = this };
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
        if (_model.Allowed.Packages && DroppedInstaller(e) is { } path)
            await EditPackageAsync(new Package(0, Path.GetFileNameWithoutExtension(path), "", ""), path);
    }

    private string? DroppedInstaller(DragEventArgs e) =>
        _model.IsConnected && _model.Allowed.Packages && e.Data.GetData(DataFormats.FileDrop) is string[] and [var path]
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
