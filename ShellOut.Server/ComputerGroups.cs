using ShellOut.Core;

namespace ShellOut.Server;

/// <summary>Saves groups of PCs, and works out which PCs are in them.</summary>
public sealed class ComputerGroups(Store store, IComputerDirectory directory)
{
    private const int MaxNamesInChange = 20;
    // Keeps a group from being removed while something that uses it is being scheduled.
    private readonly Lock _saving = new();

    public List<ComputerGroup> GetAll() => store.GetComputerGroups();

    public ComputerGroup Save(ComputerGroup group, string user)
    {
        group = group with
        {
            Name = (group.Name ?? "").Trim(),
            // Always looked up here, so the app can't be wrong about what's in it.
            Computers = group.Directory is { } source ? directory.GetComputers(source)
                : BatchDeployer.ParseComputers(string.Join('\n', group.Computers ?? []))
        };
        if (group.Name == "") throw new ServerException("Enter a name.");
        if (group.Name.Length > 60) throw new ServerException("Use a shorter name.");
        if (group.Directory is null && group.Computers.Length == 0) throw new ServerException("Enter at least one computer.");
        lock (_saving)
        {
            var all = store.GetComputerGroups();
            if (all.Any(g => g.Id != group.Id && g.Name.Equals(group.Name, StringComparison.OrdinalIgnoreCase)))
                throw new ServerException($"There's already a group called {group.Name}.");
            var before = group.Id == 0 ? null : all.Find(g => g.Id == group.Id) ?? throw new ServerException("Someone removed that group.");
            group = store.SaveComputerGroup(group);
            if (Describe(before, group) is { Length: > 0 } change)
                store.AddChange(user, ChangeArea.ComputerGroup, before?.Name ?? group.Name, change);
        }
        return group;
    }

    public void Delete(long id, string user)
    {
        lock (_saving)
        {
            if (store.GetSchedules().Find(s => s.State != ScheduleState.Ended && s.GroupIds.Contains(id)) is { } schedule)
                throw new ServerException($"A scheduled deployment of {schedule.Name} uses this group. Change or remove that first, on the Scheduled page.");
            if (store.GetComputerGroups().Find(g => g.Id == id) is not { } group) return;
            store.DeleteComputerGroup(id);
            store.AddChange(user, ChangeArea.ComputerGroup, group.Name,
                group.Directory is null ? $"Removed. It had {List(group.Computers)}" : "Removed");
        }
    }

    /// <summary>Adds or changes a schedule, making sure its groups still exist.</summary>
    public Schedule SaveSchedule(Schedule schedule)
    {
        lock (_saving)
        {
            Find(schedule.GroupIds);
            if (schedule.Id == 0) return store.AddSchedule(schedule);
            store.EditSchedule(schedule);
            return schedule;
        }
    }

    public string[] GetNames(IEnumerable<long> ids) => [.. store.GetComputerGroups().Where(g => ids.Contains(g.Id)).Select(g => g.Name)];

    /// <summary>The PCs in these groups now, along with any others, without duplicates.</summary>
    /// <param name="hasChanged">Whether a group in Active Directory has different PCs from last time.</param>
    /// <exception cref="ServerException">A group was removed.</exception>
    /// <exception cref="DirectoryException">Active Directory can't be reached.</exception>
    public string[] Resolve(IEnumerable<long> ids, IEnumerable<string> others, out bool hasChanged)
    {
        hasChanged = false;
        var computers = new List<string>(others);
        foreach (var group in Find(ids))
        {
            var current = group.Directory is { } source ? directory.GetComputers(source) : group.Computers;
            if (!current.SequenceEqual(group.Computers))
            {
                store.SetGroupComputers(group.Id, current);
                hasChanged = true;
            }
            computers.AddRange(current);
        }
        return BatchDeployer.ParseComputers(string.Join('\n', computers));
    }

    private List<ComputerGroup> Find(IEnumerable<long> ids)
    {
        var all = store.GetComputerGroups();
        return [.. ids.Distinct().Select(id => all.Find(g => g.Id == id)
            ?? throw new ServerException("Someone removed one of the groups."))];
    }

    /// <summary>What was added and taken out, or nothing if they're the same.</summary>
    public static IEnumerable<string> Compare(string[] before, string[] after)
    {
        var added = after.Except(before, StringComparer.OrdinalIgnoreCase).ToArray();
        var removed = before.Except(after, StringComparer.OrdinalIgnoreCase).ToArray();
        if (added.Length > 0) yield return $"Added {List(added)}";
        if (removed.Length > 0) yield return $"Took out {List(removed)}";
    }

    private static string Describe(ComputerGroup? before, ComputerGroup after)
    {
        if (before is null) return $"Added, with {Source(after)}";
        var changes = new List<string>();
        if (before.Name != after.Name) changes.Add($"Name: {before.Name} \u2192 {after.Name}");
        if (before.Directory?.Id != after.Directory?.Id) changes.Add($"PCs: {Source(before)} \u2192 {Source(after)}");
        // What's in Active Directory isn't something people change here.
        else if (after.Directory is null) changes.AddRange(Compare(before.Computers, after.Computers));
        return string.Join("; ", changes);
    }

    private static string Source(ComputerGroup group) => group.Directory is { } source
        ? $"{source.Name} from Active Directory ({source.Location})" : List(group.Computers);

    private static string List(string[] computers) => string.Join(", ", computers.Take(MaxNamesInChange))
        + (computers.Length > MaxNamesInChange ? $", and {computers.Length - MaxNamesInChange} more" : "");
}
