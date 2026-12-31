using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using ShellOut.Core;

namespace shell_out;

public enum TargetState { Waiting, Running, Success, Skipped, Warning, Failure }

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Notify(name);
    }

    protected void Notify(string? name) => PropertyChanged?.Invoke(this, new(name));
}

/// <summary>Words dates and accounts the way people say them.</summary>
public static class Friendly
{
    public static string Date(DateTimeOffset at)
    {
        var date = at.LocalDateTime;
        var day = (date.Date - DateTime.Today).Days switch
        {
            0 => "Today",
            1 => "Tomorrow",
            -1 => "Yesterday",
            _ => date.ToString(date.Year == DateTime.Today.Year ? "MMM d" : "MMM d, yyyy")
        };
        return $"{day}, {date:t}";
    }

    /// <summary>For a heading above everything from that day.</summary>
    public static string Day(DateTimeOffset at)
    {
        var date = at.LocalDateTime.Date;
        return (DateTime.Today - date).Days switch
        {
            0 => "Today",
            1 => "Yesterday",
            _ => date.ToString(date.Year == DateTime.Today.Year ? "dddd, MMMM d" : "MMMM d, yyyy")
        };
    }

    public static string Count(int computers) => computers == 1 ? "1 PC" : $"{computers:N0} PCs";

    public static string Time(DateTimeOffset at) => at.LocalDateTime.ToString("t");

    public static string ExactDate(DateTimeOffset at) => at.LocalDateTime.ToString("f");

    /// <summary>Leaves out the domain.</summary>
    public static string Account(string account) => account[(account.LastIndexOf('\\') + 1)..];
}

/// <summary>One PC in the current deployment.</summary>
public sealed class TargetRow(string computer) : Observable
{
    private TargetState _state;
    private string _detail = "Waiting";
    private string? _logPath;

    public string Computer { get; } = computer;
    public TargetState State { get => _state; private set => Set(ref _state, value); }
    public string Detail { get => _detail; private set => Set(ref _detail, value); }
    public string? LogPath { get => _logPath; private set => Set(ref _logPath, value); }
    public bool IsFinished => State is not (TargetState.Waiting or TargetState.Running);

    public void Show(RunTarget target)
    {
        State = target.Result is { } result ? StateOf(result.Status)
            : target.Progress is null ? TargetState.Waiting : TargetState.Running;
        LogPath = target.Result?.LogPath;
        var step = target.Progress?.Step is { Length: > 0 } name ? $"{name} \u00b7 " : "";
        Detail = target.Result?.Message ?? step + target.Progress?.Stage switch
        {
            null => "Waiting",
            DeployStage.Connect => "Connecting",
            DeployStage.Check => "Checking",
            DeployStage.Copy => $"Copying {target.Progress.Fraction ?? 0:P0}",
            DeployStage.Install => $@"Installing {TimeSpan.FromSeconds(target.InstallSeconds):m\:ss}",
            DeployStage.Script => $@"Running {TimeSpan.FromSeconds(target.InstallSeconds):m\:ss}",
            DeployStage.Wait => $@"Waiting {TimeSpan.FromSeconds(target.InstallSeconds):m\:ss}",
            DeployStage.Warn => $@"Warning people {TimeSpan.FromSeconds(target.InstallSeconds):m\:ss}",
            DeployStage.Restart => $@"Restarting {TimeSpan.FromSeconds(target.InstallSeconds):m\:ss}",
            _ => "Cleaning up"
        };
    }

    public static TargetState StateOf(DeploymentStatus status) => status switch
    {
        DeploymentStatus.Succeeded or DeploymentStatus.AlreadyInstalled => TargetState.Success,
        DeploymentStatus.Skipped => TargetState.Skipped,
        DeploymentStatus.Failed => TargetState.Failure,
        _ => TargetState.Warning
    };
}

/// <summary>A heading in the list of packages and sequences.</summary>
/// <param name="name">The group's name, or blank for items without one.</param>
/// <param name="title">What the heading says.</param>
public sealed class GroupHeader(string name, string title, bool isExpanded, Action changed) : Observable
{
    private bool _isExpanded = isExpanded, _isSearching;

    public string Name => name;
    public string Title => title;
    /// <summary>Someone made this group, so it can be renamed.</summary>
    public bool IsCustom => name != "";
    /// <summary>Tells a group called "Packages" from the packages that have none.</summary>
    public string Key => IsCustom ? $"group:{name}" : title;

    /// <summary>Always open during a search, so matches aren't hidden.</summary>
    public bool IsExpanded
    {
        get => _isExpanded || _isSearching;
        set
        {
            if (_isSearching || _isExpanded == value) return;
            Set(ref _isExpanded, value);
            changed();
        }
    }

