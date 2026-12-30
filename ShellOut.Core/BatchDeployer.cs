using Microsoft.Data.Sqlite;

namespace ShellOut.Core;

public delegate Task<DeployResult> DeployFunction(DeployRequest request, IProgress<DeployProgress> progress,
    CancellationToken cancel);

/// <summary>Either progress on one PC or its final result.</summary>
public sealed record TargetUpdate(string Computer, DeployProgress? Progress = null, DeployResult? Result = null);

/// <summary>Deploys a package to several PCs, a few at a time, and records each in the history.</summary>
/// <param name="deploy">Replaces the real deployment in tests.</param>
/// <param name="logFolder">Where to save install logs.</param>
public sealed class BatchDeployer(Store store, DeployFunction? deploy = null, string? logFolder = null)
{
    private readonly DeployFunction _deploy = deploy ?? Deployer.DeployAsync;
    private readonly Slots _slots = new(store.GetOptions().MaxParallel);
    private volatile ServerOptions _options = store.GetOptions();

    /// <summary>Applies to PCs that haven't started yet, including ones in deployments that have.</summary>
    public ServerOptions Options
    {
        get => _options;
        set
        {
            _options = value;
            _slots.Resize(value.MaxParallel);
        }
    }

    /// <summary>Splits on spaces, commas, semicolons, and new lines, and removes duplicates.</summary>
    public static string[] ParseComputers(string text) => text
        .Split([' ', '\t', '\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Reports one result per PC. One PC failing or being cancelled doesn't throw.</summary>
    /// <param name="startedBy">The account to record in the history.</param>
    public async Task RunAsync(Package package, IEnumerable<string> computers, IProgress<TargetUpdate> updates,
        bool force = false, CancellationToken cancel = default, string startedBy = "")
    {
        await Task.WhenAll(computers.Select(computer => Task.Run(async () =>
        {
            DeployResult result;
            try
            {
                await _slots.WaitAsync(cancel);
                try
                {
                    result = await DeployOneAsync(package, computer, updates, force, startedBy, cancel);
                }
                finally
                {
                    _slots.Release();
                }
            }
            catch (OperationCanceledException)
            {
                result = new(DeploymentStatus.Cancelled, "Cancelled before it started.");
            }
            catch (SqliteException ex)
            {
                result = new(DeploymentStatus.Failed, $"Not deployed, because the history couldn't be saved: {ex.Message}");
            }
            updates.Report(new(computer, Result: result));
        }, CancellationToken.None)));
    }

    private async Task<DeployResult> DeployOneAsync(Package package, string computer,
        IProgress<TargetUpdate> updates, bool force, string startedBy, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var id = store.StartDeployment(package, computer, startedBy);
        var result = await GetResultAsync(package, computer, updates, force, cancel);
        try
        {
            store.FinishDeployment(id, result);
            return result;
        }
        catch (SqliteException ex)
        {
            return result with { Message = $"{result.Message} The history couldn't be updated: {ex.Message}" };
        }
    }

    private async Task<DeployResult> GetResultAsync(Package package, string computer,
        IProgress<TargetUpdate> updates, bool force, CancellationToken cancel)
    {
        try
        {
            var request = new DeployRequest(computer, package.InstallerPath)
            {
                ExtraArguments = package.Arguments,
                SuccessCodes = package.SuccessCodes,
                Checks = package.Checks,
                Force = force,
                Timeout = TimeSpan.FromMinutes(_options.TimeoutMinutes),
                LogFolder = logFolder ?? DataFolder.ForCurrentUser.Logs
            };
            return await _deploy(request, new Relay(computer, updates), cancel);
        }
        catch (OperationCanceledException)
        {
            return new(DeploymentStatus.Cancelled, "Cancelled. Nothing was installed.");
        }
        catch (DeployException ex)
        {
            return new(ex.MayStillBeRunning ? DeploymentStatus.Unknown : DeploymentStatus.Failed, ex.Message)
                { IsOffline = ex.IsOffline };
        }
        catch (Exception ex)
        {
            // An unexpected problem on one PC shouldn't stop the others.
            return new(DeploymentStatus.Failed, ex.Message);
        }
    }

    /// <summary>Limits how many PCs run at once. Shared by every batch, so several at once don't add up to more.</summary>
    private sealed class Slots(int size)
    {
        private readonly Lock _lock = new();
        private readonly SemaphoreSlim _free = new(size);
        private int _size = size;
        /// <summary>Slots to take away once they're no longer in use.</summary>
        private int _excess;

        public Task WaitAsync(CancellationToken cancel) => _free.WaitAsync(cancel);

        public void Release()
        {
            lock (_lock) Free();
        }

        public void Resize(int size)
        {
            lock (_lock)
            {
                for (; _size < size; _size++) Free();
                for (; _size > size; _size--)
                    if (!_free.Wait(0)) _excess++;
            }
        }

        private void Free()
        {
            if (_excess > 0) _excess--;
            else _free.Release();
        }
    }

    /// <summary>Tags progress with its PC. Unlike Progress&lt;T&gt;, it keeps reports in order.</summary>
    private sealed class Relay(string computer, IProgress<TargetUpdate> updates) : IProgress<DeployProgress>
    {
        public void Report(DeployProgress value) => updates.Report(new(computer, value));
    }
}
