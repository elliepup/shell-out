using System.Text.RegularExpressions;

namespace ShellOut.Core;

// Saved in the database by name, so don't rename these.
public enum ItemKind { Package, Sequence }
public enum StepKind { Script, Package, Wait, Restart, Copy }

/// <summary>One thing a sequence does.</summary>
public sealed partial record SequenceStep
{
    public const int MaxWaitSeconds = 3600;
    public const int MaxWarnMinutes = 60;

    /// <summary>Stays the same when the step is edited or moved, so changes can be described.</summary>
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public StepKind Kind { get; init; }
    /// <summary>Blank for a name based on what it does.</summary>
    public string Name { get; init; } = "";
    /// <summary>PowerShell, for a script step.</summary>
    public string Script { get; init; } = "";
    /// <summary>Where a script starts on the PC. Blank for the last temporary folder that was copied, if there is one.</summary>
    public string StartIn { get; init; } = "";
    /// <summary>The folder to copy, saved on the server.</summary>
    public string FolderId { get; init; } = "";
    public string FolderName { get; init; } = "";
    public int FolderFiles { get; init; }
    public long FolderSize { get; init; }
    /// <summary>Where to copy the folder to on the PC, or blank for a temporary folder.</summary>
    public string Destination { get; init; } = "";
    public long PackageId { get; init; }
    public int WaitSeconds { get; init; } = 60;
    /// <summary>How long people who are signed in get to save their work before a restart.</summary>
    public int WarnMinutes { get; init; } = 5;
    /// <summary>Only restart if an earlier step said that the PC needs it.</summary>
    public bool OnlyIfNeeded { get; init; }
    /// <summary>Run this even if an earlier step failed, for example to start a service again.</summary>
    public bool AlwaysRun { get; init; }

    /// <param name="packageName">The package's name, for a package step.</param>
    public string GetTitle(string? packageName) => Name.Trim() is { Length: > 0 } name ? name : Kind switch
    {
        StepKind.Script => "Run a script",
        StepKind.Package => $"Install {packageName ?? "a package"}",
        StepKind.Copy => FolderName == "" ? "Copy a folder" : $"Copy {FolderName}",
        StepKind.Restart => OnlyIfNeeded ? "Restart the PC if needed" : "Restart the PC",
        _ => $"Wait {DescribeWait(WaitSeconds)}"
    };

    /// <summary>Such as "12 files, 31 MB".</summary>
    public string DescribeFolder() => (FolderFiles == 1 ? "1 file" : $"{FolderFiles:N0} files") + ", " + (FolderSize switch
    {
        < 1024 * 1024 => $"{Math.Ceiling(FolderSize / 1024d):N0} KB",
        < 1024 * 1024 * 1024 => $"{FolderSize / 1024d / 1024:N0} MB",
        _ => $"{FolderSize / 1024d / 1024 / 1024:N1} GB"
    });

    public static bool IsFolderId(string id) => FolderIdPattern().IsMatch(id);

    [GeneratedRegex(@"^[0-9a-f]{32}\z")]
    private static partial Regex FolderIdPattern();

    /// <summary>A folder on a drive, but not the drive itself.</summary>
    [GeneratedRegex(@"^[A-Za-z]:(\\(?!\.\.?(\\|$))[^\\/:*?""<>|\x00-\x1f]*[^\\/:*?""<>|\x00-\x1f. ])+\\?\z")]
    private static partial Regex DestinationPattern();

    /// <summary>A full path, which can start with a variable such as %ProgramFiles%.</summary>
    [GeneratedRegex(@"^([A-Za-z]:\\|%[A-Za-z0-9_()]+%(\\|\z))[^/:*?""<>|\x00-\x1f]*\z")]
    private static partial Regex StartInPattern();

    public static string DescribeWait(int seconds) => seconds switch
    {
        1 => "1 second",
        60 => "1 minute",
        _ when seconds % 60 == 0 => $"{seconds / 60} minutes",
        _ => $"{seconds} seconds"
    };

    /// <returns>Why the step can't be used, or null if it can.</returns>
    public string? GetProblem() => Kind switch
    {
        StepKind.Script when string.IsNullOrWhiteSpace(Script) => "Enter a script.",
        StepKind.Script when StartIn.Trim() != "" && !StartInPattern().IsMatch(StartIn.Trim()) =>
            "Enter a full path to start in, such as C:\\Tools, or leave it blank.",
        StepKind.Copy when !IsFolderId(FolderId) => "Choose a folder.",
        StepKind.Copy when Destination.Trim() != "" && !DestinationPattern().IsMatch(Destination.Trim()) =>
            "Enter a folder to copy to, such as C:\\Tools, or leave it blank.",
        StepKind.Package when PackageId == 0 => "Choose a package.",
        StepKind.Wait when WaitSeconds is < 1 or > MaxWaitSeconds => "Wait from 1 to 3600 seconds.",
        StepKind.Restart when WarnMinutes is < 0 or > MaxWarnMinutes => "Warn people from 0 to 60 minutes before.",
        _ => null
    };
}

/// <summary>Steps to run in order on each PC.</summary>
public sealed record Sequence(long Id, string Name, IReadOnlyList<SequenceStep> Steps)
{
    public const int MaxSteps = 50;

    /// <summary>Where it's listed in the app, or blank for no group.</summary>
    public string Group { get; init; } = "";

    /// <returns>Why the sequence can't be saved, or null if it can.</returns>
    public string? GetProblem()
    {
        if (Name.Trim() == "") return "Enter a name.";
        if (Steps.Count == 0) return "Add at least one step.";
        if (Steps.Count > MaxSteps) return $"Use at most {MaxSteps} steps.";
        for (var i = 0; i < Steps.Count; i++)
            if (Steps[i].GetProblem() is { } problem) return $"Step {i + 1}: {problem}";
        return null;
    }
}
