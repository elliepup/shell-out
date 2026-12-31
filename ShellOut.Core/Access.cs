namespace ShellOut.Core;

/// <summary>Something a role can allow. Everyone with a role can see everything.</summary>
// Saved by name, so don't rename these.
public enum Permission { Deploy, Schedule, Groups, Packages, Sequences, Settings, Access }

/// <param name="Id">Stays the same if it's renamed.</param>
public sealed record Role(string Id, string Name, Permission[] Permissions)
{
    public static readonly Role Admin = new("Admin", "Admin", Enum.GetValues<Permission>());
    public static readonly Role Operator = new("Operator", "Operator", [Permission.Deploy, Permission.Schedule, Permission.Groups]);
    public static readonly Role Viewer = new("Viewer", "Viewer", []);
    public static readonly Role[] BuiltIn = [Admin, Operator, Viewer];

    public bool IsBuiltIn => BuiltIn.Any(r => r.Id == Id);

    /// <summary>Such as "Deploy, retry, and cancel; Schedule deployments".</summary>
    public string Describe() => Permissions.Length == Admin.Permissions.Length ? "Can do everything, including choosing who has access."
        : Permissions.Length == 0 ? "Can see everything, but not change anything."
        : $"Can {string.Join("; ", Permissions.Order().Select(p => { var text = Describe(p); return char.ToLowerInvariant(text[0]) + text[1..]; }))}.";

    public static string Describe(Permission permission) => permission switch
    {
        Permission.Deploy => "Deploy, retry, and cancel",
        Permission.Schedule => "Schedule deployments",
        Permission.Groups => "Manage groups of PCs",
        Permission.Packages => "Add and edit packages, and approve updates",
        Permission.Sequences => "Edit sequences and scripts",
        Permission.Settings => "Change server settings and cleanup",
        _ => "Choose who has access"
    };

    /// <returns>Why this is close to full control, or null if it isn't.</returns>
    public static string? GetWarning(Permission permission) => permission switch
    {
        Permission.Packages or Permission.Sequences => "What they change can run as SYSTEM the next time anyone deploys it, or on a schedule.",
        Permission.Access => "They can give themselves every other permission.",
        _ => null
    };
}

/// <summary>A person or group that can use the server.</summary>
/// <param name="Sid">Its Windows security ID, which stays the same if it's renamed.</param>
/// <param name="Name">Such as CORP\Help Desk. The server fills this in.</param>
public sealed record AccessEntry(string Sid, string Name, bool IsGroup, string RoleId);

/// <param name="Roles">The ready-made ones first.</param>
public sealed record AccessState(AccessEntry[] Entries, Role[] Roles);

/// <summary>A person or group that was found by name.</summary>
/// <param name="Account">Such as CORP\ann.</param>
public sealed record AccountMatch(string Sid, string Account, string Name, bool IsGroup, string Location);
