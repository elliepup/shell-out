using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace ShellOut.Core;

/// <param name="Id">0 until the package is saved.</param>
public sealed record Package(long Id, string Name, string InstallerPath, string Arguments)
{
    /// <summary>The version of the saved installer, or blank if unknown.</summary>
    public string Version { get; init; } = "";
    /// <summary>The app to check for updates, such as VideoLAN.VLC, or blank for none.</summary>
    public string WingetId { get; init; } = "";
    /// <summary>A page to check for updates instead of winget.</summary>
    public WebRule? Web { get; init; }
    /// <summary>The version last seen on that page, or blank if it hasn't been read.</summary>
    public string WebVersion { get; init; } = "";
    public IReadOnlyList<int> SuccessCodes { get; init; } = [];
    public IReadOnlyList<Check> Checks { get; init; } = [];
    /// <summary>Where it's listed in the app, or blank for no group.</summary>
    public string Group { get; init; } = "";
}

/// <param name="StartedBy">The Windows account that asked for it, or blank for older entries.</param>
public sealed record HistoryEntry(string Name, string Computer, DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt, DeployResult Result, string StartedBy, ItemKind Kind = ItemKind.Package);

// Saved in the database by name, so don't rename these.
public enum ScheduleState
{
    Waiting, Running,
    /// <summary>Waiting for the remaining PCs to come online.</summary>
    Retrying,
    /// <summary>Didn't go as planned. Kept until someone removes it, so they see the note.</summary>
    Ended
}

/// <summary>
/// A deployment that starts by itself. It's deleted once it finishes normally.
/// A weekly one stays, and adds a separate schedule each time it's due, which then works like any other.
/// </summary>
/// <param name="ItemId">The package or sequence to deploy.</param>
/// <param name="Name">What that was called at the time.</param>
/// <param name="Computers">The PCs still to do.</param>
/// <param name="NextAt">When to start, or when to try the remaining PCs again.</param>
/// <param name="Note">What went wrong, if it has ended.</param>
public sealed record Schedule(long Id, long ItemId, string Name, string[] Computers, bool Force,
    DateTimeOffset StartAt, int RetryMinutes, string CreatedBy, DateTimeOffset NextAt,
    ScheduleState State = ScheduleState.Waiting, string Note = "", ItemKind Kind = ItemKind.Package)
{
    /// <summary>Groups whose PCs are added at the start. Empty after that, because the PCs are then in the list.</summary>
    public long[] GroupIds { get; init; } = [];
    /// <summary>When it repeats, or null if it only runs once. The start is then the next time.</summary>
    public WeeklyRepeat? Repeat { get; init; }
    /// <summary>The weekly schedule that added this one, or 0.</summary>
    public long ParentId { get; init; }
}

/// <summary>Something a person changed, kept so it's clear who did what.</summary>
/// <param name="Subject">What was changed, such as a package's name.</param>
/// <param name="Description">A summary on the first line, sometimes followed by details.</param>
public sealed record Change(DateTimeOffset At, string Account, string Subject, string Description, ChangeArea Area);

