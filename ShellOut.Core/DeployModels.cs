namespace ShellOut.Core;

public enum DeployStage { Connect, Check, Copy, Install, CleanUp }

/// <param name="Fraction">0 to 1 when the stage can measure its progress, otherwise null.</param>
public sealed record DeployProgress(DeployStage Stage, double? Fraction = null);

public sealed record DeployRequest(string Computer, string MsiPath)
{
    public string ExtraArguments { get; init; } = "";
    public IReadOnlyList<Check> Checks { get; init; } = [];
    /// <summary>Install even if the PC already has this version or a newer one.</summary>
    public bool Force { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(30);
}

// Saved in the database by name, so don't rename these.
public enum DeploymentStatus
{
    Running, Succeeded, RebootRequired, Failed, Cancelled, Unknown, AlreadyInstalled, Skipped
}

/// <summary>How a deployment ended, whether or not anything was installed.</summary>
/// <param name="ExitCode">The installer's exit code, or null if it wasn't needed.</param>
public sealed record DeployResult(DeploymentStatus Status, string Message, int? ExitCode = null, string? LogPath = null)
{
    public static DeployResult FromInstaller(int exitCode, IReadOnlyList<string> failedChecks, string? logPath)
    {
        var (status, message) = exitCode switch
        {
            0 => (DeploymentStatus.Succeeded, "Installed successfully."),
            3010 => (DeploymentStatus.RebootRequired, "Installed. The PC needs a restart to finish."),
            1641 => (DeploymentStatus.RebootRequired, "Installed. The installer has started a restart."),
            // Windows Installer codes are standard Windows error codes, so Windows can describe them.
            _ => (DeploymentStatus.Failed,
                $"{new System.ComponentModel.Win32Exception(exitCode).Message.Trim()} (Exit code {exitCode})")
        };
        if (failedChecks.Count > 0)
            (status, message) = (DeploymentStatus.Failed,
                $"The installer finished, but a check wasn't met: {string.Join("; ", failedChecks)}."
                + (status == DeploymentStatus.RebootRequired ? " The PC also needs a restart." : ""));
        return new(status, message, exitCode, logPath);
    }

    /// <returns>Why the PC doesn't need the package, or null if it should be installed.</returns>
    public static DeployResult? FromChecks(string? installedVersion, string packageVersion, bool force,
        IReadOnlyList<string> failedChecks)
    {
        if (!force && installedVersion is not null && VersionNumber.IsValid(packageVersion))
        {
            var order = VersionNumber.Compare(installedVersion, packageVersion);
            if (order == 0)
                return new(DeploymentStatus.AlreadyInstalled, $"Already installed (version {installedVersion}).");
            if (order > 0)
                return new(DeploymentStatus.AlreadyInstalled,
                    $"Already has a newer version ({installedVersion}). This package is {packageVersion}.");
        }
        return failedChecks.Count > 0
            ? new(DeploymentStatus.Skipped, $"Skipped, because a check wasn't met: {string.Join("; ", failedChecks)}.")
            : null;
    }
}

/// <summary>The deployment stopped before the installer reported a result.</summary>
public sealed class DeployException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The installer was started, so the outcome on the PC is unknown.</summary>
    public bool MayStillBeRunning { get; init; }
}
