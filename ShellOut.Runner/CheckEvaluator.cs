using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace ShellOut.Core;

/// <summary>Tests checks against this PC.</summary>
internal static class CheckEvaluator
{
    /// <returns>A description of each check in this phase that wasn't met.</returns>
    public static string[] GetFailures(IEnumerable<Check> checks, CheckPhase phase) =>
        checks.Where(c => c.Phase == phase).Select(GetFailure).OfType<string>().ToArray();

    private static string? GetFailure(Check check)
    {
        try
        {
            var (exists, value) = check.Kind == CheckKind.File ? ReadFile(check) : ReadRegistry(check);
            if (check.Test == CheckTest.DoesNotExist) return exists ? $"{check.Description} (it exists)" : null;
            if (!exists) return $"{check.Description} (not found)";
            if (check.Test == CheckTest.Exists) return null;
            if (value == null) return $"{check.Description} (it has no version)";
            return IsMet(check, value) ? null : $"{check.Description} (found {value})";
        }
        catch (Exception ex)
        {
            return $"{check.Description} (couldn't check: {ex.Message})";
        }
    }

    private static bool IsMet(Check check, string value) => check.Test switch
    {
        CheckTest.VersionAtLeast => VersionNumber.Compare(value, check.Expected) >= 0,
        CheckTest.VersionBelow => VersionNumber.Compare(value, check.Expected) < 0,
        _ when check.Kind == CheckKind.File => VersionNumber.Compare(value, check.Expected) == 0,
        _ => string.Equals(value, NormalizeNumber(check.Expected), StringComparison.OrdinalIgnoreCase)
    };

    private static (bool Exists, string? Value) ReadFile(Check check)
    {
        var path = Environment.ExpandEnvironmentVariables(check.Path);
        if (Directory.Exists(path)) return (true, null);
        if (!File.Exists(path)) return (false, null);
        if (!check.NeedsExpected) return (true, null);
        // The numeric version is reliable. The text version can contain anything.
        var info = FileVersionInfo.GetVersionInfo(path);
        return (true, info.FileVersion == null
            ? null
            : $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}");
    }

    private static (bool Exists, string? Value) ReadRegistry(Check check)
    {
        var subKey = check.Path.Substring(check.Path.IndexOf('\\') + 1);
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = root.OpenSubKey(subKey);
        if (key == null) return (false, null);
        if (check.ValueName == "" && !check.NeedsExpected) return (true, null);
        return key.GetValue(check.ValueName) switch
        {
            null => (false, null),
            int number => (true, unchecked((uint)number).ToString(CultureInfo.InvariantCulture)),
            long number => (true, unchecked((ulong)number).ToString(CultureInfo.InvariantCulture)),
            string[] lines => (true, string.Join(";", lines)),
            byte[] bytes => (true, BitConverter.ToString(bytes).Replace("-", "")),
            var other => (true, other.ToString())
        };
    }

    /// <summary>Accepts numbers the way Registry Editor shows them, such as 0x1f.</summary>
    private static string NormalizeNumber(string text) =>
        text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        && ulong.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var number)
            ? number.ToString(CultureInfo.InvariantCulture)
            : text;
}
