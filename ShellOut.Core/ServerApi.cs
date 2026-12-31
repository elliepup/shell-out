using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShellOut.Core;

/// <summary>What the app and server send each other.</summary>
public static class ServerApi
{
    /// <summary>Raise this when a change would confuse an older app or server.</summary>
    public const int Version = 13;
    public const string PipeName = "ShellOut";

    public static readonly JsonSerializerOptions Json = Configure(new(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions options)
    {
        options.Converters.Add(new JsonStringEnumConverter());
        options.IgnoreReadOnlyProperties = true;
        return options;
    }
}

/// <summary>Asked for often, so it only says whether the longer lists have changed.</summary>
/// <param name="Account">The Windows account that deployments use.</param>
/// <param name="Run">The deployment that was asked for, or the latest one.</param>
public sealed record ServerState(int ApiVersion, string Account, long PackagesRevision, long HistoryRevision,
    long SchedulesRevision, DateTimeOffset? UpdatesCheckedAt, bool IsCheckingUpdates, string? UpdateError, RunState? Run)
{
    /// <summary>What the person asking can do.</summary>
    public Permission[] Permissions { get; init; } = [];
    /// <summary>The names of their roles.</summary>
    public string[] Roles { get; init; } = [];
}

/// <param name="WebError">Why the package's web page couldn't be checked, if it couldn't.</param>
public sealed record PackageState(Package Package, UpdateStatus Update, string? WebError);

public sealed record ItemReference(ItemKind Kind, long Id);

/// <param name="Group">Where to list the items, or blank for no group.</param>
public sealed record GroupRequest(ItemReference[] Items, string Group);

/// <param name="ItemId">The package or sequence to deploy.</param>
/// <param name="Force">Reinstall packages that are already installed.</param>
public sealed record RunRequest(long ItemId, string[] Computers, bool Force, ItemKind Kind = ItemKind.Package);

/// <param name="RetryMinutes">How long after the start to keep trying PCs that are off, or 0 to try once.</param>
/// <param name="Repeat">Makes it start again on certain days, for the first time at or after <paramref name="StartAt"/>.</param>
/// <param name="GroupIds">Groups of PCs to deploy to as well. Which PCs are in them is looked up at the start.</param>
public sealed record ScheduleRequest(long ItemId, string[] Computers, bool Force, DateTimeOffset StartAt, int RetryMinutes,
    ItemKind Kind = ItemKind.Package, long[]? GroupIds = null, WeeklyRepeat? Repeat = null);

public sealed record ComputersRequest(long[] GroupIds, string[] Computers);

/// <summary>A deployment of one package or sequence to some PCs.</summary>
public sealed record RunState(long Id, string Name, bool IsFinished, RunTarget[] Targets);

/// <param name="Progress">Null while waiting for its turn.</param>
/// <param name="InstallSeconds">How long the installer, script, wait, or restart has been running.</param>
public sealed record RunTarget(string Computer, DeployProgress? Progress, double InstallSeconds, DeployResult? Result);

/// <param name="CurrentInstaller">The package's installer now, to compare who signed it.</param>
public sealed record DownloadRequest(AppRelease Release, AppInstaller Installer, string CurrentInstaller);

/// <summary>Sent repeatedly during a download. The last one has a result or an error.</summary>
public sealed record DownloadUpdate(double Fraction, DownloadResult? Result = null, string? Error = null);

/// <param name="Path">Where the installer is on the server.</param>
public sealed record DownloadResult(string Path, string? Signer, string? CurrentSigner, string? FileVersion);

/// <summary>A folder that has been copied to the server.</summary>
public sealed record CopiedFolder(string Id, string Name, int Files, long Size);

/// <summary>The server couldn't be reached or refused a request. The message is meant for the user.</summary>
public sealed class ServerException(string message, Exception? inner = null) : Exception(message, inner);
