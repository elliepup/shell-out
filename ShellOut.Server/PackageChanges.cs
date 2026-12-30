using ShellOut.Core;

namespace ShellOut.Server;

/// <summary>Words the difference between two versions of a package, for the record of who changed what.</summary>
internal static class PackageChanges
{
    /// <returns>Blank if nothing changed.</returns>
    public static string Describe(Package? before, Package after)
    {
        if (before is null) return $"Added, using {after.InstallerPath}" + (after.Arguments == "" ? "" : $" with options {after.Arguments}");
        var changes = new List<string>();
        Compare("Name", before.Name, after.Name);
        Compare("Group", before.Group, after.Group);
        Compare("Version", before.Version, after.Version);
        Compare("Installer", before.InstallerPath, after.InstallerPath);
        Compare("Options", before.Arguments, after.Arguments);
        Compare("Success codes", string.Join(", ", before.SuccessCodes), string.Join(", ", after.SuccessCodes));
        Compare("Winget ID", before.WingetId, after.WingetId);
        Compare("Web page", Describe(before.Web), Describe(after.Web));
        Compare("Checks", Describe(before.Checks), Describe(after.Checks));
        return string.Join("; ", changes);

        void Compare(string field, string from, string to)
        {
            if (from != to) changes.Add($"{field}: {Show(from)} \u2192 {Show(to)}");
        }
    }

    private static string Show(string value) => value == "" ? "(blank)" : value;

    private static string Describe(WebRule? rule) =>
        rule is null ? "" : $"{rule.PageUrl}, version after \"{rule.TextBefore}\", link \"{rule.Link}\"";

    private static string Describe(IEnumerable<Check> checks) => string.Join(", ", checks.Select(c => $"{c.Phase}: {c.Description}"));
}
