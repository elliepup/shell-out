using System.ServiceProcess;
using shell_out;
using ShellOut.Core;

namespace ShellOut.Manager;

/// <summary>What the control panel shows, and what its buttons do.</summary>
public sealed class ControlModel : Observable
{
    private readonly ServerClient _server;
    private readonly RunFunction _run;
    private readonly Func<ServiceStatus> _readStatus;
    private readonly SemaphoreSlim _refreshing = new(1);
    private ServiceStatus _status;
    private bool _isBusy, _isConnected;
    private string _busyText = "";
    private long _revision;

    public ControlModel(ServerClient server, RunFunction run, Func<ServiceStatus> readStatus)
    {
        (_server, _run, _readStatus) = (server, run, readStatus);
        _status = readStatus();
        Access = new(() => _server, () => RefreshAsync(reload: true));
    }

    public AccessModel Access { get; }

    /// <summary>Whether something is being changed, so nothing else can be.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set { Set(ref _isBusy, value); NotifyStatus(); }
    }

    /// <summary>Whether the server answers, so who has access can be shown.</summary>
    public bool IsConnected { get => _isConnected; private set { Set(ref _isConnected, value); Notify(nameof(IsDisconnected)); } }
    public bool IsDisconnected => !IsConnected;

    public ServiceStatus Status => _status;
    public string State => IsBusy && _busyText != "" ? _busyText : _status.Describe();
    public bool IsRunning => _status.IsRunning && !IsBusy;
    public bool CanStart => _status.State == ServiceControllerStatus.Stopped && !IsBusy;
    public bool CanStop => _status.IsRunning && !IsBusy;
    public bool CanChange => _status.State is not null && !IsBusy;

    public string AccountText => _status switch
    {
        { State: null } => "Install the server first.",
        { IsLocalSystem: true } => "Runs as Local System, which usually can't deploy to other PCs. Choose an account with local admin rights on them.",
        _ => $"Runs and deploys as {_status.Account}. It needs local admin rights on the PCs you deploy to."
    };

    public string RemoteText => _status.AllowRemote switch
    {
        true => $"People with access can connect from other PCs in the domain. In the app, they choose {Environment.MachineName}.",
        false => "Only the app on this PC can connect.",
        null => "The setting couldn't be read."
    };

    public string RemoteLabel => _status.AllowRemote == true ? "Turn off" : "Turn on…";

    /// <summary>Keeps the window up to date until cancelled.</summary>
    public async Task WatchAsync(CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            await RefreshAsync();
            await Task.Delay(2000, cancel).ContinueWith(_ => { }, TaskScheduler.FromCurrentSynchronizationContext());
        }
    }

    /// <param name="reload">Load who has access even if nothing seems to have changed.</param>
    public async Task RefreshAsync(bool reload = false)
    {
        await _refreshing.WaitAsync();
        try
        {
            var status = await Task.Run(_readStatus);
            if (status != _status)
            {
                _status = status;
                NotifyStatus();
            }
            if (!status.IsRunning)
            {
                IsConnected = false;
                return;
            }
            var state = await _server.GetStateAsync(null);
            if (reload || !IsConnected || state.PackagesRevision != _revision)
            {
                Access.Show(await _server.GetAccessAsync());
                _revision = state.PackagesRevision;
            }
            IsConnected = true;
        }
        catch (ServerException)
        {
            IsConnected = false; // It may still be starting.
        }
        finally
        {
            _refreshing.Release();
        }
    }

    /// <param name="busyText">What to say meanwhile.</param>
    public async Task<CommandResult> RunAsync(string busyText, string[] arguments, string? input = null)
    {
        _busyText = busyText;
        IsBusy = true;
        try
        {
            return await _run(arguments, input);
        }
        finally
        {
            IsBusy = false;
            await RefreshAsync();
        }
    }

    private void NotifyStatus()
    {
        foreach (var name in new[] { nameof(Status), nameof(State), nameof(IsRunning), nameof(CanStart), nameof(CanStop), nameof(CanChange),
                     nameof(AccountText), nameof(RemoteText), nameof(RemoteLabel) }) Notify(name);
    }
}
