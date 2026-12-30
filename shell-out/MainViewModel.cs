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
        Detail = target.Result?.Message ?? target.Progress?.Stage switch
        {
            null => "Waiting",
            DeployStage.Connect => "Connecting",
            DeployStage.Check => "Checking",
            DeployStage.Copy => $"Copying {target.Progress.Fraction ?? 0:P0}",
            DeployStage.Install => $@"Installing {TimeSpan.FromSeconds(target.InstallSeconds):m\:ss}",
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

/// <summary>A saved package and whether it's out of date.</summary>
public sealed class PackageRow(Package package) : Observable
{
    private string _status = "";
    private bool _hasUpdate;

    public Package Package { get; } = package;
    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool HasUpdate { get => _hasUpdate; private set => Set(ref _hasUpdate, value); }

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
    public string Started { get; } = entry.StartedAt.LocalDateTime.ToString("g");
    public string PackageName { get; } = entry.PackageName;
    public string Computer { get; } = entry.Computer;
    public string StartedBy { get; } = entry.StartedBy;
    public string? LogPath { get; } = entry.Result.LogPath;
    public string Message { get; } = entry.Result.Message;

    public string Status { get; } = entry.Result.Status switch
    {
        DeploymentStatus.Running => "No result yet",
        DeploymentStatus.Succeeded => "Installed",
        DeploymentStatus.AlreadyInstalled => "Already installed",
        DeploymentStatus.RebootRequired => "Needs restart",
        DeploymentStatus.Unconfirmed => "Not confirmed",
        var other => other.ToString()
    };
}

/// <summary>A record of who changed what, worded for display.</summary>
public sealed class ChangeRow(Change change)
{
    public string At { get; } = change.At.LocalDateTime.ToString("g");
    public string Account { get; } = change.Account;
    public string Subject { get; } = change.Subject;
    public string Description { get; } = change.Description;
}

/// <summary>A scheduled deployment, worded for display.</summary>
public sealed class ScheduleRow(Schedule schedule)
{
    public Schedule Schedule { get; } = schedule;
    public string Starts { get; } = $"{schedule.StartAt.LocalDateTime:ddd} {schedule.StartAt.LocalDateTime:g}";
    public string PackageName { get; } = schedule.PackageName;
    public string Computers { get; } = schedule.Computers.Length == 1 ? schedule.Computers[0] : $"{schedule.Computers.Length} PCs";
    public string CreatedBy { get; } = schedule.CreatedBy;

    public string Status { get; } = schedule.State switch
    {
        ScheduleState.Waiting => "Scheduled",
        ScheduleState.Running => "Deploying now",
        ScheduleState.Retrying => "Waiting for PCs",
        _ => "Needs attention"
    };

    public string Detail { get; } = string.Join(" ", new[]
    {
        schedule.Note,
        schedule.State == ScheduleState.Retrying
            ? $"Off so far. Trying again at {schedule.NextAt.LocalDateTime:t}, and giving up on "
              + $"{schedule.StartAt.AddMinutes(schedule.RetryMinutes).LocalDateTime:dddd} at "
              + $"{schedule.StartAt.AddMinutes(schedule.RetryMinutes).LocalDateTime:t}:"
            : "",
        string.Join(", ", schedule.Computers)
    }.Where(t => t != ""));
}

/// <summary>Shows what the server is doing and passes on requests. The server does all the work.</summary>
public sealed class MainViewModel(ServerClient server) : Observable
{
    // One refresh at a time, so an older answer can't replace a newer one.
    private readonly SemaphoreSlim _refreshing = new(1);
    private PackageRow? _selectedRow;
    private ScheduleRow? _selectedSchedule;
    private long? _runId;
    private long _packagesRevision, _historyRevision, _schedulesRevision;
    private string _computers = "", _summary = "", _updateMessage = "", _connectionMessage = "Connecting…", _accountMessage = "";
    private bool _isConnected, _isStarting, _isRunning, _force, _isChecking;

    public ServerClient Server => server;
    public ObservableCollection<PackageRow> Packages { get; } = [];
    public ObservableCollection<TargetRow> Targets { get; } = [];
    public ObservableCollection<HistoryRow> History { get; } = [];
    public ObservableCollection<ScheduleRow> Schedules { get; } = [];
    public ObservableCollection<ChangeRow> Changes { get; } = [];

    /// <summary>Shows on every tab how many there are.</summary>
    public string SchedulesLabel => Schedules.Count == 0 ? "Scheduled" : $"Scheduled ({Schedules.Count})";

    public bool IsConnected { get => _isConnected; private set => Set(ref _isConnected, value); }
    public string ConnectionMessage { get => _connectionMessage; private set => Set(ref _connectionMessage, value); }

    /// <summary>Which account deployments use, since that decides which PCs they can reach.</summary>
    public string AccountMessage { get => _accountMessage; private set => Set(ref _accountMessage, value); }

    public PackageRow? SelectedRow
    {
        get => _selectedRow;
        set { Set(ref _selectedRow, value); Notify(nameof(HasPackage)); Notify(nameof(CanDeploy)); Notify(nameof(CanSchedule)); }
    }

    public ScheduleRow? SelectedSchedule { get => _selectedSchedule; set => Set(ref _selectedSchedule, value); }

    public Package? SelectedPackage => SelectedRow?.Package;

    public string UpdateMessage { get => _updateMessage; private set => Set(ref _updateMessage, value); }
    public bool CanCheckUpdates { get => !_isChecking; private set => Set(ref _isChecking, !value); }

    public string Computers
    {
        get => _computers;
        set { Set(ref _computers, value); Notify(nameof(CanDeploy)); Notify(nameof(CanSchedule)); Notify(nameof(DeployLabel)); }
    }

    /// <summary>Reinstall on PCs that already have the package.</summary>
    public bool Force { get => _force; set => Set(ref _force, value); }

    public string Summary { get => _summary; private set => Set(ref _summary, value); }

    public bool IsRunning
    {
        get => _isRunning;
        private set { Set(ref _isRunning, value); NotifyRunning(); }
    }

    /// <summary>Covers the moment before the server confirms, so a second click can't deploy twice.</summary>
    private bool IsStarting { get => _isStarting; set { _isStarting = value; NotifyRunning(); } }

    public bool IsIdle => !IsRunning && !IsStarting;
    public bool HasPackage => SelectedPackage is not null;
    public bool CanDeploy => IsIdle && CanSchedule;
    public bool CanSchedule => HasPackage && BatchDeployer.ParseComputers(Computers).Length > 0;

    /// <summary>Leaves out PCs with an unknown result, because their installer may still be running.</summary>
    public bool CanRetry => IsIdle && Targets.Any(t => t.State == TargetState.Failure);

    /// <summary>Shows how many PCs will be affected before you commit.</summary>
    public string DeployLabel => BatchDeployer.ParseComputers(Computers).Length switch
    {
        0 => "_Deploy",
        1 => "_Deploy to 1 PC",
        var count => $"_Deploy to {count} PCs"
    };

    public string ServerLabel => server.Computer == "" ? "Server: this PC" : $"Server: {server.Computer}";

    /// <summary>What to do if there's no connection.</summary>
    public string ConnectionHint => "This window connects by itself once the server is ready." + (server.Computer == ""
        ? " To set the server up, run ShellOut.Server.exe install as an administrator. If it's on another PC, choose Server at the top."
        : " To use a different server, choose Server at the top.");

    /// <summary>Switches to another server and forgets everything about the old one.</summary>
    public async Task UseServerAsync(ServerClient client)
    {
        await _refreshing.WaitAsync();
        try
        {
            server.Dispose();
            server = client;
            _runId = null;
            _packagesRevision = _historyRevision = _schedulesRevision = 0;
            Packages.Clear();
            Targets.Clear();
            History.Clear();
            Schedules.Clear();
            Changes.Clear();
            Summary = "";
            IsRunning = false;
            Notify(nameof(ServerLabel));
            Notify(nameof(ConnectionHint));
            Notify(nameof(SchedulesLabel));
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
            var state = await server.GetStateAsync(_runId);
            if (state.PackagesRevision != _packagesRevision || state.SchedulesRevision != _schedulesRevision)
            {
                var changes = await server.GetChangesAsync();
                Changes.Clear();
                foreach (var change in changes) Changes.Add(new(change));
            }
            if (state.PackagesRevision != _packagesRevision)
            {
                ShowPackages(await server.GetPackagesAsync(), SelectedPackage?.Id);
                _packagesRevision = state.PackagesRevision;
            }
            ShowRun(state.Run);
            if (state.HistoryRevision != _historyRevision && !IsRunning)
            {
                var history = await server.GetHistoryAsync();
                History.Clear();
                foreach (var entry in history) History.Add(new(entry));
                _historyRevision = state.HistoryRevision;
            }
            if (state.SchedulesRevision != _schedulesRevision)
            {
                var schedules = await server.GetSchedulesAsync();
                var selected = SelectedSchedule?.Schedule.Id;
                Schedules.Clear();
                foreach (var schedule in schedules) Schedules.Add(new(schedule));
                SelectedSchedule = Schedules.FirstOrDefault(s => s.Schedule.Id == selected) ?? Schedules.FirstOrDefault();
                Notify(nameof(SchedulesLabel));
                _schedulesRevision = state.SchedulesRevision;
            }
            CanCheckUpdates = !state.IsCheckingUpdates;
            UpdateMessage = state.IsCheckingUpdates ? "Checking for updates…"
                : state.UpdateError ?? (state.UpdatesCheckedAt is { } checkedAt
                    ? $"Checked {checkedAt.LocalDateTime:g}" : "Updates haven't been checked yet.");
            AccountMessage = state.Account.EndsWith(@"\SYSTEM", StringComparison.OrdinalIgnoreCase)
                ? "The server runs as Local System, which usually can't reach other PCs. To change that, open Services, "
                  + "then Shell Out Server > Properties > Log On."
                : $"The server deploys as {state.Account}.";
            IsConnected = true;
        }
        catch (ServerException ex)
        {
            ConnectionMessage = ex.Message;
            IsConnected = false;
        }
        finally
        {
            _refreshing.Release();
        }
    }

    /// <summary>Call after the server saves a package, to show and select it.</summary>
    public async Task ShowSavedAsync(Package package)
    {
        await RefreshAsync();
        SelectedRow = Packages.FirstOrDefault(r => r.Package.Id == package.Id) ?? SelectedRow;
    }

    public async Task DeletePackageAsync(Package package)
    {
        await server.DeletePackageAsync(package.Id);
        await RefreshAsync();
    }

    public async Task RemoveScheduleAsync(Schedule schedule)
    {
        await server.RemoveScheduleAsync(schedule.Id);
        await RefreshAsync();
    }

    public async Task CheckForUpdatesAsync()
    {
        await server.CheckForUpdatesAsync();
        await RefreshAsync();
    }

    public async Task DeployAsync()
    {
        if (!CanDeploy) return;
        await StartAsync(async () =>
        {
            var run = await server.StartRunAsync(new(SelectedPackage!.Id, BatchDeployer.ParseComputers(Computers), Force));
            _runId = run.Id;
        });
    }

    /// <summary>Tries the failed PCs again, using any changes made to the package since.</summary>
    public async Task RetryAsync()
    {
        if (CanRetry && _runId is { } id) await StartAsync(() => server.RetryRunAsync(id));
    }

    public async Task CancelAsync()
    {
        if (_runId is { } id) await server.CancelRunAsync(id);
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

    private void NotifyRunning()
    {
        Notify(nameof(IsIdle));
        Notify(nameof(CanDeploy));
        Notify(nameof(CanRetry));
    }

    private void ShowPackages(PackageState[] packages, long? selectId)
    {
        Packages.Clear();
        foreach (var package in packages)
        {
            var row = new PackageRow(package.Package);
            row.Show(package.Update, package.WebError);
            Packages.Add(row);
        }
        SelectedRow = Packages.FirstOrDefault(r => r.Package.Id == selectId) ?? Packages.FirstOrDefault();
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
        var failed = Targets.Count(t => t.State == TargetState.Failure);
        var skipped = Targets.Count(t => t.State == TargetState.Skipped);
        var attention = Targets.Count(t => t.State == TargetState.Warning);
        Summary = $"{run.PackageName}: {finished} of {Targets.Count} finished"
            + (failed > 0 ? $", {failed} failed" : "")
            + (skipped > 0 ? $", {skipped} skipped" : "")
            + (attention > 0 ? $", {attention} need{(attention == 1 ? "s" : "")} attention" : "");
        IsRunning = !run.IsFinished;
    }
}
