using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using ShellOut.Core;

namespace ShellOut.Server;

/// <summary>What someone can do, from all the roles that apply to them.</summary>
public sealed record Grant(string[] Roles, Permission[] Permissions);

/// <summary>Knows who can use the server and what they can do. Changes apply right away.</summary>
public sealed class AccessList
{
    private readonly DataFolder _data;
    private readonly string _pipeName;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private ServerSettings _settings;
    private DateTime _readAt;

    public AccessList(DataFolder data, string pipeName, ILogger<AccessList> logger)
    {
        (_data, _pipeName, _logger) = (data, pipeName, logger);
        _readAt = File.GetLastWriteTimeUtc(data.Settings);
        _settings = ServerSettings.Read(data);
    }

    public AccessState State
    {
        get
        {
            var settings = GetSettings();
            return new([.. settings.Entries.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)],
                [.. Role.BuiltIn, .. settings.Roles.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)]);
        }
    }

    /// <returns>Null if they don't have access.</returns>
    public Grant? GetGrant(Caller caller) => GetGrant(caller, GetSettings());

    private static Grant? GetGrant(Caller caller, ServerSettings settings)
    {
        // They control the server's files anyway, and it means nobody can be locked out for good.
        if (caller.IsAdministrator) return new([Role.Admin.Name], Role.Admin.Permissions);
        var roles = settings.Entries.Where(e => caller.Sids.Contains(e.Sid, StringComparer.OrdinalIgnoreCase))
            .Select(e => settings.FindRole(e.RoleId)).OfType<Role>().DistinctBy(r => r.Id).ToArray();
        return roles.Length == 0 ? null : new([.. roles.Select(r => r.Name)], [.. roles.SelectMany(r => r.Permissions).Distinct().Order()]);
    }

    /// <summary>Gives a person or group a role, or changes it.</summary>
    /// <returns>The entry, and what changed. Blank if nothing did.</returns>
    public (AccessEntry Entry, string Change) Save(AccessEntry entry, Caller caller)
    {
        SecurityIdentifier sid;
        try
        {
            sid = new(entry.Sid ?? "");
            // Looked up here, so the app can't show a different name from the one that gets access.
            entry = entry with { Sid = sid.Value, Name = sid.Translate(typeof(NTAccount)).Value };
        }
        catch (SystemException ex) // It isn't an ID, nobody has it, or the domain can't be reached.
        {
            throw new ServerException("The server couldn't find that person or group. Choose it again.", ex);
        }
        if (IsNearlyEveryone(sid)) throw new ServerException($"{entry.Name} is nearly everyone. Choose a smaller group.");
        var change = "";
        Update(caller, settings =>
        {
            var role = settings.FindRole(entry.RoleId) ?? throw new ServerException("Someone removed that role. Choose another one.");
            var before = settings.Entries.FirstOrDefault(e => e.Sid == entry.Sid);
            change = before is null ? $"Gave access as {role.Name}"
                : before.RoleId == entry.RoleId ? "" : $"Role: {settings.FindRole(before.RoleId)?.Name} \u2192 {role.Name}";
            return settings with { Access = [.. settings.Entries.Where(e => e.Sid != entry.Sid), entry] };
        });
        return (entry, change);
    }

    /// <returns>Who it was, or null if they already didn't have access.</returns>
    public AccessEntry? Remove(string sid, Caller caller)
    {
        AccessEntry? removed = null;
        Update(caller, settings =>
        {
            removed = settings.Entries.FirstOrDefault(e => e.Sid == sid);
            return settings with { Access = [.. settings.Entries.Where(e => e.Sid != sid)] };
        });
        return removed;
    }

    /// <summary>Adds or changes a custom role.</summary>
    /// <returns>The role, and what changed. Blank if nothing did.</returns>
    public (Role Role, string Change) SaveRole(Role role, Caller caller)
    {
        role = role with { Name = (role.Name ?? "").Trim(), Permissions = [.. (role.Permissions ?? []).Distinct().Order()] };
        if (role.Name == "") throw new ServerException("Enter a name.");
        if (role.Name.Length > 60) throw new ServerException("Use a shorter name.");
        if (role.Permissions.Any(p => !Enum.IsDefined(p))) throw new ServerException("Choose what the role can do.");
        if (role.IsBuiltIn) throw new ServerException("The ready-made roles can't be changed. Add a new one instead.");
        var change = "";
        Update(caller, settings =>
        {
            if (settings.Roles.Concat(Role.BuiltIn).Any(r => r.Id != role.Id && r.Name.Equals(role.Name, StringComparison.OrdinalIgnoreCase)))
                throw new ServerException($"There's already a role called {role.Name}.");
            var before = string.IsNullOrEmpty(role.Id) ? null
                : settings.Roles.FirstOrDefault(r => r.Id == role.Id) ?? throw new ServerException("Someone removed that role.");
            if (before is null) role = role with { Id = Guid.NewGuid().ToString("N") };
            change = Describe(before, role);
            return settings with { Roles = [.. settings.Roles.Where(r => r.Id != role.Id), role] };
        });
        return (role, change);
    }

    public Role? RemoveRole(string id, Caller caller)
    {
        Role? removed = null;
        Update(caller, settings =>
        {
            removed = settings.Roles.FirstOrDefault(r => r.Id == id);
            if (settings.Entries.FirstOrDefault(e => e.RoleId == id) is { } user)
                throw new ServerException($"{user.Name} has this role. Give them another one first.");
            return settings with { Roles = [.. settings.Roles.Where(r => r.Id != id)] };
        });
        return removed;
    }

    private static string Describe(Role? before, Role after)
    {
        if (before is null) return $"Added. {after.Describe()}";
        var changes = new List<string>();
        if (before.Name != after.Name) changes.Add($"Name: {before.Name} \u2192 {after.Name}");
        changes.AddRange(after.Permissions.Except(before.Permissions).Select(p => $"Now allowed: {Role.Describe(p)}"));
        changes.AddRange(before.Permissions.Except(after.Permissions).Select(p => $"No longer allowed: {Role.Describe(p)}"));
        return string.Join("; ", changes);
    }

    private void Update(Caller caller, Func<ServerSettings, ServerSettings> change)
    {
        lock (_lock)
        {
            // Someone may have used the command line since.
            var settings = change(GetSettings());
            if (GetGrant(caller, settings)?.Permissions.Contains(Permission.Access) != true)
                throw new ServerException("You'd no longer be able to choose who has access. Ask someone else who can to do this.");
            settings.Save(_data);
            (_settings, _readAt) = (settings, File.GetLastWriteTimeUtc(_data.Settings));
            ApplyToPipe(settings);
        }
    }

    private ServerSettings GetSettings()
    {
        lock (_lock)
        {
            var changedAt = File.GetLastWriteTimeUtc(_data.Settings);
            if (changedAt == _readAt) return _settings;
            try
            {
                _settings = ServerSettings.Read(_data);
                _readAt = changedAt;
                ApplyToPipe(_settings);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                _logger.LogWarning(ex, "Couldn't read who has access, so nothing changed");
            }
            return _settings;
        }
    }

    /// <summary>Windows checks who can connect against one list for the whole pipe, which can be replaced while it's in use.</summary>
    private void ApplyToPipe(ServerSettings settings)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", _pipeName, PipeAccessRights.ReadWrite | PipeAccessRights.ChangePermissions,
                PipeOptions.None, TokenImpersonationLevel.Anonymous, HandleInheritability.None);
            pipe.Connect(5000);
            pipe.SetAccessControl(CreateSecurity(settings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // Roles are checked separately, so nobody who was removed can do anything.
            _logger.LogWarning(ex, "New people can't connect until the service restarts");
        }
    }

    internal static PipeSecurity CreateSecurity(ServerSettings settings)
    {
        var security = new PipeSecurity();
        // Windows lets other PCs open pipes unless told otherwise.
        if (!settings.AllowRemote)
            security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        foreach (var sid in settings.Entries.Select(e => new SecurityIdentifier(e.Sid)).Append(new(WellKnownSidType.BuiltinAdministratorsSid, null)))
            security.AddAccessRule(new(sid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }

    private static bool IsNearlyEveryone(SecurityIdentifier sid) => new[]
    {
        WellKnownSidType.WorldSid, WellKnownSidType.AuthenticatedUserSid, WellKnownSidType.AnonymousSid, WellKnownSidType.NetworkSid,
        WellKnownSidType.InteractiveSid, WellKnownSidType.BuiltinUsersSid, WellKnownSidType.BuiltinGuestsSid, WellKnownSidType.AccountDomainUsersSid,
        WellKnownSidType.AccountComputersSid, WellKnownSidType.AccountGuestSid, WellKnownSidType.AccountDomainGuestsSid
    }.Any(sid.IsWellKnown);
}
