using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace ShellOut.Core;

public static class VersionNumber
{
    /// <summary>True if the text starts with a version, such as "25.01", "v3.0.21" or "1.2.3 beta".</summary>
    public static bool IsValid(string? text) => Parse(text) != null;

    /// <summary>Compares number by number, treating missing parts as zero, so 25.1 equals 25.01.0.</summary>
    /// <exception cref="FormatException">Either isn't a version.</exception>
    public static int Compare(string left, string right)
    {
        var a = Parse(left) ?? throw new FormatException($"\"{left}\" isn't a version number.");
        var b = Parse(right) ?? throw new FormatException($"\"{right}\" isn't a version number.");
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var order = (i < a.Length ? a[i] : 0).CompareTo(i < b.Length ? b[i] : 0);
            if (order != 0) return order;
        }
        return 0;
    }

    private static decimal[]? Parse(string? text)
    {
        var match = Regex.Match(text ?? "", @"^\s*v?([0-9]{1,20}(\.[0-9]{1,20})*)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Split('.').Select(decimal.Parse).ToArray() : null;
    }
}
