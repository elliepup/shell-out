using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using ShellOut.Core;
using ShellOut.Server;
using Xunit;

namespace ShellOut.Tests;

/// <summary>Uses a pretend clock, and PCs that can be turned on and off.</summary>
public sealed class SchedulerTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Night = new(2030, 1, 5, 2, 0, 0, TimeSpan.FromHours(-5));
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("shellout-schedule-");
    private readonly string _pipe = $"ShellOut-test-{Guid.NewGuid():N}";
    private readonly Clock _clock = new() { Now = Night.AddHours(-10) };
    private readonly ConcurrentDictionary<string, bool> _off = new();
    private readonly ConcurrentQueue<string> _deployed = [];
    private readonly ServerClient _client;
    private readonly CancellationTokenSource _stopping = new();
    private Func<CancellationToken, Task> _install = _ => Task.CompletedTask;
    private readonly FakeDirectory _directory = new();
    private WebApplication? _server;
    private Package _package = null!;

    public SchedulerTests() => _client = new("", _pipe);

    private Scheduler Scheduler => _server!.Services.GetRequiredService<Scheduler>();

    public async Task InitializeAsync()
    {
        await StartAsync();
        var installer = Path.Combine(_folder.FullName, "app.msi");
        File.WriteAllBytes(installer, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]);
        _package = await _client.SavePackageAsync(new(0, "App", installer, "") { Version = "1.0" });
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await StopAsync();
        SqliteConnection.ClearAllPools();
        _folder.Delete(recursive: true);
    }

    private async Task StartAsync()
    {
        _server = ServerHost.Build(new(Path.Combine(_folder.FullName, "server")), _pipe, [], async (request, _, cancel) =>
        {
            if (_off.ContainsKey(request.Computer)) throw new DeployException("off") { IsOffline = true };
            if (request.Computer == "BROKEN") throw new DeployException("access denied");
            await _install(cancel);
            _deployed.Enqueue(request.Computer);
            return new(DeploymentStatus.Succeeded, "ok");
        }, new Offline(), (computer, _) => Task.FromResult(!_off.ContainsKey(computer)), _clock, directory: _directory);
        await _server.StartAsync();
    }

    private async Task StopAsync()
    {
        if (_server is null) return;
        await _server.StopAsync();
        await _server.DisposeAsync();
        _server = null;
    }

    private Task<Schedule> AddAsync(int retryMinutes, params string[] computers) =>
        _client.AddScheduleAsync(new(_package.Id, computers, false, Night, retryMinutes));

    private Task TickAsync(DateTimeOffset now)
    {
        _clock.Now = now;
        return Scheduler.StartDue(_stopping.Token);
    }

    [Fact]
    public async Task StartsOnTimeAndOnlyOnce()
    {
        var before = (await _client.GetStateAsync(null)).SchedulesRevision;
        var added = await AddAsync(0, "PC-1", "PC-2", "pc-1");
        Assert.Equal((Night, 2, ScheduleState.Waiting), (added.StartAt, added.Computers.Length, added.State));
        Assert.NotEqual(before, (await _client.GetStateAsync(null)).SchedulesRevision);

        await TickAsync(Night.AddSeconds(-1));
        Assert.Empty(_deployed);
        await Task.WhenAll(TickAsync(Night), TickAsync(Night));
        await TickAsync(Night.AddMinutes(1));
        Assert.Equal(["PC-1", "PC-2"], _deployed.Order());
        Assert.Empty(await _client.GetSchedulesAsync());
        Assert.All((await _client.GetHistoryAsync()).Items, h => Assert.Equal(added.CreatedBy, h.StartedBy));
    }

    [Fact]
    public async Task KeepsTryingPcsThatAreOff()
    {
        _off["PC-2"] = _off["PC-3"] = true;
        await AddAsync(240, "PC-1", "PC-2", "PC-3", "BROKEN");
        await TickAsync(Night);
        var schedule = Assert.Single(await _client.GetSchedulesAsync());
        Assert.Equal(ScheduleState.Retrying, schedule.State);
        Assert.Equal(["PC-2", "PC-3"], schedule.Computers); // Only being off is worth another try.

        await TickAsync(Night.AddMinutes(10));
        await TickAsync(Night.AddMinutes(20));
        Assert.Equal(4, (await _client.GetHistoryAsync()).Items.Length); // Waiting adds nothing to the history.

        _off.Remove("PC-2", out _);
        await TickAsync(Night.AddMinutes(30));
        Assert.Equal(["PC-1", "PC-2"], _deployed.Order());
        Assert.Equal(["PC-3"], Assert.Single(await _client.GetSchedulesAsync()).Computers);

        await TickAsync(Night.AddMinutes(240));
        schedule = Assert.Single(await _client.GetSchedulesAsync());
        Assert.Equal((ScheduleState.Ended, "PC-3"), (schedule.State, Assert.Single(schedule.Computers)));
        _off.Clear();
        await TickAsync(Night.AddMinutes(300));
        Assert.DoesNotContain("PC-3", _deployed);
    }

    [Fact]
    public async Task LooksUpGroupsAtTheStart()
    {
        _directory.Computers = ["LAB-1"];
        var lab = await _client.SaveComputerGroupAsync(new(0, "Lab", []) { Directory = FakeDirectory.Lab });
        var desk = await _client.SaveComputerGroupAsync(new(0, "Desk", ["PC-1", "PC-2"]));
        var schedule = await _client.AddScheduleAsync(new(_package.Id, ["PC-9", "pc-1"], false, Night, 240, GroupIds: [lab.Id, desk.Id]));
        Assert.Equal([lab.Id, desk.Id], Assert.Single(await _client.GetSchedulesAsync()).GroupIds);
        Assert.Contains("uses this group", (await Assert.ThrowsAsync<ServerException>(() => _client.DeleteComputerGroupAsync(desk.Id))).Message);
        Assert.Contains("the group Lab", (await _client.GetChangesAsync(new(Area: ChangeArea.Schedule))).Items[0].Description);

        // Both change before it starts.
        _directory.Computers = ["LAB-1", "LAB-2"];
        await _client.SaveComputerGroupAsync(desk with { Computers = ["PC-1", "PC-3"] });
        _off["LAB-2"] = true;
        await TickAsync(Night);
        Assert.Equal(["LAB-1", "PC-3", "PC-9", "pc-1"], _deployed.Order(StringComparer.Ordinal));

        // Later changes don't affect what's left to do, and the groups are free again.
        schedule = Assert.Single(await _client.GetSchedulesAsync());
        Assert.Equal((ScheduleState.Retrying, "LAB-2", 0), (schedule.State, Assert.Single(schedule.Computers), schedule.GroupIds.Length));
        _directory.Computers = ["LAB-7"];
        await _client.DeleteComputerGroupAsync(lab.Id);
        _off.Clear();
        await TickAsync(Night.AddMinutes(10));
        Assert.Contains("LAB-2", _deployed);
        Assert.DoesNotContain("LAB-7", _deployed);
        Assert.Empty(await _client.GetSchedulesAsync());
    }

    [Fact]
    public async Task WaitsForActiveDirectoryToComeBack()
    {
        _directory.Computers = ["LAB-1"];
        var lab = await _client.SaveComputerGroupAsync(new(0, "Lab", []) { Directory = FakeDirectory.Lab });
        ScheduleRequest request = new(_package.Id, [], false, Night, 0, GroupIds: [lab.Id]);
        await _client.AddScheduleAsync(request);
        _directory.IsDown = true;
        await TickAsync(Night);
        Assert.Equal(ScheduleState.Waiting, Assert.Single(await _client.GetSchedulesAsync()).State);
        _directory.IsDown = false;
        await TickAsync(Night.AddMinutes(2));
        Assert.Equal(["LAB-1"], _deployed);

        // Doesn't wait forever, and never starts with nothing or with old information.
        await _client.AddScheduleAsync(request with { StartAt = Night.AddDays(1) });
        _directory.IsDown = true;
        await TickAsync(Night.AddDays(1).AddMinutes(14.5));
        var schedule = Assert.Single(await _client.GetSchedulesAsync());
        Assert.Equal(ScheduleState.Ended, schedule.State);
        Assert.Contains("Active Directory", schedule.Note);
        await _client.RemoveScheduleAsync(schedule.Id);
        (_directory.IsDown, _directory.Computers) = (false, []);
        await _client.AddScheduleAsync(request with { StartAt = Night.AddDays(2) });
        await TickAsync(Night.AddDays(2));
        Assert.Contains("no PCs", Assert.Single(await _client.GetSchedulesAsync()).Note);
        Assert.Single(_deployed);
    }

    [Fact]
    public async Task SkipsPcsSomeoneAlreadyDidByHand()
    {
        _off["PC-1"] = true;
        await AddAsync(240, "PC-1");
        await TickAsync(Night);
        _off.Clear();
        var store = new Store(Path.Combine(_folder.FullName, "server", "shellout.db"));
        // The history uses the real clock, which is earlier than the pretend one, so only a later result counts.
        Assert.False(store.HasSucceededSince("App", "PC-1", DateTimeOffset.UtcNow.AddMinutes(-1)));
        store.FinishDeployment(store.StartDeployment(_package, "pc-1"), new(DeploymentStatus.Succeeded, "ok"));
        Assert.True(store.HasSucceededSince("App", "PC-1", DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.False(store.HasSucceededSince("App", "PC-1", DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.False(store.HasSucceededSince("Other", "PC-1", DateTimeOffset.UtcNow.AddMinutes(-1)));
    }

    [Theory]
    [InlineData(0, 10, true)]
    [InlineData(0, 60, false)] // 2 AM work shouldn't start at 3 AM or later unless that was allowed.
    [InlineData(240, 60, true)]
    [InlineData(240, 300, false)]
    public async Task HandlesTheServerBeingOffAtTheTime(int retryMinutes, int lateMinutes, bool shouldRun)
    {
        await AddAsync(retryMinutes, "PC-1");
        await StopAsync();
        _clock.Now = Night.AddMinutes(lateMinutes);
        await StartAsync();
        await TickAsync(_clock.Now);
        for (var i = 0; i < 100 && (await _client.GetSchedulesAsync()) is [{ State: not ScheduleState.Ended }]; i++) await Task.Delay(25);
        Assert.Equal(shouldRun, _deployed.Contains("PC-1"));
        if (!shouldRun) Assert.Contains("wasn't running", Assert.Single(await _client.GetSchedulesAsync()).Note);
    }

    [Fact]
    public async Task DoesNotRepeatAnInterruptedDeployment()
    {
        var started = new TaskCompletionSource();
        _install = cancel => { started.TrySetResult(); return Task.Delay(Timeout.Infinite, cancel); };
        await AddAsync(240, "PC-1");
        var work = TickAsync(Night);
        await started.Task;
        _stopping.Cancel();
        await StopAsync();
        await work;

        _install = _ => Task.CompletedTask;
        await StartAsync();
        await Scheduler.StartDue(default);
        Assert.Empty(_deployed);
        Assert.Contains("stopped partway", Assert.Single(await _client.GetSchedulesAsync()).Note);
    }

    [Fact]
    public async Task RemovingStopsADeploymentInProgress()
    {
        var started = new TaskCompletionSource();
        _install = cancel => { started.TrySetResult(); return Task.Delay(Timeout.Infinite, cancel); };
        var id = (await AddAsync(240, "PC-1")).Id;
        var work = TickAsync(Night);
        await started.Task;
        await _client.RemoveScheduleAsync(id);
        await work;
        Assert.Empty(await _client.GetSchedulesAsync());
        Assert.Equal(DeploymentStatus.Cancelled, Assert.Single((await _client.GetHistoryAsync()).Items).Result.Status);
    }

    [Fact]
    public async Task ProtectsPackagesAndRejectsThePast()
    {
        var schedule = await AddAsync(0, "PC-1");
        await Assert.ThrowsAsync<ServerException>(() => _client.DeletePackageAsync(_package.Id));
        await _client.RemoveScheduleAsync(schedule.Id);
        await _client.DeletePackageAsync(_package.Id);
        await Assert.ThrowsAsync<ServerException>(() => AddAsync(0, "PC-1")); // No package.
        _clock.Now = Night.AddMinutes(1);
        Assert.Contains("future", (await Assert.ThrowsAsync<ServerException>(async () => await _client.AddScheduleAsync(new(
            (await _client.SavePackageAsync(_package with { Id = 0 })).Id, ["PC-1"], false, Night, 0)))).Message);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }
}