    public bool IsSearching { set { _isSearching = value; Notify(nameof(IsExpanded)); } }
}

/// <summary>Something to deploy: a package or a sequence.</summary>
public abstract class ItemRow(ItemKind kind, long id, string name, string group) : Observable
{
    private string _status = "";
    private bool _hasUpdate;

    public ItemKind ItemKind => kind;
    public long Id => id;
    public string Name => name;
    /// <summary>Blank for none.</summary>
    public string Group => group;
    public GroupHeader? Header { get; set; }
    public ItemReference Reference => new(kind, id);
    /// <summary>Other text that a search can find it by.</summary>
    protected virtual string Keywords => "";

    /// <summary>Whether every word is somewhere in its name, group, or details.</summary>
    public bool Matches(string search) => search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .All(word => $"{name}\n{group}\n{Status}\n{Keywords}".Contains(word, StringComparison.CurrentCultureIgnoreCase));
    public string Status { get => _status; protected set => Set(ref _status, value); }
    public bool HasUpdate { get => _hasUpdate; protected set => Set(ref _hasUpdate, value); }
}

public sealed class SequenceRow : ItemRow
{
    public SequenceRow(Sequence sequence) : base(ItemKind.Sequence, sequence.Id, sequence.Name, sequence.Group)
    {
        Sequence = sequence;
        Status = sequence.Steps.Count == 1 ? "1 step" : $"{sequence.Steps.Count} steps";
    }

    public Sequence Sequence { get; }
    protected override string Keywords => string.Join("\n", Sequence.Steps.Select(s => s.Name));
}

/// <summary>A saved package and whether it's out of date.</summary>
public sealed class PackageRow(Package package) : ItemRow(ItemKind.Package, package.Id, package.Name, package.Group)
{
    public Package Package { get; } = package;
    public string Kind { get; } = InstallerType.IsMsi(package.InstallerPath) ? "MSI" : "EXE";
    protected override string Keywords => $"{Package.WingetId}\n{Kind}";

    /// <param name="webError">Why the package's web page couldn't be checked, if it couldn't.</param>
    public void Show(UpdateStatus update, string? webError)
    {
        var version = Package.Version == "" ? "Version unknown" : Package.Version;
        HasUpdate = update.State == UpdateState.Available;
        Status = update.State switch
        {
            UpdateState.Available => $"{version}, update to {update.LatestVersion} available",
            UpdateState.UpToDate => $"{version}, up to date",
            UpdateState.VersionUnknown => $"{version}, latest is {update.LatestVersion}",
            UpdateState.NotFound when Package.Web is not null && webError is null => $"{version}, page not checked yet",
            UpdateState.NotFound when Package.Web is not null => version,
            UpdateState.NotFound => $"{version}, not found in winget",
            _ => version
        };
        if (webError is not null) Status += $". {webError}";
    }
}

/// <summary>A history entry, worded for display.</summary>
public sealed class HistoryRow(HistoryEntry entry)
{
    public TargetState State { get; } = TargetRow.StateOf(entry.Result.Status);
    public string Day { get; } = Friendly.Day(entry.StartedAt);
    public string Time { get; } = Friendly.Time(entry.StartedAt);
    public string Started { get; } = Friendly.Date(entry.StartedAt);
    public string StartedExactly { get; } = Friendly.ExactDate(entry.StartedAt);
    public string Name { get; } = entry.Name;
    public string Computer { get; } = entry.Computer;
    public string StartedBy { get; } = entry.StartedBy;
    public string Who { get; } = Friendly.Account(entry.StartedBy);
    public string? LogPath { get; } = entry.Result.LogPath;
    public string Message { get; } = entry.Result.Message;

    public string Status { get; } = entry.Result.Status switch
    {
        DeploymentStatus.Running => "No result yet",
        DeploymentStatus.Succeeded => entry.Kind == ItemKind.Sequence ? "Finished" : "Installed",
        DeploymentStatus.AlreadyInstalled => "Already installed",
        DeploymentStatus.RebootRequired => "Needs restart",
        DeploymentStatus.Unconfirmed => "Not confirmed",
        var other => other.ToString()
    };
}

/// <summary>A record of who changed what, worded for display.</summary>
public sealed class ChangeRow(Change change)
{
    public string Day { get; } = Friendly.Day(change.At);
    public string Time { get; } = Friendly.Time(change.At);
    public string AtExactly { get; } = Friendly.ExactDate(change.At);
    public string Account { get; } = change.Account;
    public string Who { get; } = Friendly.Account(change.Account);
    public string Subject { get; } = change.Subject;
    public ChangeArea Area { get; } = change.Area;
    public string Description { get; } = change.Description.Split('\n')[0];
    /// <summary>Everything about the change, or null if the description already says it all.</summary>
    public string? Details { get; } = change.Description.Contains('\n') ? change.Description : null;
}

