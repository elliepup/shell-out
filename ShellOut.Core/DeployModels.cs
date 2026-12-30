namespace ShellOut.Core;

public enum DeployStage { Connect, Copy, Install, CleanUp }

/// <param name="Fraction">0 to 1 when the stage can measure its progress, otherwise null.</param>
public sealed record DeployProgress(DeployStage Stage, double? Fraction = null);

public sealed record DeployRequest(string Computer, string MsiPath)
{
    public string ExtraArguments { get; init; } = "";
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(30);
}

/// <summary>The installer ran to completion, whether or not it succeeded.</summary>
public sealed record DeployResult(int ExitCode, string? LogPath, string? Warning)
{
    public bool RebootRequired => ExitCode is 3010 or 1641;
    public bool Success => ExitCode == 0 || RebootRequired;

    public string Summary => ExitCode switch
    {
        0 => "Installed successfully.",
        3010 => "Installed. The PC needs a restart to finish.",
        1641 => "Installed. The installer has started a restart.",
        // Windows Installer codes are standard Windows error codes, so Windows can describe them.
        _ => new System.ComponentModel.Win32Exception(ExitCode).Message
    };
}

/// <summary>The deployment stopped before the installer reported a result.</summary>
public sealed class DeployException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The installer was started, so the outcome on the PC is unknown.</summary>
    public bool MayStillBeRunning { get; init; }
}
