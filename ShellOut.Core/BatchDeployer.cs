using Microsoft.Data.Sqlite;

namespace ShellOut.Core;

public delegate Task<DeployResult> DeployFunction(DeployRequest request, IProgress<DeployProgress> progress,
    CancellationToken cancel);

/// <summary>Either progress on one PC or its final result.</summary>
public sealed record TargetUpdate(string Computer, DeployProgress? Progress = null, DeployResult? Result = null);

/// <summary>Deploys a package or sequence to several PCs, a few at a time, and records each in the history.</summary>
/// <param name="deploy">Replaces the real deployment in tests.</param>
/// <param name="logFolder">Where to save logs.</param>
/// <param name="runScript">Replaces really running scripts in tests.</param>
/// <param name="data">Has the folders that sequences copy.</param>
/// <param name="copier">Replaces really copying folders in tests.</param>
public sealed class BatchDeployer(Store store, DeployFunction? deploy = null, string? logFolder = null, ScriptFunction? runScript = null,
    DataFolder? data = null, IFolderCopier? copier = null)
{
    private readonly ScriptFunction _runScript = runScript ?? Deployer.RunScriptAsync;
    private readonly string _logFolder = logFolder ?? DataFolder.ForCurrentUser.Logs;
    private readonly DataFolder _data = data ?? DataFolder.ForCurrentUser;
    private readonly IFolderCopier _copier = copier ?? new Deployer.FolderCopier();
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
    public Task RunAsync(Package package, IEnumerable<string> computers, IProgress<TargetUpdate> updates,
        bool force = false, CancellationToken cancel = default, string startedBy = "") =>
        RunAllAsync(computers, updates, cancel, computer => (
            store.StartDeployment(package, computer, startedBy),
            _ => GetResultAsync(package, computer, new Relay(computer, updates), force, cancel)));

    /// <summary>Runs a sequence on each PC. Packages in it are used as they are now, even if someone edits them meanwhile.</summary>
    public Task RunAsync(Sequence sequence, IEnumerable<string> computers, IProgress<TargetUpdate> updates,
        bool force = false, CancellationToken cancel = default, string startedBy = "")
    {
        var packages = store.GetPackages().ToDictionary(p => p.Id);
        return RunAllAsync(computers, updates, cancel, computer => (
            store.StartDeployment(sequence, computer, startedBy),
            async id =>
            {
                var run = new SequenceRun(sequence, packages, computer,
                    (package, progress, token) => GetResultAsync(package, computer, progress, force, token),
                    (request, progress, token) => _runScript(request with { LeftoverDays = _options.LeftoverDays }, progress, token),
                    TimeSpan.FromMinutes(_options.TimeoutMinutes), new Relay(computer, updates), _copier, _data.GetFolder);
                // Saved as it goes, so the history shows how far it got if the server stops.
                var result = await run.RunAsync(step => TrySaveProgress(id, step), cancel);
                return result with { LogPath = TrySaveLog(sequence.Name, computer, run.Log) };
            }));
    }

    /// <param name="start">Records the start of one PC, and returns its history ID and the work to do.</param>
    private async Task RunAllAsync(IEnumerable<string> computers, IProgress<TargetUpdate> updates, CancellationToken cancel,
        Func<string, (long Id, Func<long, Task<DeployResult>> Work)> start)
    {
        await Task.WhenAll(computers.Select(computer => Task.Run(async () =>
        {
            DeployResult result;
            try
            {
                await _slots.WaitAsync(cancel);
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    result = await DeployOneAsync(start(computer));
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

    private async Task<DeployResult> DeployOneAsync((long Id, Func<long, Task<DeployResult>> Work) deployment)
    {
        DeployResult result;
        try
        {
            result = await deployment.Work(deployment.Id);
        }
        catch (Exception ex)
        {
            result = new(DeploymentStatus.Failed, ex.Message);
        }
        try
        {
            store.FinishDeployment(deployment.Id, result);
            return result;
        }
        catch (SqliteException ex)
        {
            return result with { Message = $"{result.Message} The history couldn't be updated: {ex.Message}" };
        }
    }

    private void TrySaveProgress(long id, string step)
    {
        try
        {
            store.SetDeploymentProgress(id, step);
        }
        catch (SqliteException)
        {
            // Not worth stopping halfway for.
        }
    }

    private string? TrySaveLog(string name, string computer, string text)
    {
        try
        {
            Directory.CreateDirectory(_logFolder);
            var file = string.Concat($"{DateTime.Now:yyyy-MM-dd_HHmmss}_{computer}_{name}".Split(Path.GetInvalidFileNameChars()));
            var path = Path.Combine(_logFolder, $"{file[..Math.Min(file.Length, 150)].Trim()}.log");
            File.WriteAllText(path, text);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<DeployResult> GetResultAsync(Package package, string computer,
        IProgress<DeployProgress> progress, bool force, CancellationToken cancel)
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
                LogFolder = _logFolder,
                LeftoverDays = _options.LeftoverDays
            };
            return await _deploy(request, progress, cancel);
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