/// <summary>A scheduled deployment, worded for display.</summary>
/// <param name="groups">All the groups of PCs, to name the ones it uses.</param>
public sealed class ScheduleRow(Schedule schedule, IReadOnlyList<ComputerGroup> groups)
{
    public Schedule Schedule { get; } = schedule;
    public string Starts { get; } = Friendly.Date(schedule.StartAt);
    public string StartsExactly { get; } = Friendly.ExactDate(schedule.StartAt);
    public string Name { get; } = schedule.Name;
    /// <summary>Which PCs are in a group is only known for sure when it starts.</summary>
    public string Count { get; } = "· " + Friendly.Count(Used(schedule, groups).SelectMany(g => g.Computers).Concat(schedule.Computers)
        .Distinct(StringComparer.OrdinalIgnoreCase).Count()) + (schedule.GroupIds.Length > 0 ? " now" : "");
    public string CreatedBy { get; } = schedule.CreatedBy;
    public string Who { get; } = Friendly.Account(schedule.CreatedBy);
    /// <summary>What has started can't be changed.</summary>
    public bool CanEdit { get; } = schedule.State == ScheduleState.Waiting;
    public string RemoveLabel { get; } = schedule.State == ScheduleState.Running ? "Cancel deployment" : "Remove";

    public string Status { get; } = schedule.State switch
    {
        ScheduleState.Waiting => schedule.Repeat is null ? "Scheduled" : "Repeats",
        ScheduleState.Running => "Deploying now",
        ScheduleState.Retrying => "Waiting for PCs",
        _ => "Needs attention"
    };

    public string Detail { get; } = string.Join(" ", new[]
    {
        schedule.Note,
        schedule.Repeat is { } repeat ? $"{char.ToUpper(repeat.Describe()[0])}{repeat.Describe()[1..]}, on" : "",
        schedule.State == ScheduleState.Retrying
            ? $"Off so far. Trying again at {schedule.NextAt.LocalDateTime:t}, and giving up on "
              + $"{schedule.StartAt.AddMinutes(schedule.RetryMinutes).LocalDateTime:dddd} at "
              + $"{schedule.StartAt.AddMinutes(schedule.RetryMinutes).LocalDateTime:t}:"
            : "",
        string.Join(", ", Used(schedule, groups).Select(g => g.Name).Concat(schedule.Computers))
    }.Where(t => t != ""));

    private static IEnumerable<ComputerGroup> Used(Schedule schedule, IEnumerable<ComputerGroup> groups) =>
        groups.Where(g => schedule.GroupIds.Contains(g.Id));
}

/// <summary>A group of PCs, worded for display.</summary>
public sealed class ComputerGroupRow(ComputerGroup group, bool isChosen, Action chosen) : Observable
{
    private bool _isChosen = isChosen;

    public ComputerGroup Group => group;
    public string Name => group.Name;
    public string Count { get; } = Friendly.Count(group.Computers.Length);
    public bool IsDirectory => group.Directory is not null;
    public string Source { get; } = group.Directory is null ? "List of PCs" : "Active Directory";
    public string Detail { get; } = group.Directory is { } source ? $"{source.Name}, in {source.Location}" : string.Join(", ", group.Computers);
    public string CountDetail { get; } = group.Directory is null ? "" : "When last looked up. It's looked up again whenever you deploy.";

    /// <summary>Whether to deploy to it.</summary>
    public bool IsChosen
    {
        get => _isChosen;
        set
        {
            if (_isChosen == value) return;
            Set(ref _isChosen, value);
            chosen();
        }
    }
}

/// <summary>What the person using the app can do. The server checks as well, so this only decides what to show.</summary>
public sealed record Allowed(bool Deploy, bool Schedule, bool Groups, bool Packages, bool Sequences, bool Settings, bool Access)
{
    public static readonly Allowed Nothing = From([]);

    public bool Start => Deploy || Schedule;
    public bool OnlyLook => !Start;

    public static Allowed From(Permission[] permissions) => new(permissions.Contains(Permission.Deploy), permissions.Contains(Permission.Schedule),
        permissions.Contains(Permission.Groups), permissions.Contains(Permission.Packages), permissions.Contains(Permission.Sequences),
        permissions.Contains(Permission.Settings), permissions.Contains(Permission.Access));
}

