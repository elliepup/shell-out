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
    [DataMember] public string MsiName { get; set; } = "";
    [DataMember] public string ExtraArguments { get; set; } = "";
    [DataMember] public string ProductCode { get; set; } = "";
    [DataMember] public string? UpgradeCode { get; set; }
    [DataMember] public bool Force { get; set; }
    [DataMember] public Check[] Checks { get; set; } = new Check[0];
}

/// <summary>What the runner reports after checking or installing.</summary>
[DataContract]
public sealed class JobOutput
{
    /// <summary>The newest version already on the PC, if any.</summary>
    [DataMember] public string? InstalledVersion { get; set; }
    [DataMember] public int ExitCode { get; set; }
    [DataMember] public string[] FailedChecks { get; set; } = new string[0];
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
