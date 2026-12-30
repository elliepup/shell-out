using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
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
    private readonly Stopwatch _installTime = new();
    private TargetState _state;
    private string _detail = "Waiting";
    private string? _logPath;

    public string Computer { get; } = computer;
    public TargetState State { get => _state; private set => Set(ref _state, value); }
    public string Detail { get => _detail; private set => Set(ref _detail, value); }
    public string? LogPath { get => _logPath; private set => Set(ref _logPath, value); }
    public bool IsFinished => State is not (TargetState.Waiting or TargetState.Running);

    public void Show(DeployProgress progress)
    {
        State = TargetState.Running;
        if (progress.Stage == DeployStage.Install) _installTime.Restart();
        else _installTime.Reset();
        Detail = progress.Stage switch
        {
            DeployStage.Connect => "Connecting",
            DeployStage.Check => "Checking",
            DeployStage.Copy => $"Copying {progress.Fraction ?? 0:P0}",
            DeployStage.Install => "Installing 0:00",
            _ => "Cleaning up"
        };
    }

    public void Show(DeployResult result)
    {
        _installTime.Reset();
        State = StateOf(result.Status);
        Detail = result.Message;
        LogPath = result.LogPath;
    }

    /// <summary>Clears the last result before trying again.</summary>
    public void Reset() => (State, Detail, LogPath) = (TargetState.Waiting, "Waiting", null);

    public void Tick()
    {
        if (_installTime.IsRunning) Detail = $@"Installing {_installTime.Elapsed:m\:ss}";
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

    /// <param name="hasCatalog">False if updates have never been checked.</param>
    /// <param name="webError">Why the package's web page couldn't be checked, if it couldn't.</param>
    public void Show(UpdateStatus update, bool hasCatalog, string? webError)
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
            UpdateState.NotFound when hasCatalog => $"{version}, not found in winget",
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

public sealed class MainViewModel : Observable
{
    private readonly Store _store;
    private readonly BatchDeployer _deployer;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private CancellationTokenSource? _cancel;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
    private readonly DispatcherTimer _updateClock = new() { Interval = TimeSpan.FromMinutes(15) };
    private readonly Dictionary<long, string> _webErrors = [];
    private PackageRow? _selectedRow;
    private Package? _lastPackage;
    private string _computers = "", _summary = "", _updateMessage = "";
    private bool _isRunning, _force, _isChecking;

    /// <param name="deploy">Replaces the real deployment in tests.</param>
    public MainViewModel(Store store, WingetCatalog catalog, DeployFunction? deploy = null)
    {
        _store = store;
        Catalog = catalog;
        Downloader = new InstallerDownloader(catalog);
        _deployer = new BatchDeployer(store, deploy);
        _clock.Tick += (_, _) => { foreach (var target in Targets) target.Tick(); };
        LoadPackages(selectId: null);
        LoadHistory();
        ShowUpdates();
        _updateClock.Tick += async (_, _) => await CheckForUpdatesIfDueAsync();
        _updateClock.Start();
    }

    public WingetCatalog Catalog { get; }
    public InstallerDownloader Downloader { get; }
    public ObservableCollection<PackageRow> Packages { get; } = [];
    public ObservableCollection<TargetRow> Targets { get; } = [];
    public ObservableCollection<HistoryRow> History { get; } = [];

    public PackageRow? SelectedRow
    {
        get => _selectedRow;
        set { Set(ref _selectedRow, value); Notify(nameof(HasPackage)); Notify(nameof(CanDeploy)); }
    }

    public Package? SelectedPackage => SelectedRow?.Package;

    public string UpdateMessage { get => _updateMessage; private set => Set(ref _updateMessage, value); }
    public bool CanCheckUpdates { get => !_isChecking; private set => Set(ref _isChecking, !value); }

    public string Computers
    {
        get => _computers;
        set { Set(ref _computers, value); Notify(nameof(CanDeploy)); Notify(nameof(DeployLabel)); }
    }

    /// <summary>Reinstall on PCs that already have the package.</summary>
    public bool Force { get => _force; set => Set(ref _force, value); }

    public string Summary { get => _summary; private set => Set(ref _summary, value); }

    public bool IsRunning
    {
        get => _isRunning;
        private set { Set(ref _isRunning, value); Notify(nameof(IsIdle)); Notify(nameof(CanDeploy)); Notify(nameof(CanRetry)); }
    }

    public bool IsIdle => !IsRunning;
    public bool HasPackage => SelectedPackage is not null;
    public bool CanDeploy => IsIdle && HasPackage && BatchDeployer.ParseComputers(Computers).Length > 0;

    /// <summary>Leaves out PCs with an unknown result, because their installer may still be running.</summary>
    public bool CanRetry => IsIdle && Targets.Any(t => t.State == TargetState.Failure);

    /// <summary>Shows how many PCs will be affected before you commit.</summary>
    public string DeployLabel => BatchDeployer.ParseComputers(Computers).Length switch
    {
        0 => "_Deploy",
        1 => "_Deploy to 1 PC",
        var count => $"_Deploy to {count} PCs"
    };

    public void SavePackage(Package package)
    {
        _webErrors.Remove(package.Id); // The page's rule may have been fixed.
        LoadPackages(_store.SavePackage(package).Id);
        ShowUpdates();
    }

    public void DeletePackage(Package package)
    {
        _store.DeletePackage(package.Id);
        LoadPackages(selectId: null);
        ShowUpdates();
    }

    public Task CheckForUpdatesIfDueAsync() =>
        Catalog.DownloadedAt is { } last && DateTime.Now - last < CheckInterval
            ? Task.CompletedTask
            : CheckForUpdatesAsync();

    public async Task CheckForUpdatesAsync()
    {
        if (!CanCheckUpdates) return;
        CanCheckUpdates = false;
        UpdateMessage = "Checking for updates…";
        string? error = null;
        try
        {
            var pages = CheckWebPagesAsync();
            try
            {
                await Catalog.DownloadAsync();
            }
            catch (CatalogException ex)
            {
                error = ex.Message;
            }
            await pages;
            LoadPackages(SelectedPackage?.Id);
            ShowUpdates();
            if (error is not null) UpdateMessage = error;
        }
        finally
        {
            CanCheckUpdates = true;
        }
    }

    private Task CheckWebPagesAsync() => Task.WhenAll(Packages.Select(r => r.Package).Where(p => p.Web is not null)
        .Select(async package =>
        {
            try
            {
                var result = await Downloader.Web.CheckAsync(package.Web!);
                _store.SetWebVersion(package.Id, result.Version);
                _webErrors.Remove(package.Id);
            }
            catch (CatalogException ex)
            {
                _webErrors[package.Id] = ex.Message;
            }
        }));

    /// <summary>Compares each package with the catalog we already have.</summary>
    public void ShowUpdates()
    {
        try
        {
            var checkedAt = Catalog.DownloadedAt;
            foreach (var row in Packages)
            {
                var id = row.Package.WingetId;
                row.Show(UpdateStatus.Of(row.Package, id == "" ? null : Catalog.Find(id)?.LatestVersion),
                    checkedAt is not null, _webErrors.GetValueOrDefault(row.Package.Id));
            }
            UpdateMessage = checkedAt is null ? "Updates haven't been checked yet." : $"Checked {checkedAt:g}";
        }
        catch (CatalogException ex)
        {
            UpdateMessage = ex.Message;
        }
    }

    public void LoadHistory()
    {
        History.Clear();
        foreach (var entry in _store.GetHistory()) History.Add(new(entry));
    }

    public void Cancel() => _cancel?.Cancel();

    public async Task DeployAsync()
    {
        if (!CanDeploy) return;
        Targets.Clear();
        foreach (var computer in BatchDeployer.ParseComputers(Computers)) Targets.Add(new(computer));
        await RunAsync(SelectedPackage!, [.. Targets]);
    }

    /// <summary>Tries the failed PCs again, using any changes made to the package since.</summary>
    public async Task RetryAsync()
    {
        if (!CanRetry) return;
        var package = Packages.FirstOrDefault(r => r.Package.Id == _lastPackage!.Id)?.Package ?? _lastPackage!;
        await RunAsync(package, [.. Targets.Where(t => t.State == TargetState.Failure)]);
    }

    private async Task RunAsync(Package package, TargetRow[] targets)
    {
        _lastPackage = package;
        foreach (var target in targets) target.Reset();
        var rows = targets.ToDictionary(t => t.Computer);

        IsRunning = true;
        UpdateSummary(package);
        _clock.Start();
        using var cancel = _cancel = new CancellationTokenSource();
        try
        {
            var updates = new Progress<TargetUpdate>(update =>
            {
                var row = rows[update.Computer];
                if (update.Progress is not null) row.Show(update.Progress);
                if (update.Result is null) return;
                row.Show(update.Result);
                UpdateSummary(package);
            });
            await _deployer.RunAsync(package, rows.Keys, updates, Force, cancel.Token);
        }
        finally
        {
            _cancel = null;
            _clock.Stop();
            IsRunning = false;
            LoadHistory();
        }
    }

    private void UpdateSummary(Package package)
    {
        var finished = Targets.Count(t => t.IsFinished);
        var failed = Targets.Count(t => t.State == TargetState.Failure);
        var skipped = Targets.Count(t => t.State == TargetState.Skipped);
        var attention = Targets.Count(t => t.State == TargetState.Warning);
        Summary = $"{package.Name}: {finished} of {Targets.Count} finished"
            + (failed > 0 ? $", {failed} failed" : "")
            + (skipped > 0 ? $", {skipped} skipped" : "")
            + (attention > 0 ? $", {attention} need{(attention == 1 ? "s" : "")} attention" : "");
    }

    private void LoadPackages(long? selectId)
    {
        Packages.Clear();
        foreach (var package in _store.GetPackages()) Packages.Add(new(package));
        SelectedRow = Packages.FirstOrDefault(r => r.Package.Id == selectId) ?? Packages.FirstOrDefault();
    }
}