/// <summary>A person or group that can use the server, worded for display.</summary>
public sealed class AccessRow(AccessEntry entry, Role? role)
{
    public AccessEntry Entry => entry;
    public string Name { get; } = Friendly.Account(entry.Name);
    public string Account => entry.Name;
    public string RoleName { get; } = role?.Name ?? "No role";
    public string RoleDescription { get; } = role?.Describe() ?? "Their role was removed, so they can't connect.";
}

/// <summary>A role, worded for display.</summary>
public sealed class RoleRow(Role role, int uses)
{
    public Role Role => role;
    public string Name => role.Name;
    public string Description { get; } = role.Describe();
    public string Uses { get; } = uses == 0 ? "Not used" : uses == 1 ? "Used once" : $"Used {uses} times";
    public bool IsCustom => !role.IsBuiltIn;
}

/// <summary>A choice in a list, such as "30 minutes".</summary>
public sealed record Choice(string Text, int Value);

/// <summary>Shows what the server is doing and passes on requests. The server does all the work.</summary>
public sealed class MainViewModel : Observable
{
    private ServerClient _server;
    // One refresh at a time, so an older answer can't replace a newer one.
    private readonly SemaphoreSlim _refreshing = new(1);
    private ItemRow? _selectedRow;
    private long? _runId;
    private readonly Dictionary<string, GroupHeader> _headers = [];
    private readonly HashSet<string> _collapsed;
    private string _itemSearch = "";
    private long _packagesRevision, _historyRevision, _schedulesRevision;
    private string _computers = "", _summary = "", _updateMessage = "", _connectionMessage = "Connecting…", _accountMessage = "";
    private double _progress;
    private ServerOptions _options = new();
    private Allowed _allowed = Allowed.Nothing;
    private string _accessDescription = "";
    private DateTime _today = DateTime.Today;
    private bool _isConnected, _hasFailed, _isStarting, _isRunning, _force, _isChecking;

    /// <param name="collapsedGroups">Keys of the groups that start out closed.</param>
    public MainViewModel(ServerClient server, IEnumerable<string>? collapsedGroups = null)
    {
        _server = server;
        _collapsed = [.. collapsedGroups ?? []];
        History = new(ReloadLists);
        Changes = new(ReloadLists);
    }

    /// <summary>Raised when someone opens or closes a group, with the ones now closed.</summary>
    public event Action<string[]>? CollapsedGroupsChanged;

    public ServerClient Server => _server;
    /// <summary>Groups by name, then packages and sequences without one.</summary>
    public ObservableCollection<ItemRow> Items { get; } = [];
    public ObservableCollection<TargetRow> Targets { get; } = [];
    public HistoryList History { get; }
    /// <summary>The latest few deployments, whatever the history is filtered by.</summary>
    public ObservableCollection<HistoryRow> Recent { get; } = [];
    public ObservableCollection<ScheduleRow> Schedules { get; } = [];
    public ChangeList Changes { get; }
    /// <summary>By name.</summary>
    public ObservableCollection<ComputerGroupRow> ComputerGroups { get; } = [];

    /// <summary>Only loaded for people who can choose who has access.</summary>
    public ObservableCollection<AccessRow> AccessRows { get; } = [];
    public ObservableCollection<RoleRow> RoleRows { get; } = [];

    public Allowed Allowed
    {
        get => _allowed;
        private set
        {
            if (_allowed == value) return;
            Set(ref _allowed, value);
            foreach (var name in new[] { nameof(CanDeploy), nameof(CanSchedule), nameof(CanRetry), nameof(CanCancel), nameof(CanEditItem), nameof(SettingsHint) })
                Notify(name);
        }
    }

    /// <summary>Which roles the person has, and what those allow.</summary>
    public string AccessDescription { get => _accessDescription; private set => Set(ref _accessDescription, value); }

    public string SettingsHint => Allowed.Settings ? "Shared by everyone who uses this server. Each change is listed on the Changes page."
        : "Shared by everyone who uses this server. Your role doesn't allow changing these.";

    /// <summary>With nothing chosen, whether there's anything that could be edited.</summary>
    public bool CanEditItem => SelectedRow?.ItemKind switch
    {
        ItemKind.Package => Allowed.Packages,
        ItemKind.Sequence => Allowed.Sequences,
        _ => Allowed.Packages || Allowed.Sequences
    };

