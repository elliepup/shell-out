namespace ShellOut.Core;

/// <summary>Kinds of result to filter the history by.</summary>
public enum HistoryResult { Succeeded, Attention, Failed, Skipped }

// Saved in the database by name, so don't rename these.
public enum ChangeArea { Package, Sequence, Schedule, Settings, ComputerGroup, Access }

/// <summary>Which history to show.</summary>
/// <param name="Search">Words that must all be in the name, computer, message, or account.</param>
/// <param name="Person">The full account that started it, or blank for anyone.</param>
public sealed record HistoryQuery(string Search = "", string Person = "", DateTimeOffset? Since = null,
    ItemKind? Kind = null, HistoryResult? Result = null, int Limit = 200)
{
    /// <returns>Null for a deployment without a result yet.</returns>
    public static HistoryResult? ResultOf(DeploymentStatus status) => status switch
    {
        DeploymentStatus.Running => null,
        DeploymentStatus.Succeeded or DeploymentStatus.AlreadyInstalled => HistoryResult.Succeeded,
        DeploymentStatus.Failed => HistoryResult.Failed,
        DeploymentStatus.Skipped => HistoryResult.Skipped,
        _ => HistoryResult.Attention
    };
}

/// <summary>Which changes to show.</summary>
/// <param name="Search">Words that must all be in the name, description, or account.</param>
/// <param name="Person">The full account that made it, or blank for anyone.</param>
public sealed record ChangeQuery(string Search = "", string Person = "", DateTimeOffset? Since = null,
    ChangeArea? Area = null, int Limit = 200);

/// <summary>The newest matches, and how many there are.</summary>
/// <param name="Total">How many match, counting every category.</param>
/// <param name="Counts">How many match in each category, whichever one was asked for.</param>
/// <param name="People">Everyone there is something from, whether or not it matches.</param>
public sealed record ActivityPage<T, TCategory>(T[] Items, int Total, Dictionary<TCategory, int> Counts, string[] People)
    where TCategory : struct, Enum;
