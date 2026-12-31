using ShellOut.Core;

namespace ShellOut.Server;

/// <summary>Words the difference between two versions of a sequence, for the record of who changed what.</summary>
internal static class SequenceChanges
{
    /// <returns>A summary on the first line, then any details. Blank if nothing changed.</returns>
    public static string Describe(Sequence? before, Sequence after, Func<long, string?> getPackageName)
    {
        var details = new List<string>();
        if (before is null)
        {
            foreach (var step in after.Steps) details.Add(DescribeNew(step));
            return Join([$"Added, with {(after.Steps.Count == 1 ? "1 step" : $"{after.Steps.Count} steps")}"]);
        }

        var changes = new List<string>();
        if (before.Name != after.Name) changes.Add($"Name: {before.Name} \u2192 {after.Name}");
        if (before.Group != after.Group) changes.Add($"Group: {Show(before.Group)} \u2192 {Show(after.Group)}");
        foreach (var step in before.Steps.Where(s => Find(after, s) is null)) changes.Add($"Removed step \"{Title(step)}\"");
        foreach (var step in after.Steps)
        {
            if (Find(before, step) is not { } old)
            {
                changes.Add($"Added step \"{Title(step)}\"");
                details.Add(DescribeNew(step));
            }
            else if (old != step)
            {
                changes.Add($"Changed step \"{Title(step)}\"");
                details.Add(DescribeChange(old, step));
            }
        }
        var kept = before.Steps.Where(s => Find(after, s) is not null).Select(s => s.Id);
        if (!kept.SequenceEqual(after.Steps.Where(s => Find(before, s) is not null).Select(s => s.Id)))
        {
            changes.Add("Changed the order");
            details.Add("New order: " + string.Join(", ", after.Steps.Select(Title)));
        }
        return changes.Count == 0 ? "" : Join(changes);

        string Join(List<string> summary) => string.Join("\n\n", details.Prepend(string.Join("; ", summary)));
        string Show(string group) => group == "" ? "(blank)" : group;
        string Title(SequenceStep step) => step.GetTitle(getPackageName(step.PackageId));

        string ShowPath(string path, string blank) => path == "" ? blank : path;

        string DescribeNew(SequenceStep step) => Title(step) + (step.AlwaysRun ? " (runs even if an earlier step fails)" : "")
            + (step.Kind == StepKind.Copy ? $"\n{step.DescribeFolder()}, to {ShowPath(step.Destination, "a temporary folder")}" : "")
            + (step.StartIn != "" ? $"\nStarts in {step.StartIn}" : "")
            + (step.Kind == StepKind.Script ? "\n" + string.Join("\n", Lines(step.Script).Select(l => "+ " + l)) : "");

        string DescribeChange(SequenceStep old, SequenceStep step)
        {
            var lines = new List<string> { Title(step) };
            if (Title(old) != Title(step)) lines.Add($"Name: {Title(old)} \u2192 {Title(step)}");
            if (old.FolderId != step.FolderId) lines.Add($"Folder: {old.FolderName}, {old.DescribeFolder()} \u2192 {step.FolderName}, {step.DescribeFolder()}");
            if (old.Destination != step.Destination)
                lines.Add($"Copy to: {ShowPath(old.Destination, "a temporary folder")} \u2192 {ShowPath(step.Destination, "a temporary folder")}");
            if (old.StartIn != step.StartIn) lines.Add($"Start in: {ShowPath(old.StartIn, "(automatic)")} \u2192 {ShowPath(step.StartIn, "(automatic)")}");
            if (old.PackageId != step.PackageId)
                lines.Add($"Package: {getPackageName(old.PackageId) ?? "(removed)"} \u2192 {getPackageName(step.PackageId) ?? "(removed)"}");
            if (old.WaitSeconds != step.WaitSeconds) lines.Add($"Wait: {old.WaitSeconds} seconds \u2192 {step.WaitSeconds} seconds");
            if (old.WarnMinutes != step.WarnMinutes) lines.Add($"Warning before restarting: {old.WarnMinutes} minutes \u2192 {step.WarnMinutes} minutes");
            if (old.OnlyIfNeeded != step.OnlyIfNeeded)
                lines.Add(step.OnlyIfNeeded ? "Now only restarts if an earlier step needs it" : "Now always restarts");
            if (old.AlwaysRun != step.AlwaysRun)
                lines.Add(step.AlwaysRun ? "Now runs even if an earlier step fails" : "No longer runs if an earlier step fails");
            if (old.Script != step.Script) lines.AddRange(CompareLines(Lines(old.Script), Lines(step.Script)));
            return string.Join("\n", lines);
        }
    }

    public static string DescribeRemoved(Sequence sequence, Func<long, string?> getPackageName) => string.Join("\n\n",
        sequence.Steps.Select(s => s.GetTitle(getPackageName(s.PackageId)) + (s.Kind == StepKind.Script
            ? "\n" + string.Join("\n", Lines(s.Script).Select(l => "- " + l)) : "")).Prepend("Removed"));

    private static SequenceStep? Find(Sequence sequence, SequenceStep step) => sequence.Steps.FirstOrDefault(s => s.Id == step.Id);

    private static string[] Lines(string text) => text.ReplaceLineEndings("\n").Split('\n');

    /// <returns>Lines taken out, marked with a minus, and lines added, marked with a plus.</returns>
    internal static List<string> CompareLines(string[] before, string[] after)
    {
        var start = 0;
        while (start < before.Length && start < after.Length && before[start] == after[start]) start++;
        var end = 0;
        while (end < before.Length - start && end < after.Length - start && before[^(end + 1)] == after[^(end + 1)]) end++;
        var (old, now) = (before[start..^end], after[start..^end]);

        var result = new List<string>();
        // Comparing every pair of lines would take too much memory for huge changes.
        if ((long)old.Length * now.Length > 4_000_000)
            return [.. old.Select(l => "- " + l), .. now.Select(l => "+ " + l)];

        // The longest run of lines that both have, in order. Everything else was taken out or added.
        var common = new int[old.Length + 1, now.Length + 1];
        for (var i = old.Length - 1; i >= 0; i--)
            for (var j = now.Length - 1; j >= 0; j--)
                common[i, j] = old[i] == now[j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
        for (int i = 0, j = 0; i < old.Length || j < now.Length;)
        {
            if (i < old.Length && j < now.Length && old[i] == now[j]) (i, j) = (i + 1, j + 1);
            else if (j == now.Length || (i < old.Length && common[i + 1, j] >= common[i, j + 1])) result.Add("- " + old[i++]);
            else result.Add("+ " + now[j++]);
        }
        return result;
    }
}