    public Choice[] ParallelChoices { get; } = [.. new[] { 1, 2, 4, 8, 16, 32 }.Select(n => new Choice(n == 1 ? "1 PC" : $"{n} PCs", n))];
    public Choice[] TimeoutChoices { get; } =
        [new("15 minutes", 15), new("30 minutes", 30), new("1 hour", 60), new("2 hours", 120), new("4 hours", 240)];
    public Choice[] UpdateCheckChoices { get; } =
        [new("Every hour", 1), new("Every 6 hours", 6), new("Every 12 hours", 12), new("Once a day", 24), new("Only when asked", 0)];

    public Choice[] InstallerDaysChoices { get; } =
        [new("For 7 days", 7), new("For 30 days", 30), new("For 90 days", 90), new("For 1 year", 365), new("Forever", 0)];
    public Choice[] HistoryDaysChoices { get; } =
        [new("For 30 days", 30), new("For 90 days", 90), new("For 6 months", 180), new("For 1 year", 365), new("Forever", 0)];
    public Choice[] LeftoverDaysChoices { get; } = [new("After 1 day", 1), new("After 7 days", 7), new("After 30 days", 30), new("Never", 0)];

    /// <summary>How the server works, shared by everyone who uses it.</summary>
    public ServerOptions Options { get => _options; private set => Set(ref _options, value); }

    public bool IsConnected
    {
        get => _isConnected;
        private set { Set(ref _isConnected, value); Notify(nameof(ServerStatus)); }
    }

    /// <summary>Whether the last try didn't work. False at first, so advice doesn't flash up at every start.</summary>
    public bool HasFailed
    {
        get => _hasFailed;
        private set { Set(ref _hasFailed, value); Notify(nameof(ServerStatus)); }
    }

    public string ConnectionMessage { get => _connectionMessage; private set => Set(ref _connectionMessage, value); }

    /// <summary>Which account deployments use, since that decides which PCs they can reach.</summary>
    public string AccountMessage { get => _accountMessage; private set => Set(ref _accountMessage, value); }

    public ItemRow? SelectedRow
    {
        get => _selectedRow;
        set { Set(ref _selectedRow, value); Notify(nameof(HasSelection)); Notify(nameof(CanEditItem)); Notify(nameof(CanDeploy)); Notify(nameof(CanSchedule)); }
    }

    /// <summary>Filters the list of packages and sequences.</summary>
    public string ItemSearch
    {
        get => _itemSearch;
        set
        {
            Set(ref _itemSearch, value);
            foreach (var header in _headers.Values) header.IsSearching = value.Trim() != "";
        }
    }

    public string[] GroupNames => [.. Items.Select(i => i.Group).Where(g => g != "").Distinct().Order(StringComparer.CurrentCultureIgnoreCase)];

    public string UpdateMessage { get => _updateMessage; private set => Set(ref _updateMessage, value); }
    public bool CanCheckUpdates { get => !_isChecking; private set => Set(ref _isChecking, !value); }

    public string Computers
    {
        get => _computers;
        set { Set(ref _computers, value); NotifyComputers(); }
    }

    public ComputerGroup[] ChosenGroups => [.. ComputerGroups.Where(g => g.IsChosen).Select(g => g.Group)];
    public long[] ChosenGroupIds => [.. ChosenGroups.Select(g => g.Id)];

    /// <summary>The PCs typed in and those in the chosen groups, as far as we know. The server looks them up again.</summary>
    public string[] KnownComputers =>
        BatchDeployer.ParseComputers(string.Join('\n', ChosenGroups.SelectMany(g => g.Computers).Prepend(Computers)));

    public string GroupsLabel => ChosenGroups.Length == 0 ? "Groups" : $"Groups ({ChosenGroups.Length})";

    public string ComputersHint => ChosenGroups is { Length: > 0 } chosen
        ? $"Also deploying to {string.Join(", ", chosen.Select(g => $"{g.Name} ({Friendly.Count(g.Computers.Length)})"))}."
        : "One per line, or separated by commas.";

    /// <summary>Reinstall on PCs that already have the package.</summary>
    public bool Force { get => _force; set => Set(ref _force, value); }

    public string Summary { get => _summary; private set => Set(ref _summary, value); }

    /// <summary>How much of the current deployment is finished, from 0 to 1.</summary>
    public double Progress { get => _progress; private set => Set(ref _progress, value); }

    public bool IsRunning
    {
        get => _isRunning;
        private set { Set(ref _isRunning, value); NotifyRunning(); }
    }

    /// <summary>Covers the moment before the server confirms, so a second click can't deploy twice.</summary>
    private bool IsStarting { get => _isStarting; set { _isStarting = value; NotifyRunning(); } }

