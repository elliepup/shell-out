namespace ShellOut.Core;

/// <summary>A group or organizational unit in Active Directory.</summary>
/// <param name="Id">Stays the same if it's renamed or moved.</param>
/// <param name="IsUnit">It's an organizational unit, so it holds the PCs in it and in the units below.</param>
/// <param name="Location">Where it is, to tell apart ones with the same name.</param>
public sealed record DirectoryGroup(Guid Id, string Name, bool IsUnit, string Location);

/// <summary>PCs to deploy to together: either a list someone typed, or whatever is in a group in Active Directory.</summary>
/// <param name="Id">0 until it's saved.</param>
/// <param name="Computers">For Active Directory, the PCs it had when last looked up.</param>
public sealed record ComputerGroup(long Id, string Name, string[] Computers)
{
    /// <summary>Null for a typed list.</summary>
    public DirectoryGroup? Directory { get; init; }
}
