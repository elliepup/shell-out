using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;

namespace ShellOut.Core;

/// <summary>Reads the apps installed for all users, as listed in Windows' "Installed apps".</summary>
internal static class InstalledApps
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <returns>Each app's name and version, by a key that stays the same when it's updated.</returns>
    public static Dictionary<string, string> Read()
    {
        var apps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var list = root.OpenSubKey(UninstallKey);
            foreach (var id in list?.GetSubKeyNames() ?? new string[0])
            {
                using var app = list!.OpenSubKey(id);
                // Windows hides entries that have no name or are marked as system components.
                if (app?.GetValue("DisplayName") is not string name || name.Trim() == "") continue;
                if (app.GetValue("SystemComponent") is 1) continue;
                apps[$@"{view}\{id}"] = Describe(name.Trim(), (app.GetValue("DisplayVersion") as string)?.Trim());
            }
        }
        return apps;
    }

    /// <returns>Apps that were added, or whose name or version changed.</returns>
    public static string[] GetChanges(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after) =>
        after.Where(app => !before.TryGetValue(app.Key, out var old) || old != app.Value)
            .Select(app => app.Value).Distinct().OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Many apps already include the version in their name.</summary>
    internal static string Describe(string name, string? version) =>
        string.IsNullOrEmpty(version) || name.Contains(version!) ? name : $"{name} {version}";
}
