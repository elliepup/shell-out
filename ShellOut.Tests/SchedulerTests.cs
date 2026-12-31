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
        _folder.DeleteWhenUnlocked();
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

    private static readonly string Eastern = "Eastern Standard Time";

    /// <summary>The night is a Saturday.</summary>
    private Task<Schedule> AddWeeklyAsync(int retryMinutes, DayOfWeek[] days, params string[] computers) => _client.AddScheduleAsync(
        new(_package.Id, computers, false, Night, retryMinutes, Repeat: new(days, new(2, 0), Eastern)));

    [Fact]
    public async Task RepeatsEveryWeek()
    {
        var weekly = await AddWeeklyAsync(0, [DayOfWeek.Saturday, DayOfWeek.Tuesday], "PC-1");
        Assert.Equal(Night, weekly.StartAt);
        await TickAsync(Night.AddMinutes(-1));
        Assert.Empty(_deployed);
        await Task.WhenAll(TickAsync(Night), TickAsync(Night));
        await TickAsync(Night.AddMinutes(1));
        Assert.Single(_deployed);
        var left = Assert.Single(await _client.GetSchedulesAsync());
        Assert.Equal((weekly.Id, ScheduleState.Waiting, Night.AddDays(3)), (left.Id, left.State, left.StartAt));
        Assert.Equal(["PC-1"], left.Computers);

        await TickAsync(Night.AddDays(3));
        await TickAsync(Night.AddDays(7));
        Assert.Equal(3, _deployed.Count);
        await Assert.ThrowsAsync<ServerException>(() => _client.DeletePackageAsync(_package.Id));
        await _client.RemoveScheduleAsync(weekly.Id);
        await TickAsync(Night.AddDays(10));
        Assert.Equal(3, _deployed.Count);
        Assert.Contains("every Tuesday and Saturday at 2:00", (await _client.GetChangesAsync(new(Area: ChangeArea.Schedule))).Items[0]
            .Description.Replace('\u202f', ' '));
    }

    [Fact]
    public async Task NextWeekTakesOverFromPcsThatAreStillOff()
    {
        _off["PC-2"] = true;
        await AddWeeklyAsync(4320, [DayOfWeek.Saturday, DayOfWeek.Sunday], "PC-1", "PC-2");
        await TickAsync(Night);
        var schedules = await _client.GetSchedulesAsync();
        Assert.Equal(["PC-2"], Assert.Single(schedules, s => s.State == ScheduleState.Retrying).Computers);
        await TickAsync(Night.AddDays(1));
        schedules = await _client.GetSchedulesAsync();
        // One for each day would try the same PC twice at once.
        Assert.Equal(Night.AddDays(1), Assert.Single(schedules, s => s.State == ScheduleState.Retrying).StartAt);
        Assert.Equal(["PC-1", "PC-2"], Assert.Single(schedules, s => s.Repeat is not null).Computers);
        _off.Clear();
        await TickAsync(Night.AddDays(1).AddMinutes(10));
        Assert.Equal(["PC-1", "PC-1", "PC-2"], _deployed.Order());
        Assert.Single(await _client.GetSchedulesAsync());
    }

    [Fact]
    public async Task SkipsATimeWhileTheOneBeforeIsRunning()
    {
        var finish = new TaskCompletionSource();
        _install = _ => finish.Task;
        await AddWeeklyAsync(0, [DayOfWeek.Saturday, DayOfWeek.Sunday], "PC-1");
        var work = TickAsync(Night);
        for (var i = 0; i < 1000 && (await _client.GetSchedulesAsync()).All(s => s.State != ScheduleState.Running); i++) await Task.Delay(25);
        await TickAsync(Night.AddDays(1));
        Assert.Equal(2, (await _client.GetSchedulesAsync()).Length); // Waits a little first.
        await TickAsync(Night.AddDays(1).AddMinutes(14.5));
        Assert.Contains("still running", Assert.Single(await _client.GetSchedulesAsync(), s => s.State == ScheduleState.Ended).Note);
        finish.SetResult();
        await work;
        await TickAsync(Night.AddDays(7));
        Assert.Equal(2, _deployed.Count);
        Assert.Single(await _client.GetSchedulesAsync()); // The note goes away once it works again.
    }

    [Fact]
    public async Task CatchesUpOnceAfterTheServerWasOffForWeeks()
    {
        await AddWeeklyAsync(0, [DayOfWeek.Saturday], "PC-1");
        await TickAsync(Night.AddDays(23));
        var schedules = await _client.GetSchedulesAsync();
        Assert.Equal(2, schedules.Length);
        var missed = Assert.Single(schedules, s => s.State == ScheduleState.Ended);
        Assert.Equal(Night.AddDays(21), missed.StartAt);
        Assert.Contains("wasn't running", missed.Note);
        Assert.Equal(Night.AddDays(28), Assert.Single(schedules, s => s.Repeat is not null).StartAt);
        Assert.Empty(_deployed);
        await TickAsync(Night.AddDays(28).AddMinutes(10)); // Close enough to on time.
        Assert.Single(_deployed);
    }

    [Fact]
    public async Task WeeklySchedulesLookUpGroupsEachTime()
    {
        var group = await _client.SaveComputerGroupAsync(new(0, "Lab", ["LAB-1"]));
        await _client.AddScheduleAsync(new(_package.Id, [], false, Night, 0, GroupIds: [group.Id],
            Repeat: new([DayOfWeek.Saturday], new(2, 0), Eastern)));
        await TickAsync(Night);
        await _client.SaveComputerGroupAsync(group with { Computers = ["LAB-2"] });
        await _client.SavePackageAsync(_package with { Name = "Renamed" });
        await TickAsync(Night.AddDays(7));
        Assert.Equal(["LAB-1", "LAB-2"], _deployed);
        var weekly = Assert.Single(await _client.GetSchedulesAsync());
        Assert.Equal(("Renamed", group.Id), (weekly.Name, Assert.Single(weekly.GroupIds)));
        await Assert.ThrowsAsync<ServerException>(() => _client.DeleteComputerGroupAsync(group.Id));
    }

    [Fact]
    public async Task StartsSeveralTimesADay()
    {
        var schedule = await _client.AddScheduleAsync(new(_package.Id, ["PC-1", "PC-2"], false, Night, 240,
            Repeat: new([DayOfWeek.Saturday], new(2, 0), Eastern) { EveryMinutes = 120, Until = new(6, 0) }));
        _off["PC-2"] = true;
        foreach (var hours in new[] { 0, 1, 2, 3, 4, 6, 8 }) await TickAsync(Night.AddHours(hours));
        Assert.Equal(["PC-1", "PC-1", "PC-1"], _deployed);
        // Each start takes over from the last, so there's only ever one that's waiting for a PC.
        var waiting = Assert.Single(await _client.GetSchedulesAsync(), s => s.Repeat is null);
        Assert.Equal((Night.AddHours(4), "PC-2"), (waiting.StartAt, Assert.Single(waiting.Computers)));
        var left = Assert.Single(await _client.GetSchedulesAsync(), s => s.Id == schedule.Id);
        Assert.Equal((Night.AddDays(7), 120, new TimeOnly(6, 0)), (left.StartAt, left.Repeat!.EveryMinutes, left.Repeat.Until));
        Assert.Contains("every Saturday, every 2 hours from 2:00 AM to 6:00 AM, next on ",
            (await _client.GetChangesAsync(new(Area: ChangeArea.Schedule))).Items[0].Description.Replace('\u202f', ' '));
    }

    [Fact]
    public async Task OnlyMentionsTheLastSkippedTime()
    {
        var finish = new TaskCompletionSource();
        _install = _ => finish.Task;
        await _client.AddScheduleAsync(new(_package.Id, ["PC-1"], false, Night, 0,
            Repeat: new([DayOfWeek.Saturday], new(2, 0), Eastern) { EveryMinutes = 30 }));
        var work = TickAsync(Night);
        for (var i = 0; i < 1000 && (await _client.GetSchedulesAsync()).All(s => s.State != ScheduleState.Running); i++) await Task.Delay(25);
        for (var i = 1; i <= 4; i++) await TickAsync(Night.AddMinutes(i * 30 + 14.5));
        var schedules = await _client.GetSchedulesAsync();
        finish.SetResult();
        await work;
        Assert.Equal(Night.AddHours(2), Assert.Single(schedules, s => s.State == ScheduleState.Ended).StartAt);
        Assert.Single(_deployed);
    }

    [Theory]
    [InlineData("2030-01-07T08:00-05:00", 120, 17, "2030-01-07T09:00-05:00")]
    [InlineData("2030-01-07T09:00-05:00", 120, 17, "2030-01-07T11:00-05:00")]
    [InlineData("2030-01-07T16:59-05:00", 120, 17, "2030-01-07T17:00-05:00")] // The last time counts.
    [InlineData("2030-01-07T17:00-05:00", 120, 17, "2030-01-14T09:00-05:00")]
    [InlineData("2030-01-07T17:00-05:00", 120, null, "2030-01-07T19:00-05:00")]
    [InlineData("2030-01-07T23:00-05:00", 120, null, "2030-01-14T09:00-05:00")] // Never runs into the next day.
    public void FindsTheNextTimeInADay(string after, int minutes, int? until, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected), new WeeklyRepeat([DayOfWeek.Monday], new(9, 0), Eastern)
            { EveryMinutes = minutes, Until = until is { } hour ? new(hour, 0) : null }.GetNext(DateTimeOffset.Parse(after)));

    [Theory]
    [InlineData("2030-03-10T00:00-05:00", 23)] // Clocks skip 2:00.
    [InlineData("2030-11-03T00:00-04:00", 24)] // 1:00 happens twice, but only counts once.
    public void KeepsGoingWhenTheClocksChange(string midnight, int expected)
    {
        var repeat = new WeeklyRepeat([DayOfWeek.Sunday], new(0, 0), Eastern) { EveryMinutes = 60 };
        var times = new List<DateTimeOffset>();
        for (var at = DateTimeOffset.Parse(midnight).AddTicks(-1); (at = repeat.GetNext(at)) < DateTimeOffset.Parse(midnight).AddDays(2);) times.Add(at);
        Assert.Equal(expected, times.Count);
        Assert.Equal(times.Order(), times);
    }

    [Fact]
    public async Task ChangesASchedule()
    {
        var group = await _client.SaveComputerGroupAsync(new(0, "Lab", ["LAB-1"]));
        var added = await AddAsync(240, "PC-1", "PC-2");
        var same = new ScheduleRequest(_package.Id, ["PC-1", "PC-2"], false, Night, 240);
        var changes = (await _client.GetChangesAsync()).Total;
        await _client.EditScheduleAsync(added.Id, same);
        Assert.Equal(changes, (await _client.GetChangesAsync()).Total);

        var revision = (await _client.GetStateAsync(null)).SchedulesRevision;
        await _client.EditScheduleAsync(added.Id, same with
        {
            Computers = ["PC-2", "PC-3"], GroupIds = [group.Id], RetryMinutes = 0, Force = true, StartAt = Night.AddHours(1)
        });
        Assert.NotEqual(revision, (await _client.GetStateAsync(null)).SchedulesRevision);
        var schedule = Assert.Single(await _client.GetSchedulesAsync());
        Assert.Equal((added.Id, "App", Night.AddHours(1), Night.AddHours(1), 0, true),
            (schedule.Id, schedule.Name, schedule.StartAt, schedule.NextAt, schedule.RetryMinutes, schedule.Force));
        var change = (await _client.GetChangesAsync()).Items[0].Description;
        Assert.StartsWith("Changed the schedule. Time: ", change);
        Assert.EndsWith("; Added the group Lab, PC-3; Took out PC-1; PCs that are off: keep trying for 4 hours \u2192 skip; Now reinstalls", change);

        await TickAsync(Night);
        Assert.Empty(_deployed);
        await TickAsync(Night.AddHours(1));
        Assert.Equal(["LAB-1", "PC-2", "PC-3"], _deployed.Order());
        Assert.Contains("finished or was removed", (await Assert.ThrowsAsync<ServerException>(() => _client.EditScheduleAsync(added.Id, same))).Message);
    }

    [Fact]
    public async Task ChangesWhetherAScheduleRepeats()
    {
        var weekly = await AddWeeklyAsync(240, [DayOfWeek.Saturday], "PC-1");
        _off["PC-1"] = true;
        await TickAsync(Night);
        var waiting = Assert.Single(await _client.GetSchedulesAsync(), s => s.State == ScheduleState.Retrying);
        var request = new ScheduleRequest(_package.Id, ["PC-1", "PC-2"], false, Night.AddDays(1), 0, Repeat: new([DayOfWeek.Sunday, DayOfWeek.Monday], new(2, 0), Eastern));
        Assert.Contains("already started", (await Assert.ThrowsAsync<ServerException>(() => _client.EditScheduleAsync(waiting.Id, request))).Message);

        // Whatever already started carries on as it was.
        Assert.Equal(Night.AddDays(1), (await _client.EditScheduleAsync(weekly.Id, request)).StartAt);
        Assert.Equal(["PC-1"], Assert.Single(await _client.GetSchedulesAsync(), s => s.State == ScheduleState.Retrying).Computers);
        _off.Clear();
        await TickAsync(Night.AddMinutes(10));
        Assert.Equal(["PC-1"], _deployed);

        await _client.EditScheduleAsync(weekly.Id, request with { Repeat = null });
        await TickAsync(Night.AddDays(1));
        Assert.Equal(["PC-1", "PC-1", "PC-2"], _deployed.Order());
        Assert.Empty(await _client.GetSchedulesAsync());
    }

    [Fact]
    public async Task RejectsBadChanges()
    {
        var finish = new TaskCompletionSource();
        _install = _ => finish.Task;
        var added = await AddAsync(0, "PC-1");
        var request = new ScheduleRequest(_package.Id, ["PC-1"], false, Night.AddHours(1), 0);
        await Assert.ThrowsAsync<ServerException>(() => _client.EditScheduleAsync(added.Id, request with { Computers = [] }));
        await Assert.ThrowsAsync<ServerException>(() => _client.EditScheduleAsync(added.Id, request with { StartAt = _clock.Now.AddHours(-1) }));
        await Assert.ThrowsAsync<ServerException>(() => _client.EditScheduleAsync(added.Id, request with { GroupIds = [99] }));
        Assert.Equal(Night, Assert.Single(await _client.GetSchedulesAsync()).StartAt);

        var work = TickAsync(Night);
        Assert.Contains("already started", (await Assert.ThrowsAsync<ServerException>(() => _client.EditScheduleAsync(added.Id, request))).Message);
        finish.SetResult();
        await work;
        Assert.Single(_deployed);
    }

    [Fact]
    public async Task RejectsBadRepeats()
    {
        await Assert.ThrowsAsync<ServerException>(() => AddWeeklyAsync(0, [], "PC-1"));
        await Assert.ThrowsAsync<ServerException>(() => AddWeeklyAsync(0, [(DayOfWeek)9], "PC-1"));
        await Assert.ThrowsAsync<ServerException>(() => _client.AddScheduleAsync(
            new(_package.Id, ["PC-1"], false, Night, 0, Repeat: new([DayOfWeek.Monday], new(2, 0), "Nowhere"))));
        WeeklyRepeat often = new([DayOfWeek.Saturday], new(2, 0), Eastern);
        foreach (var bad in new[] { often with { EveryMinutes = 5 }, often with { EveryMinutes = 1440 }, often with { EveryMinutes = 60, Until = new(2, 0) } })
            await Assert.ThrowsAsync<ServerException>(() => _client.AddScheduleAsync(new(_package.Id, ["PC-1"], false, Night, 0, Repeat: bad)));
        // A start in the past only means the next matching day.
        _clock.Now = Night.AddDays(2);
        Assert.Equal(Night.AddDays(7), (await AddWeeklyAsync(0, [DayOfWeek.Saturday], "PC-1")).StartAt);
    }

    [Theory]
    [InlineData("2030-03-03T12:00-05:00", 2, 30, "2030-03-10T03:30-04:00")] // That Sunday has no 2:30.
    [InlineData("2030-03-10T12:00-04:00", 2, 30, "2030-03-17T02:30-04:00")] // Back to normal after.
    [InlineData("2030-10-28T12:00-04:00", 2, 0, "2030-11-03T02:00-05:00")]
    [InlineData("2030-10-28T12:00-04:00", 1, 30, "2030-11-03T01:30-05:00")] // Happens twice that night, but only runs once.
    [InlineData("2030-11-03T01:30-05:00", 1, 30, "2030-11-10T01:30-05:00")]
    public void KeepsTheSameTimeWhenTheClocksChange(string after, int hour, int minute, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected),
            new WeeklyRepeat([DayOfWeek.Sunday], new(hour, minute), Eastern).GetNext(DateTimeOffset.Parse(after)));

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
        for (var i = 0; i < 1000 && (await _client.GetSchedulesAsync()) is [{ State: not ScheduleState.Ended }]; i++) await Task.Delay(25);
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
