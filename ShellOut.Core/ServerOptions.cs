namespace ShellOut.Core;

/// <summary>How the server works, shared by everyone who uses it.</summary>
/// <param name="MaxParallel">How many PCs to deploy to at once. Limits the load on the network and on the share holding the installer.</param>
/// <param name="TimeoutMinutes">How long to wait for each installer or script. Scripts are then stopped.</param>
/// <param name="UpdateCheckHours">How often to check for updates, or 0 to check only when asked.</param>
public sealed record ServerOptions(int MaxParallel = 8, int TimeoutMinutes = 30, int UpdateCheckHours = 6)
{
    /// <returns>Why these can't be used, or null if they can.</returns>
    public string? GetProblem() =>
        MaxParallel is < 1 or > 100 ? "Choose from 1 to 100 PCs at a time."
        : TimeoutMinutes is < 5 or > 1440 ? "Choose a time limit from 5 minutes to 24 hours."
        : UpdateCheckHours is < 0 or > 168 ? "Choose to check for updates at least once a week, or only when asked."
        : null;

    /// <returns>What's different, or blank if nothing is.</returns>
    public string DescribeChangesFrom(ServerOptions before)
    {
        var changes = new List<string>();
        Compare("PCs at a time", before.MaxParallel, MaxParallel, "");
        Compare("Time limit", before.TimeoutMinutes, TimeoutMinutes, " minutes");
        Compare("Hours between update checks", before.UpdateCheckHours, UpdateCheckHours, "");
        return string.Join("; ", changes);

        void Compare(string name, int from, int to, string unit)
        {
            if (from != to) changes.Add($"{name}: {from}{unit} \u2192 {to}{unit}");
        }
    }
}
