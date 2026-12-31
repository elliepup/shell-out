using System.Collections.Concurrent;
using ShellOut.Core;

namespace ShellOut.Server;

public delegate Task<bool> ReachableFunction(string computer, CancellationToken cancel);

/// <summary>Starts deployments at their scheduled time, then keeps trying PCs that were off.</summary>
public sealed class Scheduler(Store store, Runs runs, ComputerGroups groups, ReachableFunction isReachable, TimeProvider time,
    ILogger<Scheduler> logger) : BackgroundService
{
    public static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(10);
    /// <summary>A deployment meant for 2 AM shouldn't start at 9 AM because the server was off, unless retries allow it.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(15);

    /// <summary>What's being worked on, and its deployment once that has started.</summary>
    private readonly ConcurrentDictionary<long, long?> _active = [];
    /// <summary>Held while choosing what to start, so a schedule can't start twice, after it's removed, or with old details.</summary>
    private readonly Lock _starting = new();
    private long _revision = DateTime.UtcNow.Ticks;

    /// <summary>Changes whenever a schedule does.</summary>
    public long Revision => Interlocked.Read(ref _revision);

    public Schedule Add(ScheduleRequest request, string user)
    {
        var item = runs.FindItem(request.Kind, request.ItemId);
        var schedule = groups.SaveSchedule(Apply(request, new(0, item.Id, item.Name, [], false, default, 0, user, default, Kind: item.Kind)));
        store.AddChange(user, ChangeArea.Schedule, item.Name, $"Scheduled for {Describe(schedule)}");
        Changed();
        return schedule;
    }

    /// <summary>Changes when and where something is deployed, unless it has started. The history then names whoever changed it.</summary>
    public Schedule Edit(long id, ScheduleRequest request, string user)
    {
        lock (_starting)
        {
            var before = store.GetSchedules().Find(s => s.Id == id)
                ?? throw new ServerException("That schedule has finished or was removed.");
            if (before.State != ScheduleState.Waiting || _active.ContainsKey(id))
                throw new ServerException("That deployment has already started, so it can't be changed.");
            var schedule = Apply(request, before with { CreatedBy = user });
            if (DescribeChange(before, schedule) is not { Length: > 0 } change) return before;
            schedule = groups.SaveSchedule(schedule);
            store.AddChange(user, ChangeArea.Schedule, schedule.Name, $"Changed the schedule. {change}");
            Changed();
            return schedule;
        }
    }

    private Schedule Apply(ScheduleRequest request, Schedule schedule)
    {
        var computers = BatchDeployer.ParseComputers(string.Join('\n', request.Computers));
        var groupIds = (request.GroupIds ?? []).Distinct().ToArray();
        if (computers.Length == 0 && groupIds.Length == 0) throw new ServerException("Enter at least one computer or choose a group.");
        var start = request.StartAt;
        if (request.Repeat is { } repeat)
        {
            if (repeat.GetProblem() is { } problem) throw new ServerException(problem);
            var now = time.GetUtcNow();
            start = repeat.GetNext(start > now ? start.AddTicks(-1) : now);
        }
        else if (start < time.GetUtcNow()) throw new ServerException("Choose a time in the future.");
        if (request.RetryMinutes < 0) throw new ServerException("Choose how long to keep trying.");
        return schedule with
        {
            Computers = computers, GroupIds = groupIds, Force = request.Force, StartAt = start, NextAt = start,
            RetryMinutes = request.RetryMinutes, Repeat = request.Repeat
        };
    }

    public void Remove(long id, string user)
    {
        if (store.GetSchedules().Find(s => s.Id == id) is not { } schedule) return;
        lock (_starting) store.DeleteSchedule(id);
        store.AddChange(user, ChangeArea.Schedule, schedule.Name, $"Removed the schedule for {Describe(schedule)}");
        if (_active.TryGetValue(id, out var runId) && runId is { } run) runs.Cancel(run);
        Changed();
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            try
            {
                _ = StartDue(stopping);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Couldn't check the schedule"); // Try again next time.
            }
        } while (await timer.WaitForNextTickAsync(stopping));
    }

    /// <returns>A task that ends when everything it started has.</returns>
    internal Task StartDue(CancellationToken stopping)
    {
        var now = time.GetUtcNow();
        AddDueOccurrences(now);
        Schedule[] due;
        lock (_starting)
            due = [.. store.GetSchedules()
                .Where(s => s.Repeat is null && s.State is ScheduleState.Waiting or ScheduleState.Retrying && s.NextAt <= now)
                .Where(s => _active.TryAdd(s.Id, null))];
        return Task.WhenAll(due.Select(s => Task.Run(() => ProcessAsync(s, stopping), CancellationToken.None)));
    }

    /// <summary>Adds a schedule of its own for each weekly one that's due.</summary>
    private void AddDueOccurrences(DateTimeOffset now)
    {
        lock (_starting)
        {
            var all = store.GetSchedules();
            foreach (var weekly in all.Where(s => s.Repeat is not null && s.NextAt <= now))
            {
                // If the server was off for weeks, only the latest time matters.
                var (due, next) = (weekly.StartAt, weekly.Repeat!.GetNext(weekly.StartAt));
                while (next <= now) (due, next) = (next, weekly.Repeat.GetNext(next));
                var occurrence = weekly with { StartAt = due, ParentId = weekly.Id };

                var earlier = all.Where(s => s.ParentId == weekly.Id).ToArray();
                if (earlier.Any(s => _active.ContainsKey(s.Id)))
                {
                    // It may only be checking whether PCs are back on, so look again in a few seconds.
                    if (now < due + MaxDelay - TimeSpan.FromMinutes(1)) continue;
                    store.AddOccurrence(occurrence with
                    {
                        State = ScheduleState.Ended, Note = "Skipped this time, because the one before was still running."
                    }, next, earlier.Where(s => s.State == ScheduleState.Ended).Select(s => s.Id)); // One note is enough.
                }
                // Takes over from one that's still waiting for PCs, so the same PC isn't done twice at once.
                else store.AddOccurrence(occurrence, next, earlier.Select(s => s.Id));
                Changed();
            }
        }
    }

    /// <summary>Call when a package or sequence gets another name.</summary>
    public void Rename(ItemKind kind, long itemId, string name)
    {
        store.RenameScheduled(kind, itemId, name);
        Changed();
    }

    private async Task ProcessAsync(Schedule schedule, CancellationToken stopping)
    {
        try
        {
            await DeployAsync(schedule, stopping);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Carries on when the server is back.
        }
        catch (ServerException ex)
        {
            End(schedule, ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The scheduled deployment of {Name} failed", schedule.Name);
            End(schedule, $"Something went wrong: {ex.Message}");
        }
        finally
        {
            _active.TryRemove(schedule.Id, out _);
            Changed();
        }
    }

    private async Task DeployAsync(Schedule schedule, CancellationToken stopping)
    {
        var deadline = schedule.StartAt.AddMinutes(schedule.RetryMinutes);
        var computers = schedule.Computers;
        string[] offline = [];

        if (schedule.State == ScheduleState.Waiting)
        {
            var latest = schedule.StartAt + MaxDelay;
            if (time.GetUtcNow() > (deadline > latest ? deadline : latest))
            {
                End(schedule, "Didn't start, because the server wasn't running at the time.");
                return;
            }
            if (schedule.GroupIds.Length > 0)
            {
                try
                {
                    computers = groups.Resolve(schedule.GroupIds, computers, out _);
                }
                catch (DirectoryException ex)
                {
                    logger.LogWarning(ex, "Couldn't look up the PCs for {Name}", schedule.Name);
                    // It's often a short outage, so keep trying for a while. The next check is a few seconds away.
                    if (time.GetUtcNow() < latest - TimeSpan.FromMinutes(1)) return;
                    throw new ServerException($"Didn't start. {ex.Message}", ex);
                }
                if (computers.Length == 0) throw new ServerException("Didn't start, because there were no PCs in its groups.");
                // From here on, only these PCs matter, even if the groups change.
                schedule = schedule with { Computers = computers, GroupIds = [] };
            }
        }
        else
        {
            // Test PCs before starting, so the history doesn't fill up with failures.
            computers = [.. computers.Where(c => !store.HasSucceededSince(schedule.Name, c, schedule.StartAt, schedule.Kind))];
            var reachable = await Task.WhenAll(computers.Select(c => isReachable(c, stopping)));
            offline = [.. computers.Where((_, i) => !reachable[i])];
            computers = [.. computers.Where((_, i) => reachable[i])];
        }

        if (computers.Length > 0)
        {
            if (!store.UpdateSchedule(schedule with { State = ScheduleState.Running })) return; // Just removed.
            Changed();
            var (run, wasCancelled) = await runs.RunToEndAsync(
                new(schedule.ItemId, computers, schedule.Force, schedule.Kind), schedule.CreatedBy, id => _active[schedule.Id] = id);
            if (stopping.IsCancellationRequested) return; // Marked as interrupted when the server next starts.
            if (wasCancelled)
            {
                store.DeleteSchedule(schedule.Id);
                return;
            }
            offline = [.. offline, .. run.Targets.Where(t => t.Result is { IsOffline: true }).Select(t => t.Computer)];
        }

        var now = time.GetUtcNow();
        // With no retries, the history already says which PCs were off.
        if (offline.Length == 0 || schedule.RetryMinutes == 0) store.DeleteSchedule(schedule.Id);
        else if (now >= deadline) End(schedule with { Computers = offline }, "Gave up on these PCs, because they were still off.");
        else
        {
            var next = now + RetryInterval;
            store.UpdateSchedule(schedule with
            {
                State = ScheduleState.Retrying, Computers = offline, NextAt = next < deadline ? next : deadline
            });
        }
    }

    private void End(Schedule schedule, string note) =>
        store.UpdateSchedule(schedule with { State = ScheduleState.Ended, Note = note });

    /// <returns>Blank if nothing changed.</returns>
    private string DescribeChange(Schedule before, Schedule after)
    {
        var changes = new List<string>();
        if (before.StartAt != after.StartAt || DescribeTime(before) != DescribeTime(after) || before.Repeat?.TimeZone != after.Repeat?.TimeZone)
            changes.Add($"Time: {DescribeTime(before)} \u2192 {DescribeTime(after)}");
        changes.AddRange(ComputerGroups.Compare(GetTargets(before), GetTargets(after)));
        if (before.RetryMinutes != after.RetryMinutes)
            changes.Add($"PCs that are off: {DescribeRetry(before.RetryMinutes)} \u2192 {DescribeRetry(after.RetryMinutes)}");
        if (before.Force != after.Force) changes.Add(after.Force ? "Now reinstalls" : "No longer reinstalls");
        return string.Join("; ", changes);

        static string DescribeRetry(int minutes) => minutes == 0 ? "skip"
            : minutes % 60 == 0 ? $"keep trying for {minutes / 60} hours" : $"keep trying for {minutes} minutes";
    }

    private string Describe(Schedule schedule) => $"{DescribeTime(schedule)}{(schedule.Repeat is null ? "" : ",")} on "
        + string.Join(", ", GetTargets(schedule));

    private static string DescribeTime(Schedule schedule) => schedule.Repeat is { } repeat
        ? $"{repeat.Describe()}, next on {schedule.StartAt.LocalDateTime.ToString(repeat.EveryMinutes == 0 ? "d" : "g")}" : $"{schedule.StartAt.LocalDateTime:g}";

    private string[] GetTargets(Schedule schedule) =>
        [.. groups.GetNames(schedule.GroupIds).Select(n => $"the group {n}"), .. schedule.Computers];

    private void Changed() => Interlocked.Increment(ref _revision);
}
