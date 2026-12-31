namespace ShellOut.Core;

public enum DeployStage { Connect, Check, Copy, Install, CleanUp, Script, Wait, Warn, Restart }

/// <param name="Fraction">0 to 1 when the stage can measure its progress, otherwise null.</param>
/// <param name="Step">Which step of a sequence this is, or blank for a package by itself.</param>
public sealed record DeployProgress(DeployStage Stage, double? Fraction = null, string Step = "");

public sealed record DeployRequest(string Computer, string InstallerPath)
{
    public string ExtraArguments { get; init; } = "";
    /// <summary>Exit codes that mean success for this installer, besides the usual ones.</summary>
    public IReadOnlyList<int> SuccessCodes { get; init; } = [];
    public IReadOnlyList<Check> Checks { get; init; } = [];
    /// <summary>Install even if the PC already has this version or a newer one.</summary>
    public bool Force { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(30);
    /// <summary>How old folders from interrupted deployments have to be to remove them, or 0 to leave them.</summary>
    public int LeftoverDays { get; init; }
    /// <summary>Where to save the installer's log.</summary>
    public string LogFolder { get; init; } = DataFolder.ForCurrentUser.Logs;
}

// Saved in the database by name, so don't rename these.
public enum DeploymentStatus
{
    Running, Succeeded, RebootRequired, Failed, Cancelled, Unknown, AlreadyInstalled, Skipped,
    /// <summary>The installer reported success, but there was no other sign that it worked.</summary>
    Unconfirmed
}

/// <summary>How a deployment ended, whether or not anything was installed.</summary>
/// <param name="ExitCode">The installer's exit code, or null if it wasn't needed.</param>
public sealed record DeployResult(DeploymentStatus Status, string Message, int? ExitCode = null, string? LogPath = null)
{
    /// <summary>The PC couldn't be reached, so it's worth trying again later.</summary>
    public bool IsOffline { get; init; }

    /// <summary>Codes that installers commonly use for success. The last two mean a restart is needed.</summary>
    public static readonly int[] UsualSuccessCodes = [0, 3010, 1641];

    public static DeployResult FromInstaller(DeployRequest request, JobOutput output, string? logPath)
    {
        var exitCode = output.ExitCode;
        var failedChecks = output.FailedChecks;
        var isMsi = InstallerType.IsMsi(request.InstallerPath);
        var apps = output.ChangedApps.Length > 3
            ? $"{string.Join(", ", output.ChangedApps.Take(3))} and {output.ChangedApps.Length - 3} more"
            : string.Join(", ", output.ChangedApps);
        var installed = apps == "" ? "Installed successfully." : $"Installed {apps}.";

        var (status, message) = exitCode switch
        {
            0 => (DeploymentStatus.Succeeded, installed),
            3010 => (DeploymentStatus.RebootRequired, $"{installed} The PC needs a restart to finish."),
            1641 => (DeploymentStatus.RebootRequired, $"{installed} The installer has started a restart."),
            _ when request.SuccessCodes.Contains(exitCode) =>
                (DeploymentStatus.Succeeded, $"{installed} (Exit code {exitCode})"),
            // Windows Installer codes are standard Windows error codes, so Windows can describe them.
            _ when isMsi => (DeploymentStatus.Failed,
                $"{new System.ComponentModel.Win32Exception(exitCode).Message.Trim()} (Exit code {exitCode})"),
            // Every EXE defines its own codes.
            _ => (DeploymentStatus.Failed, $"The installer failed with exit code {exitCode}.")
        };
        // Windows Installer's own result can be trusted. An EXE's needs something to back it up.
        var hasProof = isMsi || apps != "" || request.Checks.Any(c => c.Phase == CheckPhase.After);
        if (status == DeploymentStatus.Succeeded && !hasProof)
            (status, message) = (DeploymentStatus.Unconfirmed,
                "The installer reported success, but nothing changed in Installed apps. This version may already "
                + "have been installed. Add an \"after\" check to the package to be sure.");
        if (failedChecks.Length > 0)
            (status, message) = (DeploymentStatus.Failed,
                $"The installer finished, but a check wasn't met: {string.Join("; ", failedChecks)}."
                + (status == DeploymentStatus.RebootRequired ? " The PC also needs a restart." : ""));
        return new(status, message, exitCode, logPath);
    }

    /// <returns>Why the PC doesn't need the package, or null if it should be installed.</returns>
    public static DeployResult? FromChecks(JobOutput output, string? packageVersion, bool force)
    {
        var failedChecks = output.FailedChecks;
        if (!force && output.InstalledVersion is { } installed && VersionNumber.IsValid(packageVersion))
        {
            var order = VersionNumber.Compare(installed, packageVersion!);
            if (order == 0)
                return new(DeploymentStatus.AlreadyInstalled, $"Already installed (version {installed}).");
            if (order > 0)
                return new(DeploymentStatus.AlreadyInstalled,
                    $"Already has a newer version ({installed}). This package is {packageVersion}.");
        }
        if (!force && output.InstalledChecksMet)
            return new(DeploymentStatus.AlreadyInstalled, "Already installed, according to the package's checks.");
        return failedChecks.Length > 0
            ? new(DeploymentStatus.Skipped, $"Skipped, because a check wasn't met: {string.Join("; ", failedChecks)}.")
            : null;
    }
}

/// <summary>The deployment stopped before the installer reported a result.</summary>
public sealed class DeployException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The installer was started, so the outcome on the PC is unknown.</summary>
    public bool MayStillBeRunning { get; init; }

    /// <summary>The PC couldn't be reached at all.</summary>
    public bool IsOffline { get; init; }
}
