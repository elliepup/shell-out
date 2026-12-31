using System.Diagnostics;
using ShellOut.Core;

namespace ShellOut.Server;

/// <summary>Starts deployments and remembers recent ones, so any app can show them, even one opened later.</summary>
public sealed class Runs(Store store, BatchDeployer deployer) : IHostedService
{
    private const int MaxRemembered = 50;
    private readonly Lock _lock = new();
    private readonly List<Run> _runs = [];
    // Starting from the time means numbers aren't reused after a restart.
    private long _lastId = DateTime.UtcNow.Ticks;
    private long _revision = DateTime.UtcNow.Ticks;

    /// <summary>Changes whenever the history does.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>Call after deleting some of it.</summary>
    public void HistoryChanged() => Interlocked.Increment(ref _revision);

    public RunState? Get(long? id)
    {
        lock (_lock) return (id is null ? _runs.LastOrDefault() : _runs.Find(r => r.Id == id))?.GetState();
    }

    public RunState Start(RunRequest request, string user) => Begin(request, user).GetState();

    /// <param name="started">Called with the deployment's ID.</param>
    /// <returns>The results, and whether someone cancelled it.</returns>
    public async Task<(RunState Run, bool WasCancelled)> RunToEndAsync(RunRequest request, string user, Action<long> started)
    {
        var run = Begin(request, user);
        started(run.Id);
        await run.Work;
        return (run.GetState(), run.Token.IsCancellationRequested);
    }

    private Run Begin(RunRequest request, string user)
    {
        var item = FindItem(request.Kind, request.ItemId);
        var computers = BatchDeployer.ParseComputers(string.Join('\n', request.Computers));
        if (computers.Length == 0) throw new ServerException("Enter at least one computer.");
        var run = new Run(Interlocked.Increment(ref _lastId), item, computers, request.Force);
        lock (_lock)
        {
            _runs.Add(run);
            if (_runs.Count > MaxRemembered && _runs.Find(r => r.IsFinished) is { } oldest) _runs.Remove(oldest);
        }
        Begin(run, item, computers, user);
        return run;
    }

    public void Retry(long id, string user)
    {
        var run = Find(id);
        Begin(run, FindItem(run.Item.Kind, run.Item.Id), run.ResetFailed(), user);
    }

    public void Cancel(long id) => Find(id).Cancel();

    public Task StartAsync(CancellationToken cancel) => Task.CompletedTask;

    /// <summary>Gives deployments a chance to clean up after themselves before the server stops.</summary>
    public async Task StopAsync(CancellationToken cancel)
    {
        Run[] runs;
        lock (_lock) runs = [.. _runs];
        foreach (var run in runs) run.Cancel();
        try
        {
            await Task.WhenAll(runs.Select(r => r.Work)).WaitAsync(cancel);
        }
        catch (OperationCanceledException)
        {
            // Out of time. They're marked as interrupted when the server next starts.
        }
    }

    private void Begin(Run run, Item item, string[] computers, string user)
    {
        Interlocked.Increment(ref _revision);
        run.Work = Task.Run(async () =>
        {
            await (item.Sequence is { } sequence
                ? deployer.RunAsync(sequence, computers, run, run.Force, run.Token, user)
                : deployer.RunAsync(item.Package!, computers, run, run.Force, run.Token, user));
            run.Finish();
            Interlocked.Increment(ref _revision);
        });
    }

    private Run Find(long id)
    {
        lock (_lock)
            return _runs.Find(r => r.Id == id) ?? throw new ServerException("The server no longer has that deployment. See History.");
    }

    /// <summary>Finds a package or sequence as it is now.</summary>
    public Item FindItem(ItemKind kind, long id) => kind == ItemKind.Sequence
        ? new(null, store.GetSequences().Find(s => s.Id == id) ?? throw new ServerException("That sequence was removed."))
        : new(store.GetPackages().Find(p => p.Id == id) ?? throw new ServerException("That package was removed."), null);

    /// <summary>Something to deploy. Exactly one of these is set.</summary>
    public sealed record Item(Package? Package, Sequence? Sequence)
    {
        public ItemKind Kind => Sequence is null ? ItemKind.Package : ItemKind.Sequence;
        public long Id => Sequence?.Id ?? Package!.Id;
        public string Name => Sequence?.Name ?? Package!.Name;
    }

    private sealed class Run(long id, Item item, string[] computers, bool force) : IProgress<TargetUpdate>
    {
        private readonly Lock _lock = new();
        private readonly Target[] _targets = [.. computers.Select(c => new Target(c))];
        private CancellationTokenSource _cancel = new();

        public long Id => id;
        public Item Item => item;
        public bool Force => force;
        public bool IsFinished { get; private set; }
        public CancellationToken Token => _cancel.Token;
        public Task Work { get; set; } = Task.CompletedTask;

        public RunState GetState()
        {
            lock (_lock)
                return new(id, item.Name, IsFinished,
                    [.. _targets.Select(t => new RunTarget(t.Computer, t.Progress, t.Installing.Elapsed.TotalSeconds, t.Result))]);
        }

        public void Report(TargetUpdate update)
        {
            lock (_lock)
            {
                var target = _targets.First(t => t.Computer == update.Computer);
                if (update.Progress is { } progress)
                {
                    if (progress.Stage is DeployStage.Install or DeployStage.Script or DeployStage.Wait
                        or DeployStage.Warn or DeployStage.Restart) target.Installing.Restart();
                    else target.Installing.Reset();
                    target.Progress = progress;
                }
                if (update.Result is not null) target.Result = update.Result;
            }
        }

        public void Finish()
        {
            lock (_lock) IsFinished = true;
        }

        public void Cancel()
        {
            lock (_lock) _cancel.Cancel();
        }

        /// <summary>Leaves out PCs with an unknown result, because their installer may still be running.</summary>
        public string[] ResetFailed()
        {
            lock (_lock)
            {
                if (!IsFinished) throw new ServerException("Wait for the deployment to finish first.");
                var failed = _targets.Where(t => t.Result?.Status == DeploymentStatus.Failed).ToArray();
                if (failed.Length == 0) throw new ServerException("No PCs failed.");
                foreach (var target in failed)
                {
                    (target.Progress, target.Result) = (null, null);
                    target.Installing.Reset();
                }
                IsFinished = false;
                _cancel = new();
                return [.. failed.Select(t => t.Computer)];
            }
        }
    }

    private sealed class Target(string computer)
    {
        public string Computer => computer;
        public DeployProgress? Progress { get; set; }
        public Stopwatch Installing { get; } = new();
        public DeployResult? Result { get; set; }
    }
}