    public bool IsIdle => !IsRunning && !IsStarting;
    public bool HasSelection => SelectedRow is not null;
    private bool HasTargets => HasSelection && (KnownComputers.Length > 0 || ChosenGroups.Length > 0);
    public bool CanDeploy => IsIdle && HasTargets && Allowed.Deploy;
    public bool CanSchedule => HasTargets && Allowed.Schedule;
    public bool CanCancel => IsRunning && Allowed.Deploy;

    /// <summary>Leaves out PCs with an unknown result, because their installer may still be running.</summary>
    public bool CanRetry => Allowed.Deploy && IsIdle && Targets.Any(t => t.State == TargetState.Failure);

    /// <summary>Shows how many PCs will be affected before you commit.</summary>
    public string DeployLabel => (KnownComputers.Length == 0 ? "_Deploy" : $"_Deploy to {Friendly.Count(KnownComputers.Length)}")
        + (ChosenGroups.Length > 0 ? "…" : ""); // Asks first, because a group can hold more PCs than expected.

    /// <summary>Without the domain, so it fits.</summary>
    public string ServerName => _server.Computer == "" ? "This PC" : _server.Computer.Split('.')[0];
    public string ServerDetail => $"Server: {(_server.Computer == "" ? "this PC" : _server.Computer)}. Click to change it.";
    public string ServerDescription => _server.Computer == "" ? "Using the server on this PC." : $"Using {_server.Computer}.";
    public string ServerStatus => IsConnected ? "Connected" : HasFailed ? "Not connected" : "Connecting…";

    /// <summary>What to do if there's no connection.</summary>
    public string ConnectionHint => "This window connects by itself once the server is ready." + (_server.Computer == ""
        ? " To set it up on this PC, run ShellOut.Server.exe install as an administrator. Or choose a server on another PC."
        : "");

    /// <summary>Switches to another server and forgets everything about the old one.</summary>
    public async Task UseServerAsync(ServerClient client)
    {
        await _refreshing.WaitAsync();
        try
        {
            _server.Dispose();
            _server = client;
            _runId = null;
            _packagesRevision = _historyRevision = _schedulesRevision = 0;
            Allowed = Allowed.Nothing;
            AccessRows.Clear();
            RoleRows.Clear();
            Items.Clear();
            Targets.Clear();
            History.Reset();
            Recent.Clear();
            Schedules.Clear();
            ComputerGroups.Clear();
            NotifyComputers();
            Changes.Reset();
            Summary = "";
            IsRunning = false;
            Notify(nameof(ServerName));
            Notify(nameof(ServerDetail));
            Notify(nameof(ServerDescription));
            Notify(nameof(ConnectionHint));
        }
        finally
        {
            _refreshing.Release();
        }
        await RefreshAsync();
    }

