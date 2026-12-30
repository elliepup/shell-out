namespace ShellOut.Core;

public enum UpdateState { NotLinked, NotFound, VersionUnknown, UpToDate, Available }

/// <summary>Whether a newer version of a package's app has been released.</summary>
public sealed record UpdateStatus(UpdateState State, string? LatestVersion = null)
{
    /// <param name="latest">The package's winget entry, if it was found.</param>
    public static UpdateStatus Of(Package package, WingetPackage? latest)
    {
        if (package.WingetId == "") return new(UpdateState.NotLinked);
        if (latest is null) return new(UpdateState.NotFound);
        if (!VersionNumber.IsValid(package.Version) || !VersionNumber.IsValid(latest.LatestVersion))
            return new(UpdateState.VersionUnknown, latest.LatestVersion);
        return new(VersionNumber.Compare(package.Version, latest.LatestVersion) < 0
            ? UpdateState.Available
            : UpdateState.UpToDate, latest.LatestVersion);
    }
}
