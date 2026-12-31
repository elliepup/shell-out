using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace ShellOut.Core;

/// <summary>Instructions for the runner, saved next to it as job.json.</summary>
[DataContract]
public sealed class Job
{
    [DataMember] public string ServiceName { get; set; } = "";
    [DataMember] public string InstallerName { get; set; } = "";
    [DataMember] public string ExtraArguments { get; set; } = "";
    /// <summary>MSI only. Null means the installer is an EXE.</summary>
    [DataMember] public string? ProductCode { get; set; }
    [DataMember] public string? UpgradeCode { get; set; }
    [DataMember] public bool Force { get; set; }
    /// <summary>Exit codes that mean the installer worked.</summary>
    [DataMember] public int[] SuccessCodes { get; set; } = new int[0];
    [DataMember] public Check[] Checks { get; set; } = new Check[0];
    /// <summary>Scripts only. How long to let it run before stopping it.</summary>
    [DataMember] public int TimeLimitSeconds { get; set; }
    /// <summary>Scripts only. Where to start it, or blank for the runner's own folder.</summary>
    [DataMember] public string StartIn { get; set; } = "";
}

/// <summary>What the runner reports after checking or installing.</summary>
[DataContract]
public sealed class JobOutput
{
    /// <summary>The newest version already on the PC, if any.</summary>
    [DataMember] public string? InstalledVersion { get; set; }
    /// <summary>The package has "already installed" checks, and all of them are met.</summary>
    [DataMember] public bool InstalledChecksMet { get; set; }
    [DataMember] public int ExitCode { get; set; }
    /// <summary>Apps the installer added or changed in Windows' "Installed apps".</summary>
    [DataMember] public string[] ChangedApps { get; set; } = new string[0];
    [DataMember] public string[] FailedChecks { get; set; } = new string[0];
    /// <summary>What a script's error said, if it had one.</summary>
    [DataMember] public string? ScriptError { get; set; }
    /// <summary>The script was stopped because it took too long.</summary>
    [DataMember] public bool TimedOut { get; set; }
    /// <summary>The script was stopped because someone cancelled.</summary>
    [DataMember] public bool WasStopped { get; set; }
    /// <summary>Set if the runner itself failed.</summary>
    [DataMember] public string? Error { get; set; }
}

/// <summary>JSON that works the same in .NET and in the .NET Framework runner.</summary>
public static class JobJson
{
    public static string Write<T>(T value)
    {
        using var stream = new MemoryStream();
        new DataContractJsonSerializer(typeof(T)).WriteObject(stream, value);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static T Read<T>(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream)!;
    }
}