    /// <summary>Keeps the window up to date until cancelled.</summary>
    public async Task WatchAsync(CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            await RefreshAsync();
            await Task.Delay(IsRunning ? 500 : 1500, cancel).ContinueWith(_ => { }, TaskScheduler.FromCurrentSynchronizationContext());
        }
    }

    public async Task RefreshAsync()
    {
        await _refreshing.WaitAsync();
        try
        {
            var state = await _server.GetStateAsync(_runId);
            var allowed = Allowed.From(state.Permissions);
            if (allowed.Access && (!Allowed.Access || state.PackagesRevision != _packagesRevision)) ShowAccess(await _server.GetAccessAsync());
            Allowed = allowed;
            AccessDescription = $"{string.Join(" and ", state.Roles)}. {new Role("", "", state.Permissions).Describe()}";
            // Load the lists again after midnight, or "Today" would be wrong.
            var isNewDay = _today != DateTime.Today;
            if (isNewDay) (_today, _historyRevision, _schedulesRevision) = (DateTime.Today, -1, -1);
            if (state.PackagesRevision != _packagesRevision || state.SchedulesRevision != _schedulesRevision || Changes.NeedsLoad)
                await Changes.LoadAsync(_server, isNewDay);
            if (state.PackagesRevision != _packagesRevision)
            {
                Options = await _server.GetOptionsAsync();
                ShowItems(await _server.GetPackagesAsync(), await _server.GetSequencesAsync());
                ShowComputerGroups(await _server.GetComputerGroupsAsync());
                _schedulesRevision = -1; // Schedules show the names of their groups.
                _packagesRevision = state.PackagesRevision;
            }
            ShowRun(state.Run);
            if (state.HistoryRevision != _historyRevision && !IsRunning)
            {
                var recent = await _server.GetHistoryAsync(new(Limit: 20));
                Recent.Clear();
                foreach (var entry in recent.Items) Recent.Add(new(entry));
                await History.LoadAsync(_server, isNewDay);
                _historyRevision = state.HistoryRevision;
            }
            else if (History.NeedsLoad) await History.LoadAsync(_server);
            if (state.SchedulesRevision != _schedulesRevision)
            {
                var schedules = await _server.GetSchedulesAsync();
                Schedules.Clear();
                foreach (var schedule in schedules) Schedules.Add(new(schedule, [.. ComputerGroups.Select(g => g.Group)]));
                _schedulesRevision = state.SchedulesRevision;
            }
            CanCheckUpdates = !state.IsCheckingUpdates;
            UpdateMessage = state.IsCheckingUpdates ? "Checking for updates…"
                : state.UpdateError ?? (state.UpdatesCheckedAt is { } checkedAt
                    ? $"Checked for updates: {Friendly.Date(checkedAt)}" : "Updates haven't been checked yet.");
            AccountMessage = state.Account.EndsWith(@"\SYSTEM", StringComparison.OrdinalIgnoreCase)
                ? "The server runs as Local System, which usually can't reach other PCs. To change that, open Services, "
                  + "then Shell Out Server > Properties > Log On."
                : $"The server deploys as {state.Account}.";
            (IsConnected, HasFailed) = (true, false);
        }
        catch (ServerException ex)
        {
            ConnectionMessage = ex.Message;
            (IsConnected, HasFailed) = (false, true);
        }
        finally
        {
            _refreshing.Release();
        }
    }

    /// <summary>Call after the server saves a package or sequence, to show and select it.</summary>
    public async Task ShowSavedAsync(ItemKind kind, long id)
    {
        await RefreshAsync();
        if (Items.FirstOrDefault(r => r.ItemKind == kind && r.Id == id) is not { } row) return;
        if (!row.Matches(ItemSearch)) ItemSearch = "";
        row.Header!.IsExpanded = true;
        SelectedRow = row;
    }

    public async Task SetGroupAsync(IEnumerable<ItemRow> items, string group)
    {
        await _server.SetGroupAsync(new([.. items.Select(i => i.Reference)], group));
        await RefreshAsync();
    }

    public async Task DeleteAsync(ItemRow item)
    {
        await (item.ItemKind == ItemKind.Sequence ? _server.DeleteSequenceAsync(item.Id) : _server.DeletePackageAsync(item.Id));
        await RefreshAsync();
    }

    public async Task DeleteComputerGroupAsync(ComputerGroup group)
    {
        await _server.DeleteComputerGroupAsync(group.Id);
        await RefreshAsync();
    }

    public async Task RemoveScheduleAsync(Schedule schedule)
    {
        await _server.RemoveScheduleAsync(schedule.Id);
        await RefreshAsync();
    }

    public async Task SaveOptionsAsync(ServerOptions options)
    {
        try
        {
            await _server.SaveOptionsAsync(options);
        }
        catch (ServerException)
        {
            Notify(nameof(Options)); // Puts the list back to what the server is using.
            throw;
        }
        await RefreshAsync();
    }

    public async Task CheckForUpdatesAsync()
    {
        await _server.CheckForUpdatesAsync();
        await RefreshAsync();
    }

    /// <param name="confirm">Asks whether to go ahead with the PCs that are in the chosen groups. Not needed for typed ones.</param>
    public async Task DeployAsync(Func<ItemRow, string[], bool, bool>? confirm = null)
    {
        if (!CanDeploy) return;
        var (item, computers, groups, force) = (SelectedRow!, BatchDeployer.ParseComputers(Computers), ChosenGroupIds, Force);
        await StartAsync(async () =>
        {
            if (groups.Length > 0)
            {
                computers = await _server.GetComputersAsync(new(groups, computers));
                if (computers.Length == 0) throw new ServerException("There are no PCs in the chosen groups.");
                if (confirm?.Invoke(item, computers, force) == false) return;
            }
            // Sends the PCs and not the groups, so it's exactly the ones that were confirmed.
            var run = await _server.StartRunAsync(new(item.Id, computers, force, item.ItemKind));
            _runId = run.Id;
        });
    }

    /// <summary>Tries the failed PCs again, using any changes made to the package or sequence since.</summary>
    public async Task RetryAsync()
    {
        if (CanRetry && _runId is { } id) await StartAsync(() => _server.RetryRunAsync(id));
    }

    public async Task CancelAsync()
    {
        if (_runId is { } id) await _server.CancelRunAsync(id);
    }

    private async Task StartAsync(Func<Task> start)
    {
        IsStarting = true;
        try
        {
            await start();
            await RefreshAsync();
        }
        finally
        {
            IsStarting = false;
        }
    }

    private void NotifyComputers()
    {
        foreach (var name in new[] { nameof(CanDeploy), nameof(CanSchedule), nameof(DeployLabel), nameof(GroupsLabel), nameof(ComputersHint) })
            Notify(name);
    }

    private void ShowAccess(AccessState access)
    {
        AccessRows.Clear();
        foreach (var entry in access.Entries) AccessRows.Add(new(entry, access.Roles.FirstOrDefault(r => r.Id == entry.RoleId)));
        RoleRows.Clear();
        foreach (var role in access.Roles) RoleRows.Add(new(role, access.Entries.Count(e => e.RoleId == role.Id)));
    }

    public async Task RemoveAccessAsync(AccessEntry entry)
    {
        await _server.RemoveAccessAsync(entry.Sid);
        await RefreshAsync();
    }

    public async Task RemoveRoleAsync(Role role)
    {
        await _server.RemoveRoleAsync(role.Id);
        await RefreshAsync();
    }

    private void ShowComputerGroups(ComputerGroup[] groups)
    {
        var chosen = ChosenGroupIds;
        ComputerGroups.Clear();
        foreach (var group in groups) ComputerGroups.Add(new(group, chosen.Contains(group.Id), NotifyComputers));
        NotifyComputers();
    }

    private void NotifyRunning()
    {
        Notify(nameof(IsIdle));
        Notify(nameof(CanCancel));
        Notify(nameof(CanDeploy));
        Notify(nameof(CanRetry));
    }

    private void ShowItems(PackageState[] packages, Sequence[] sequences)
    {
        var selected = SelectedRow;
        var rows = new List<ItemRow>();
        foreach (var package in packages)
        {
            var row = new PackageRow(package.Package);
            row.Show(package.Update, package.WebError);
            rows.Add(row);
        }
        rows.AddRange(sequences.Select(s => new SequenceRow(s)));

        Items.Clear();
        // Sorting keeps the order within each group: packages by name, then sequences by name.
        foreach (var row in rows.OrderBy(r => r.Group == "").ThenBy(r => r.Group, StringComparer.CurrentCultureIgnoreCase))
        {
            row.Header = GetHeader(row);
            Items.Add(row);
        }
        SelectedRow = Items.FirstOrDefault(r => r.Reference == selected?.Reference)
            ?? Items.FirstOrDefault(r => r.Matches(ItemSearch));
    }

    /// <summary>Reuses headings, so they stay open or closed.</summary>
    private GroupHeader GetHeader(ItemRow row)
    {
        var title = row.Group != "" ? row.Group : row.ItemKind == ItemKind.Package ? "Packages" : "Sequences";
        var key = row.Group != "" ? $"group:{row.Group}" : title;
        if (_headers.TryGetValue(key, out var header)) return header;
        GroupHeader? added = null;
        added = new(row.Group, title, !_collapsed.Contains(key), () =>
        {
            if (added!.IsExpanded) _collapsed.Remove(key);
            else _collapsed.Add(key);
            CollapsedGroupsChanged?.Invoke([.. _collapsed]);
        });
        added.IsSearching = ItemSearch.Trim() != "";
        return _headers[key] = added;
    }

    /// <summary>Loads history and changes with the filters they have now.</summary>
    private async void ReloadLists()
    {
        if (IsConnected) await RefreshAsync(); // Otherwise they load once it connects.
    }

    private void ShowRun(RunState? run)
    {
        if (run is null)
        {
            if (_runId is null) return;
            // The server restarted, so it only has the results in its history.
            _runId = null;
            Targets.Clear();
            Summary = "";
            IsRunning = false;
            return;
        }
        _runId = run.Id;
        if (!Targets.Select(t => t.Computer).SequenceEqual(run.Targets.Select(t => t.Computer)))
        {
            Targets.Clear();
            foreach (var target in run.Targets) Targets.Add(new(target.Computer));
        }
        foreach (var (row, target) in Targets.Zip(run.Targets)) row.Show(target);

        var finished = Targets.Count(t => t.IsFinished);
        Progress = Targets.Count == 0 ? 0 : (double)finished / Targets.Count;
        var failed = Targets.Count(t => t.State == TargetState.Failure);
        var skipped = Targets.Count(t => t.State == TargetState.Skipped);
        var attention = Targets.Count(t => t.State == TargetState.Warning);
        Summary = $"{run.Name}: {finished} of {Targets.Count} finished"
            + (failed > 0 ? $", {failed} failed" : "")
            + (skipped > 0 ? $", {skipped} skipped" : "")
            + (attention > 0 ? $", {attention} need{(attention == 1 ? "s" : "")} attention" : "");
        IsRunning = !run.IsFinished;
    }
}
