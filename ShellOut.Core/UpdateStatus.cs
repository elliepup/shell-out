namespace ShellOut.Core;

public enum UpdateState { NotLinked, NotFound, VersionUnknown, UpToDate, Available }

/// <summary>Whether a newer version of a package's app has been released.</summary>
public sealed record UpdateStatus(UpdateState State, string? LatestVersion = null)
{
    /// <param name="wingetVersion">The latest version in winget, if the package's ID was found there.</param>
    public static UpdateStatus Of(Package package, string? wingetVersion)
    {
        if (package.Web is null && package.WingetId == "") return new(UpdateState.NotLinked);
        var latest = package.Web is null ? wingetVersion : package.WebVersion;
        if (string.IsNullOrEmpty(latest)) return new(UpdateState.NotFound);
        if (!VersionNumber.IsValid(package.Version) || !VersionNumber.IsValid(latest))
            return new(UpdateState.VersionUnknown, latest);
        return new(VersionNumber.Compare(package.Version, latest) < 0 ? UpdateState.Available : UpdateState.UpToDate, latest);
    }
}