/// <summary>Saves packages, sequences, schedules, and deployment history in a SQLite file. Safe to use from several threads.</summary>
public sealed class Store
{
    // SQLite allows one writer at a time and can fail, rather than wait, when several start together.
    private readonly Lock _lock = new();
    private readonly string _connectionString;
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        IgnoreReadOnlyProperties = true
    };

    public Store(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        Execute("""
            CREATE TABLE IF NOT EXISTS packages (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                msi_path TEXT NOT NULL,
                arguments TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS deployments (
                id INTEGER PRIMARY KEY,
                package_name TEXT NOT NULL,
                msi_path TEXT NOT NULL,
                arguments TEXT NOT NULL,
                computer TEXT NOT NULL,
                started_at TEXT NOT NULL,
                finished_at TEXT,
                status TEXT NOT NULL,
                exit_code INTEGER,
                message TEXT NOT NULL,
                log_path TEXT);
            CREATE TABLE IF NOT EXISTS schedules (
                id INTEGER PRIMARY KEY,
                package_id INTEGER NOT NULL,
                package_name TEXT NOT NULL,
                computers TEXT NOT NULL,
                force INTEGER NOT NULL,
                start_at TEXT NOT NULL,
                retry_minutes INTEGER NOT NULL,
                created_by TEXT NOT NULL,
                next_at TEXT NOT NULL,
                state TEXT NOT NULL,
                note TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS changes (
                id INTEGER PRIMARY KEY,
                at TEXT NOT NULL,
                account TEXT NOT NULL,
                subject TEXT NOT NULL,
                description TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS sequences (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                steps TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS computer_groups (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                computers TEXT NOT NULL,
                directory TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS unused_installers (
                path TEXT PRIMARY KEY,
                since TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS options (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                value TEXT NOT NULL);
            """);
        // Columns added since the first version.
        AddColumn("packages", "checks", "[]");
        AddColumn("packages", "success_codes", "[]");
        AddColumn("packages", "version", "");
        AddColumn("packages", "winget_id", "");
        AddColumn("packages", "web_rule", "null");
        AddColumn("packages", "web_version", "");
        AddColumn("deployments", "started_by", "");
        AddColumn("deployments", "kind", "Package");
        AddColumn("schedules", "kind", "Package");
        AddColumn("schedules", "group_ids", "[]");
        AddColumn("schedules", "repeat", "null");
        AddColumn("schedules", "parent_id", "0");
        AddColumn("packages", "group_name", "");
        AddColumn("sequences", "group_name", "");
        // Earlier versions didn't record the area, but how they worded a change shows it.
        if (AddColumn("changes", "area", "Package"))
            Execute("""
                UPDATE changes SET area = CASE
                    WHEN subject = 'Server settings' THEN 'Settings'
                    WHEN description LIKE 'Scheduled for %' OR description LIKE 'Removed the schedule for %' THEN 'Schedule'
                    WHEN subject IN (SELECT name FROM sequences)
                        OR subject IN (SELECT subject FROM changes WHERE description LIKE 'Added, with % step%') THEN 'Sequence'
                    ELSE 'Package' END
                """);
    }

    /// <summary>Adds a text column, if the database doesn't have it yet.</summary>
    /// <returns>Whether it had to be added.</returns>
    private bool AddColumn(string table, string name, string defaultValue)
    {
        if (Query($"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $name",
                r => r.GetInt64(0), ("$name", name))[0] > 0) return false;
        Execute($"ALTER TABLE {table} ADD COLUMN {name} TEXT NOT NULL DEFAULT '{defaultValue}'");
        return true;
    }

    public List<Package> GetPackages() => Query(
        "SELECT id, name, msi_path, arguments, checks, success_codes, version, winget_id, web_rule, web_version, group_name FROM packages ORDER BY name COLLATE NOCASE, id",
        r => new Package(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3))
        {
            Checks = JsonSerializer.Deserialize<Check[]>(r.GetString(4), Json) ?? [],
            SuccessCodes = JsonSerializer.Deserialize<int[]>(r.GetString(5), Json) ?? [],
            Version = r.GetString(6),
            WingetId = r.GetString(7),
            Web = JsonSerializer.Deserialize<WebRule>(r.GetString(8), Json),
            WebVersion = r.GetString(9),
            Group = r.GetString(10)
        });

    /// <summary>Adds the package, or updates it if it already has an ID.</summary>
    public Package SavePackage(Package package)
    {
        (string, object?)[] values =
        [
            ("$name", package.Name), ("$msi", package.InstallerPath), ("$args", package.Arguments),
            ("$checks", JsonSerializer.Serialize(package.Checks, Json)),
            ("$codes", JsonSerializer.Serialize(package.SuccessCodes, Json)),
            ("$version", package.Version), ("$winget", package.WingetId),
            ("$web", JsonSerializer.Serialize(package.Web, Json)), ("$webVersion", package.WebVersion),
            ("$group", package.Group)
        ];
        if (package.Id == 0)
            return package with
            {
                Id = Query("""
                    INSERT INTO packages (name, msi_path, arguments, checks, success_codes, version, winget_id,
                        web_rule, web_version, group_name)
                    VALUES ($name, $msi, $args, $checks, $codes, $version, $winget, $web, $webVersion, $group) RETURNING id
                    """, r => r.GetInt64(0), values)[0]
            };

        Execute("""
            UPDATE packages SET name = $name, msi_path = $msi, arguments = $args, checks = $checks,
                success_codes = $codes, version = $version, winget_id = $winget,
                web_rule = $web, web_version = $webVersion, group_name = $group WHERE id = $id
            """,
            [.. values, ("$id", package.Id)]);
        return package;
    }

    /// <summary>Records what a page says without touching the rest of the package, which may be being edited.</summary>
    public void SetWebVersion(long id, string version) =>
        Execute("UPDATE packages SET web_version = $version WHERE id = $id", ("$version", version), ("$id", id));

    /// <summary>Deletes the package. Its deployment history is kept.</summary>
    public void DeletePackage(long id) => Execute("DELETE FROM packages WHERE id = $id", ("$id", id));

    public List<Sequence> GetSequences() => Query("SELECT id, name, steps, group_name FROM sequences ORDER BY name COLLATE NOCASE, id",
        r => new Sequence(r.GetInt64(0), r.GetString(1), JsonSerializer.Deserialize<SequenceStep[]>(r.GetString(2), Json) ?? [])
            { Group = r.GetString(3) });

    /// <summary>Adds the sequence, or updates it if it already has an ID.</summary>
    public Sequence SaveSequence(Sequence sequence)
    {
        (string, object?)[] values = [("$name", sequence.Name), ("$steps", JsonSerializer.Serialize(sequence.Steps, Json)),
            ("$group", sequence.Group)];
        if (sequence.Id == 0)
            return sequence with
            {
                Id = Query("INSERT INTO sequences (name, steps, group_name) VALUES ($name, $steps, $group) RETURNING id", r => r.GetInt64(0), values)[0]
            };
        Execute("UPDATE sequences SET name = $name, steps = $steps, group_name = $group WHERE id = $id", [.. values, ("$id", sequence.Id)]);
        return sequence;
    }

    /// <summary>Deletes the sequence. Its deployment history is kept.</summary>
    public void DeleteSequence(long id) => Execute("DELETE FROM sequences WHERE id = $id", ("$id", id));

    /// <summary>Records the start, so there is still a trace if the app closes before the result.</summary>
    /// <returns>The ID to pass to <see cref="FinishDeployment"/>.</returns>
    public long StartDeployment(Package package, string computer, string startedBy = "") =>
        StartDeployment(ItemKind.Package, package.Name, package.InstallerPath, package.Arguments, computer, startedBy);

    /// <inheritdoc cref="StartDeployment(Package, string, string)"/>
    public long StartDeployment(Sequence sequence, string computer, string startedBy = "") =>
        StartDeployment(ItemKind.Sequence, sequence.Name, "", "", computer, startedBy);

    private long StartDeployment(ItemKind kind, string name, string installer, string arguments, string computer, string startedBy) => Query("""
        INSERT INTO deployments (kind, package_name, msi_path, arguments, computer, started_at, status, message, started_by)
        VALUES ($kind, $name, $msi, $args, $computer, $now, $status, '', $by) RETURNING id
        """,
        r => r.GetInt64(0), ("$kind", kind.ToString()), ("$name", name), ("$msi", installer), ("$args", arguments),
        ("$computer", computer), ("$now", Now()), ("$status", nameof(DeploymentStatus.Running)),
        ("$by", startedBy))[0];

    /// <summary>Records which step a deployment is on.</summary>
    public void SetDeploymentProgress(long id, string step) =>
        Execute("UPDATE deployments SET message = $step WHERE id = $id", ("$step", step), ("$id", id));

    public void FinishDeployment(long id, DeployResult result) => Execute("""
        UPDATE deployments SET finished_at = $now, status = $status, exit_code = $code,
            message = $message, log_path = $log WHERE id = $id
        """,
        ("$now", Now()), ("$status", result.Status.ToString()), ("$code", result.ExitCode),
        ("$message", result.Message), ("$log", result.LogPath), ("$id", id));

    /// <summary>Newest first.</summary>
    public List<HistoryEntry> GetHistory(HistoryQuery? query = null)
    {
        query ??= new();
        var filter = FilterHistory(query);
        if (query.Result is { } result)
            filter.Add($"status IN ({string.Join(", ", Enum.GetValues<DeploymentStatus>()
                .Where(s => HistoryQuery.ResultOf(s) == result).Select(s => $"'{s}'"))})");
        return Query($"""
            SELECT package_name, computer, started_at, finished_at, status, message, exit_code, log_path, started_by, kind
            FROM deployments {filter.Where} ORDER BY id DESC LIMIT $limit
            """,
            r => new HistoryEntry(r.GetString(0), r.GetString(1), r.GetDateTimeOffset(2),
                r.IsDBNull(3) ? null : r.GetDateTimeOffset(3),
                new DeployResult(Enum.Parse<DeploymentStatus>(r.GetString(4)), r.GetString(5),
                    r.IsDBNull(6) ? null : r.GetInt32(6), r.IsDBNull(7) ? null : r.GetString(7)), r.GetString(8),
                Enum.Parse<ItemKind>(r.GetString(9))),
            [.. filter.Values, ("$limit", ClampLimit(query.Limit))]);
    }

    public ActivityPage<HistoryEntry, HistoryResult> GetHistoryPage(HistoryQuery query)
    {
        var filter = FilterHistory(query);
        var statuses = Query($"SELECT status, COUNT(*) FROM deployments {filter.Where} GROUP BY status",
            r => (Result: HistoryQuery.ResultOf(Enum.Parse<DeploymentStatus>(r.GetString(0))), Count: r.GetInt32(1)), [.. filter.Values]);
        return new([.. GetHistory(query)], statuses.Sum(s => s.Count),
            statuses.Where(s => s.Result is not null).GroupBy(s => s.Result!.Value).ToDictionary(g => g.Key, g => g.Sum(s => s.Count)),
            GetPeople("deployments", "started_by"));
    }

    private static Filter FilterHistory(HistoryQuery query)
    {
        var filter = new Filter(query.Search, query.Person, "started_by", query.Since, "started_at",
            ["package_name", "computer", "message", "started_by"]);
        if (query.Kind is { } kind) filter.Add("kind = $kind", ("$kind", kind.ToString()));
        return filter;
    }

    private string[] GetPeople(string table, string column) =>
        [.. Query($"SELECT DISTINCT {column} FROM {table} WHERE {column} <> '' ORDER BY {column} COLLATE NOCASE", r => r.GetString(0))];

    private static int ClampLimit(int limit) => Math.Clamp(limit, 1, 5000);

    /// <summary>Builds the conditions that history and changes have in common.</summary>
    private sealed class Filter
    {
        private readonly List<string> _conditions = [];

        public Filter(string? search, string? person, string personColumn, DateTimeOffset? since, string dateColumn, string[] columns)
        {
            foreach (var word in (search ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(10))
            {
                var name = $"$word{Values.Count}";
                // These characters mean something to LIKE, but not to the person searching.
                var pattern = word.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
                Add($"({string.Join(" OR ", columns.Select(c => $@"{c} LIKE {name} ESCAPE '\'"))})", (name, $"%{pattern}%"));
            }
            if (!string.IsNullOrEmpty(person)) Add($"{personColumn} = $person COLLATE NOCASE", ("$person", person));
            // Dates are saved in one format and time zone, so they sort as text.
            if (since is { } from) Add($"{dateColumn} >= $since", ("$since", Format(from)));
        }

        public List<(string, object?)> Values { get; } = [];
        public string Where => _conditions.Count == 0 ? "" : "WHERE " + string.Join(" AND ", _conditions);

        public void Add(string condition, params (string, object?)[] values)
        {
            _conditions.Add(condition);
            Values.AddRange(values);
        }
    }

    /// <summary>Call when the server starts, because nothing can still be running then.</summary>
    public void MarkInterrupted() => Execute("""
        UPDATE deployments SET finished_at = $now, status = $unknown,
            message = CASE WHEN message = '' THEN 'Shell Out stopped before this finished, so its result is unknown.'
                ELSE 'Shell Out stopped during this step, so its result is unknown and later steps didn''t run: ' || message END WHERE status = $running;
        UPDATE schedules SET state = 'Ended', note = 'The server stopped partway through. See History for the PCs it got to.'
            WHERE state = 'Running';
        """,
        ("$now", Now()), ("$unknown", nameof(DeploymentStatus.Unknown)), ("$running", nameof(DeploymentStatus.Running)));

    /// <summary>Whether a PC already got the package or sequence, for example because someone deployed it by hand.</summary>
    public bool HasSucceededSince(string name, string computer, DateTimeOffset since, ItemKind kind = ItemKind.Package) => Query("""
        SELECT started_at FROM deployments WHERE kind = $kind AND package_name = $name AND computer = $computer COLLATE NOCASE
            AND status IN ('Succeeded', 'RebootRequired', 'AlreadyInstalled', 'Unconfirmed')
        """,
        r => r.GetDateTimeOffset(0), ("$kind", kind.ToString()), ("$name", name), ("$computer", computer)).Any(t => t >= since);

    /// <summary>Soonest first.</summary>
    public List<Schedule> GetSchedules() => [.. Query("""
        SELECT id, package_id, package_name, computers, force, start_at, retry_minutes, created_by, next_at, state, note, kind, group_ids, repeat, parent_id
        FROM schedules
        """,
        r => new Schedule(r.GetInt64(0), r.GetInt64(1), r.GetString(2),
            JsonSerializer.Deserialize<string[]>(r.GetString(3), Json) ?? [], r.GetBoolean(4), r.GetDateTimeOffset(5),
            r.GetInt32(6), r.GetString(7), r.GetDateTimeOffset(8), Enum.Parse<ScheduleState>(r.GetString(9)), r.GetString(10),
            Enum.Parse<ItemKind>(r.GetString(11)))
            {
                GroupIds = JsonSerializer.Deserialize<long[]>(r.GetString(12), Json) ?? [],
                Repeat = JsonSerializer.Deserialize<WeeklyRepeat>(r.GetString(13), Json), ParentId = r.GetInt64(14)
            })
        .OrderBy(s => s.NextAt)];

    public Schedule AddSchedule(Schedule schedule) => schedule with
    {
        Id = Query("""
            INSERT INTO schedules (package_id, package_name, computers, force, start_at, retry_minutes, created_by,
                next_at, state, note, kind, group_ids, repeat, parent_id)
            VALUES ($item, $name, $computers, $force, $start, $retry, $by, $next, $state, $note, $kind, $groups, $repeat, $parent) RETURNING id
            """, r => r.GetInt64(0),
            ("$item", schedule.ItemId), ("$name", schedule.Name), ("$kind", schedule.Kind.ToString()),
            ("$computers", JsonSerializer.Serialize(schedule.Computers, Json)), ("$force", schedule.Force),
            ("$start", Format(schedule.StartAt)), ("$retry", schedule.RetryMinutes), ("$by", schedule.CreatedBy),
            ("$next", Format(schedule.NextAt)), ("$state", schedule.State.ToString()), ("$note", schedule.Note),
            ("$groups", JsonSerializer.Serialize(schedule.GroupIds, Json)),
            ("$repeat", JsonSerializer.Serialize(schedule.Repeat, Json)), ("$parent", schedule.ParentId))[0]
    };

    /// <summary>Saves what someone changed about a schedule, which isn't the package or sequence.</summary>
    public void EditSchedule(Schedule schedule) => Execute("""
        UPDATE schedules SET computers = $computers, group_ids = $groups, force = $force, start_at = $start, next_at = $next,
            retry_minutes = $retry, repeat = $repeat, created_by = $by
        WHERE id = $id
        """,
        ("$computers", JsonSerializer.Serialize(schedule.Computers, Json)), ("$groups", JsonSerializer.Serialize(schedule.GroupIds, Json)),
        ("$force", schedule.Force), ("$start", Format(schedule.StartAt)), ("$next", Format(schedule.NextAt)),
        ("$retry", schedule.RetryMinutes), ("$repeat", JsonSerializer.Serialize(schedule.Repeat, Json)),
        ("$by", schedule.CreatedBy), ("$id", schedule.Id));

    /// <summary>Saves how far a schedule has got.</summary>
    /// <returns>False if it was removed in the meantime.</returns>
    public bool UpdateSchedule(Schedule schedule) => Query("""
        UPDATE schedules SET computers = $computers, group_ids = $groups, next_at = $next, state = $state, note = $note
        WHERE id = $id RETURNING id
        """, r => r.GetInt64(0),
        ("$computers", JsonSerializer.Serialize(schedule.Computers, Json)), ("$next", Format(schedule.NextAt)),
        ("$state", schedule.State.ToString()), ("$note", schedule.Note), ("$id", schedule.Id),
        ("$groups", JsonSerializer.Serialize(schedule.GroupIds, Json))).Count > 0;

    /// <summary>Moves a weekly schedule to its next time and adds a separate one for this time, both or neither.</summary>
    /// <param name="replaced">Earlier ones it added, which this one takes over from.</param>
    public void AddOccurrence(Schedule occurrence, DateTimeOffset next, IEnumerable<long> replaced) => Execute($"""
        BEGIN IMMEDIATE;
        DELETE FROM schedules WHERE id IN ({string.Join(", ", replaced)});
        INSERT INTO schedules (package_id, package_name, computers, force, start_at, retry_minutes, created_by,
            next_at, state, note, kind, group_ids, repeat, parent_id)
        SELECT package_id, package_name, computers, force, $start, retry_minutes, created_by, $start, $state, $note, kind, group_ids, 'null', id
            FROM schedules WHERE id = $parent;
        UPDATE schedules SET start_at = $next, next_at = $next WHERE id = $parent;
        COMMIT;
        """,
        ("$start", Format(occurrence.StartAt)), ("$state", occurrence.State.ToString()), ("$note", occurrence.Note),
        ("$parent", occurrence.ParentId), ("$next", Format(next)));

    /// <summary>Keeps schedules in step with the name of what they deploy.</summary>
    public void RenameScheduled(ItemKind kind, long itemId, string name) => Execute(
        "UPDATE schedules SET package_name = $name WHERE kind = $kind AND package_id = $id",
        ("$name", name), ("$kind", kind.ToString()), ("$id", itemId));

    public void DeleteSchedule(long id) => Execute("DELETE FROM schedules WHERE id = $id", ("$id", id));

    public List<ComputerGroup> GetComputerGroups() => Query(
        "SELECT id, name, computers, directory FROM computer_groups ORDER BY name COLLATE NOCASE",
        r => new ComputerGroup(r.GetInt64(0), r.GetString(1), JsonSerializer.Deserialize<string[]>(r.GetString(2), Json) ?? [])
            { Directory = JsonSerializer.Deserialize<DirectoryGroup>(r.GetString(3), Json) });

    /// <returns>The group with its new ID, if it didn't have one.</returns>
    public ComputerGroup SaveComputerGroup(ComputerGroup group)
    {
        (string, object?)[] values = [("$name", group.Name), ("$computers", JsonSerializer.Serialize(group.Computers, Json)),
            ("$directory", JsonSerializer.Serialize(group.Directory, Json))];
        if (group.Id == 0)
            return group with
            {
                Id = Query("INSERT INTO computer_groups (name, computers, directory) VALUES ($name, $computers, $directory) RETURNING id",
                    r => r.GetInt64(0), values)[0]
            };
        Execute("UPDATE computer_groups SET name = $name, computers = $computers, directory = $directory WHERE id = $id",
            [.. values, ("$id", group.Id)]);
        return group;
    }

    public void SetGroupComputers(long id, string[] computers) => Execute("UPDATE computer_groups SET computers = $computers WHERE id = $id",
        ("$computers", JsonSerializer.Serialize(computers, Json)), ("$id", id));

    public void DeleteComputerGroup(long id) => Execute("DELETE FROM computer_groups WHERE id = $id", ("$id", id));

    public ServerOptions GetOptions() =>
        Query("SELECT value FROM options", r => JsonSerializer.Deserialize<ServerOptions>(r.GetString(0), Json)).FirstOrDefault() ?? new();

    public void SaveOptions(ServerOptions options) => Execute(
        "INSERT INTO options (id, value) VALUES (1, $value) ON CONFLICT (id) DO UPDATE SET value = $value",
        ("$value", JsonSerializer.Serialize(options, Json)));

    public void AddChange(string account, ChangeArea area, string subject, string description) => Execute(
        "INSERT INTO changes (at, account, area, subject, description) VALUES ($at, $account, $area, $subject, $description)",
        ("$at", Now()), ("$account", account), ("$area", area.ToString()), ("$subject", subject), ("$description", description));

    /// <summary>Newest first.</summary>
    public ActivityPage<Change, ChangeArea> GetChangesPage(ChangeQuery query)
    {
        var filter = new Filter(query.Search, query.Person, "account", query.Since, "at", ["subject", "description", "account"]);
        var counts = Query($"SELECT area, COUNT(*) FROM changes {filter.Where} GROUP BY area",
            r => (Area: Enum.Parse<ChangeArea>(r.GetString(0)), Count: r.GetInt32(1)), [.. filter.Values]).ToDictionary(c => c.Area, c => c.Count);
        if (query.Area is { } area) filter.Add("area = $area", ("$area", area.ToString()));
        var changes = Query($"SELECT at, account, subject, description, area FROM changes {filter.Where} ORDER BY id DESC LIMIT $limit",
            r => new Change(r.GetDateTimeOffset(0), r.GetString(1), r.GetString(2), r.GetString(3), Enum.Parse<ChangeArea>(r.GetString(4))),
            [.. filter.Values, ("$limit", ClampLimit(query.Limit))]);
        return new([.. changes], counts.Values.Sum(), counts, GetPeople("changes", "account"));
    }

    /// <returns>How many were deleted.</returns>
    public int DeleteHistory(DateTimeOffset before) => Query("DELETE FROM deployments WHERE started_at < $before AND status <> $running RETURNING id",
        r => r.GetInt64(0), ("$before", Format(before)), ("$running", nameof(DeploymentStatus.Running))).Count;

    /// <summary>Installers on the server that no package uses, and when that was first noticed.</summary>
    public Dictionary<string, DateTimeOffset> GetUnusedInstallers() =>
        Query("SELECT path, since FROM unused_installers", r => (r.GetString(0), r.GetDateTimeOffset(1))).ToDictionary(x => x.Item1, x => x.Item2);

    public void AddUnusedInstaller(string path, DateTimeOffset since) =>
        Execute("INSERT OR IGNORE INTO unused_installers (path, since) VALUES ($path, $since)", ("$path", path), ("$since", Format(since)));

    public void ForgetUnusedInstallers(IEnumerable<string> paths)
    {
        foreach (var path in paths.ToArray()) Execute("DELETE FROM unused_installers WHERE path = $path", ("$path", path));
    }

    public List<string> GetLogPaths() =>
        Query("SELECT DISTINCT log_path FROM deployments WHERE log_path IS NOT NULL", r => r.GetString(0));

    internal void ReplaceLogPath(string from, string to) =>
        Execute("UPDATE deployments SET log_path = $to WHERE log_path = $from", ("$from", from), ("$to", to));

    private static string Now() => Format(DateTimeOffset.UtcNow);

    private static string Format(DateTimeOffset time) => time.ToUniversalTime().ToString("O");

    private void Execute(string sql, params (string, object?)[] parameters)
    {
        using var held = _lock.EnterScope();
        using var connection = new SqliteConnection(_connectionString);
        using var command = Prepare(connection, sql, parameters);
        command.ExecuteNonQuery();
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string, object?)[] parameters)
    {
        using var held = _lock.EnterScope();
        using var connection = new SqliteConnection(_connectionString);
        using var command = Prepare(connection, sql, parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(read(reader));
        return rows;
    }

    private static SqliteCommand Prepare(SqliteConnection connection, string sql, (string, object?)[] parameters)
    {
        connection.Open();
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}
