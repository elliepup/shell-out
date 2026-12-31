using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using ShellOut.Core;
using Xunit;

namespace ShellOut.Tests;

public sealed class BatchDeployerTests : IDisposable
{
    private static readonly Package SevenZip = new(0, "7-Zip", @"C:\7z.msi", "ALLUSERS=1");
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"shellout-test-{Guid.NewGuid():N}.db");
    private readonly Store _store;

    public BatchDeployerTests() => _store = new Store(_path);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    [Fact]
    public void ParsesAndDeduplicatesComputers() =>
        Assert.Equal(["PC-1", "PC-2", "PC-3"], BatchDeployer.ParseComputers("PC-1, pc-1;PC-2\r\n\r\n  PC-3 "));

    [Fact]
    public void SavesUpdatesAndDeletesPackages()
    {
        var saved = _store.SavePackage(SevenZip);
        Assert.NotEqual(0, saved.Id);

        var check = new Check { Kind = CheckKind.Registry, Path = @"HKLM\SOFTWARE\7-Zip", Phase = CheckPhase.After };
        _store.SavePackage(saved with { Name = "7-Zip 25", Checks = [check], SuccessCodes = [5, -1], Version = "25.01", WingetId = "7zip.7zip",
            Web = new("https://example.com", "Version", "x64") });
        _store.SetWebVersion(saved.Id, "26.07");
        var loaded = Assert.Single(new Store(_path).GetPackages());
        Assert.Equal((saved.Id, "7-Zip 25", SevenZip.InstallerPath), (loaded.Id, loaded.Name, loaded.InstallerPath));
        Assert.Equal([check], loaded.Checks);
        Assert.Equal([5, -1], loaded.SuccessCodes);
        Assert.Equal(("25.01", "7zip.7zip"), (loaded.Version, loaded.WingetId));
        Assert.Equal((new WebRule("https://example.com", "Version", "x64"), "26.07"), (loaded.Web, loaded.WebVersion));

        _store.DeletePackage(saved.Id);
        Assert.Empty(_store.GetPackages());
    }

    [Fact]
    public void UpgradesOlderDatabases()
    {
        using (var connection = new SqliteConnection($"Data Source={_path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE packages DROP COLUMN checks;
                ALTER TABLE packages DROP COLUMN success_codes;
                ALTER TABLE packages DROP COLUMN version;
                ALTER TABLE packages DROP COLUMN winget_id;
                ALTER TABLE packages DROP COLUMN web_rule;
                ALTER TABLE packages DROP COLUMN web_version;
                INSERT INTO packages (name, msi_path, arguments) VALUES ('Old', 'old.msi', '');
                """;
            command.ExecuteNonQuery();
        }
        var package = Assert.Single(new Store(_path).GetPackages());
        Assert.Equal("Old", package.Name);
        Assert.Empty(package.Checks);
        Assert.Null(package.Web);
    }

    [Theory]
    [InlineData(0, DeploymentStatus.Succeeded)]
    [InlineData(3010, DeploymentStatus.RebootRequired)]
    [InlineData(1603, DeploymentStatus.Failed)]
    public async Task RecordsExitCode(int code, DeploymentStatus expected)
    {
        await Run((request, _, _) => Task.FromResult(
            DeployResult.FromInstaller(request, new() { ExitCode = code }, "a.log")), "PC-1");

        var entry = Assert.Single(_store.GetHistory());
        Assert.Equal(("7-Zip", "PC-1"), (entry.Name, entry.Computer));
        Assert.Equal((expected, code, "a.log"), (entry.Result.Status, entry.Result.ExitCode, entry.Result.LogPath));
        Assert.True(entry.FinishedAt >= entry.StartedAt);
    }

    [Fact]
    public async Task OneFailureDoesNotStopOthers()
    {
        var results = await Run((request, _, _) => request.Computer switch
        {
            "OFF" => throw new DeployException("didn't respond"),
            "LOST" => throw new DeployException("no result") { MayStillBeRunning = true },
            "ODD" => throw new InvalidOperationException("unexpected"),
            _ => Task.FromResult(new DeployResult(DeploymentStatus.Succeeded, ""))
        }, "OFF", "LOST", "ODD", "GOOD");

        Assert.Equal(DeploymentStatus.Failed, results["OFF"].Status);
        Assert.Equal(DeploymentStatus.Unknown, results["LOST"].Status);
        Assert.Equal(DeploymentStatus.Failed, results["ODD"].Status);
        Assert.Equal(DeploymentStatus.Succeeded, results["GOOD"].Status);
        Assert.Equal(4, _store.GetHistory().Count);
    }

    [Fact]
    public void FiltersHistory()
    {
        void Add(string name, string computer, DeploymentStatus status, string message, string by = @"D\ann") =>
            _store.FinishDeployment(_store.StartDeployment(new Package(1, name, "a.msi", ""), computer, by), new(status, message));
        Add("7-Zip", "PC-1", DeploymentStatus.Succeeded, "Installed.");
        Add("7-Zip", "PC_2", DeploymentStatus.Failed, "Error 100% bad");
        Add("VLC", "PC-1", DeploymentStatus.AlreadyInstalled, "Already", @"D\bob");
        Add("VLC", "PC-3", DeploymentStatus.Skipped, "Skipped");
        Add("VLC", "PC-4", DeploymentStatus.Cancelled, "Cancelled");
        _store.StartDeployment(new Sequence(1, "Update", []), "PC-1", @"D\bob");

        var page = _store.GetHistoryPage(new());
        Assert.Equal((6, 6), (page.Total, page.Items.Length));
        Assert.Equal([2, 1, 1, 1], Enum.GetValues<HistoryResult>().Select(r => page.Counts[r]));
        Assert.Equal([@"D\ann", @"D\bob"], page.People);

        page = _store.GetHistoryPage(new(Result: HistoryResult.Failed, Limit: 1));
        Assert.Equal((6, "PC_2"), (page.Total, Assert.Single(page.Items).Computer));
        string[] Find(HistoryQuery query) => [.. _store.GetHistory(query).Select(h => $"{h.Name} {h.Computer}")];
        Assert.Equal(["VLC PC-1"], Find(new("vlc pc-1")));
        Assert.Equal(["7-Zip PC_2"], Find(new("PC_")));
        Assert.Equal(["7-Zip PC_2"], Find(new("100%")));
        Assert.Equal(["Update PC-1", "VLC PC-1"], Find(new(Person: @"d\bob")));
        Assert.Equal(["Update PC-1", "VLC PC-1"], Find(new(@"D\bob")));
        Assert.Equal(["Update PC-1"], Find(new(Kind: ItemKind.Sequence)));
        Assert.Equal(6, Find(new(Since: DateTimeOffset.Now.AddMinutes(-1))).Length);
        Assert.Empty(Find(new(Since: DateTimeOffset.Now.AddMinutes(1))));
        Assert.Empty(Find(new("' OR 1=1 --")));
        Assert.Equal(2, Find(new(Limit: 2)).Length);
    }

    [Fact]
    public void SortsOlderChangesIntoAreas()
    {
        using (var connection = new SqliteConnection($"Data Source={_path}"))
        {
            connection.Open();
            var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE changes DROP COLUMN area;
                INSERT INTO changes (at, account, subject, description) VALUES
                    ('2026-01-01T00:00:00.0000000+00:00', 'a', 'App', 'Added, using C:\a.msi'),
                    ('2026-01-01T00:00:00.0000000+00:00', 'a', 'Update', 'Added, with 2 steps'),
                    ('2026-01-01T00:00:00.0000000+00:00', 'a', 'Update', 'Removed'),
                    ('2026-01-01T00:00:00.0000000+00:00', 'a', 'App', 'Scheduled for 1/1/2026 on PC-1'),
                    ('2026-01-01T00:00:00.0000000+00:00', 'a', 'Server settings', 'PCs at a time: 8 to 2');
                """;
            command.ExecuteNonQuery();
        }
        Assert.Equal([ChangeArea.Settings, ChangeArea.Schedule, ChangeArea.Sequence, ChangeArea.Sequence, ChangeArea.Package],
            new Store(_path).GetChangesPage(new()).Items.Select(c => c.Area));
    }

    [Fact]
    public async Task LimitsParallelDeployments()
    {
        int running = 0, peak = 0;
        var gate = new object();
        var results = await Run(async (_, _, _) =>
        {
            lock (gate) peak = Math.Max(peak, ++running);
            await Task.Delay(50);
            lock (gate) running--;
            return new DeployResult(DeploymentStatus.Succeeded, "");
        }, Enumerable.Range(1, 30).Select(i => $"PC-{i}").ToArray());

        Assert.Equal(30, results.Count);
        Assert.InRange(peak, 2, new ServerOptions().MaxParallel);
    }

    [Fact]
    public async Task ChangesTheLimitDuringADeployment()
    {
        _store.SaveOptions(new(MaxParallel: 4, TimeoutMinutes: 45));
        int running = 0, started = 0;
        var timeouts = new ConcurrentBag<TimeSpan>();
        using var finishOne = new SemaphoreSlim(0);
        var deployer = new BatchDeployer(_store, async (request, _, _) =>
        {
            timeouts.Add(request.Timeout);
            Interlocked.Increment(ref running);
            Interlocked.Increment(ref started);
            await finishOne.WaitAsync();
            Interlocked.Decrement(ref running);
            return new DeployResult(DeploymentStatus.Succeeded, "");
        });
        var results = new ResultCollector();
        var work = deployer.RunAsync(SevenZip, Enumerable.Range(1, 20).Select(i => $"PC-{i}"), results);
        await SettleAt(4, 4);

        // Ones already running keep going, and nothing takes their place until there are few enough.
        deployer.Options = new(MaxParallel: 2);
        finishOne.Release(2);
        await SettleAt(2, 4);
        finishOne.Release(1);
        await SettleAt(2, 5);

        deployer.Options = new(MaxParallel: 1);
        deployer.Options = new(MaxParallel: 6);
        await SettleAt(6, 9);
        Assert.Equal(45, timeouts.Max().TotalMinutes);
        Assert.Equal(30, timeouts.Min().TotalMinutes);

        finishOne.Release(20);
        await work;
        Assert.Equal(20, results.Results.Count);

        async Task SettleAt(int expected, int expectedStarts)
        {
            for (var i = 0; i < 1000 && (Volatile.Read(ref running), Volatile.Read(ref started)) != (expected, expectedStarts); i++) await Task.Delay(10);
            await Task.Delay(100); // Long enough for one too many to start.
            Assert.Equal((expected, expectedStarts), (Volatile.Read(ref running), Volatile.Read(ref started)));
        }
    }

    [Fact]
    public async Task CancellingSkipsWaitingComputers()
    {
        using var cancel = new CancellationTokenSource();
        var started = 0;
        var results = await Run(async (_, _, token) =>
        {
            if (Interlocked.Increment(ref started) == new ServerOptions().MaxParallel) cancel.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return new DeployResult(DeploymentStatus.Succeeded, "");
        }, cancel.Token, Enumerable.Range(1, 20).Select(i => $"PC-{i}").ToArray());

        Assert.Equal(20, results.Count);
        Assert.All(results.Values, r => Assert.Equal(DeploymentStatus.Cancelled, r.Status));
        Assert.Equal(new ServerOptions().MaxParallel, started);
        // Only PCs we actually started on belong in the history.
        Assert.Equal(new ServerOptions().MaxParallel, _store.GetHistory().Count);
    }

    [Fact]
    public void LeavesLocalAndNetworkPathsAlone()
    {
        Assert.Equal(@"C:\apps\a.msi", NetworkPath.ToUnc(@"C:\apps\a.msi"));
        Assert.Equal(@"\\server\apps\a.msi", NetworkPath.ToUnc(@"\\server\apps\a.msi"));
    }

    private Task<ConcurrentDictionary<string, DeployResult>> Run(DeployFunction deploy, params string[] computers) =>
        Run(deploy, CancellationToken.None, computers);

    private async Task<ConcurrentDictionary<string, DeployResult>> Run(DeployFunction deploy,
        CancellationToken cancel, params string[] computers)
    {
        var results = new ResultCollector();
        await new BatchDeployer(_store, deploy).RunAsync(SevenZip, computers, results, cancel: cancel);
        return results.Results;
    }

    private sealed class ResultCollector : IProgress<TargetUpdate>
    {
        public ConcurrentDictionary<string, DeployResult> Results { get; } = new();

        public void Report(TargetUpdate value)
        {
            if (value.Result is not null) Assert.True(Results.TryAdd(value.Computer, value.Result));
        }
    }
}
