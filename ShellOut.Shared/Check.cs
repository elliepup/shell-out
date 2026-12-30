using System;
using System.Linq;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;

namespace ShellOut.Core;

// Saved in the database by name, so don't rename these.
public enum CheckPhase
{
    /// <summary>Skip the PC unless this is met.</summary>
    Before,
    /// <summary>Report a failure unless this is met.</summary>
    After,
    /// <summary>The package is already installed if all of these are met.</summary>
    Installed
}
public enum CheckKind { File, Registry }
public enum CheckTest { Exists, DoesNotExist, EqualTo, VersionAtLeast, VersionBelow }

/// <summary>A condition tested on the target PC, before or after installing, or to see if it is needed.</summary>
[DataContract]
public sealed record Check
{
    [DataMember] public CheckPhase Phase { get; init; }
    [DataMember] public CheckKind Kind { get; init; }
    /// <summary>A file, folder, or registry key. Environment variables work in file paths.</summary>
    [DataMember] public string Path { get; init; } = "";
    /// <summary>Registry only. Blank means the key itself, or its default value when comparing.</summary>
    [DataMember] public string ValueName { get; init; } = "";
    [DataMember] public CheckTest Test { get; init; }
    /// <summary>What to compare with: a file's version, or a registry value's data.</summary>
    [DataMember] public string Expected { get; init; } = "";

    public bool NeedsExpected => Test is not (CheckTest.Exists or CheckTest.DoesNotExist);

    public string Description
    {
        get
        {
            var subject = Kind == CheckKind.Registry && ValueName != "" ? $"{Path} > {ValueName}" : Path;
            return Test switch
            {
                CheckTest.Exists => $"{subject} exists",
                CheckTest.DoesNotExist => $"{subject} doesn't exist",
                CheckTest.EqualTo when Kind == CheckKind.File => $"{subject} is version {Expected}",
                CheckTest.EqualTo => $"{subject} is {Expected}",
                CheckTest.VersionAtLeast => $"{subject} is version {Expected} or later",
                _ => $"{subject} is older than version {Expected}"
            };
        }
    }

    /// <returns>What's wrong with the check, or null if it can be used.</returns>
    public string? GetProblem()
    {
        if (Kind == CheckKind.File && !Regex.IsMatch(Path, @"^([A-Za-z]:\\|%[^%]+%)"))
            return @"Enter a full path, such as C:\Program Files\App\app.exe.";
        if (Kind == CheckKind.Registry)
        {
            // The check runs as SYSTEM, so "current user" wouldn't be the person using the PC.
            if (Regex.IsMatch(Path, @"^(HKCU|HKEY_CURRENT_USER)(\\|$)", RegexOptions.IgnoreCase))
                return "Current user keys can't be checked. Use a key under HKLM.";
            if (!Regex.IsMatch(Path, @"^(HKLM|HKEY_LOCAL_MACHINE)\\[^\\]", RegexOptions.IgnoreCase))
                return @"Enter a key under HKLM, such as HKLM\SOFTWARE\App.";
        }
        var needsVersion = Test is CheckTest.VersionAtLeast or CheckTest.VersionBelow
            || (Test == CheckTest.EqualTo && Kind == CheckKind.File);
        if (needsVersion && !VersionNumber.IsValid(Expected)) return "Enter a version number, such as 3.0.21.";
        return null;
    }
}
