using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace ShellOut.Core;

/// <summary>Where the server keeps everything. Packages run as SYSTEM on other PCs, so only admins may write here.</summary>
public sealed record DataFolder(string Root)
{
    /// <summary>For running the server by hand, without installing it.</summary>
    public static DataFolder ForCurrentUser => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShellOut"));

    public static DataFolder ForService => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ShellOut"));

    public string Database => Path.Combine(Root, "shellout.db");
    public string Catalog => Path.Combine(Root, "winget.db");
    public string Packages => Path.Combine(Root, "Packages");
    /// <summary>Folders that sequences copy to PCs.</summary>
    public string Folders => Path.Combine(Root, "Folders");
    public string GetFolder(string id) => Path.Combine(Folders, id);
    public string Logs => Path.Combine(Root, "Logs");
    public string Settings => Path.Combine(Root, "server.json");

    /// <summary>
    /// Copies packages, installers, history, and logs from another folder, which isn't changed.
    /// Does nothing if this folder already has a database.
    /// </summary>
    /// <returns>What happened, one line each.</returns>
    public List<string> ImportFrom(DataFolder source)
    {
        if (File.Exists(Database)) return ["Kept the packages and history the server already has."];
        if (!File.Exists(source.Database)) return [$"No existing packages to move from {source.Root}."];

        Directory.CreateDirectory(Root);
        var temporary = $"{Database}.{Guid.NewGuid():N}.tmp";
        try
        {
            // SQLite's own backup is safe even if the app has the file open.
            using (var from = new SqliteConnection($"Data Source={source.Database};Mode=ReadOnly;Pooling=False"))
            using (var to = new SqliteConnection($"Data Source={temporary};Pooling=False"))
            {
                from.Open();
                to.Open();
                from.BackupDatabase(to);
            }

            var store = new Store(temporary);
            var messages = new List<string>();
            var packages = store.GetPackages();
            foreach (var package in packages.Where(p => !p.InstallerPath.StartsWith(@"\\")))
            {
                if (source.Locate(package.InstallerPath) is not { } installer)
                {
                    messages.Add($"Couldn't find the installer for {package.Name}: {package.InstallerPath}");
                    continue;
                }
                var target = Path.Combine(Packages, "Imported", package.Id.ToString(), Path.GetFileName(package.InstallerPath));
                Copy(installer, target);
                store.SavePackage(package with { InstallerPath = target });
            }
            foreach (var step in store.GetSequences().SelectMany(s => s.Steps).Where(s => s.Kind == StepKind.Copy).DistinctBy(s => s.FolderId))
            {
                var folder = new DirectoryInfo(source.GetFolder(step.FolderId));
                if (!folder.Exists) messages.Add($"Couldn't find the copied folder {step.FolderName}.");
                else foreach (var file in folder.EnumerateFiles("*", Deployer.AllFiles))
                    Copy(file.FullName, Path.Combine(GetFolder(step.FolderId), Path.GetRelativePath(folder.FullName, file.FullName)));
            }
            foreach (var log in store.GetLogPaths())
            {
                if (source.Locate(log) is not { } file) continue;
                var target = Path.Combine(Logs, Path.GetFileName(log));
                Copy(file, target);
                store.ReplaceLogPath(log, target);
            }

            SqliteConnection.ClearAllPools(); // Release the file so it can be renamed.
            File.Move(temporary, Database);
            messages.Insert(0, $"Copied {packages.Count} package(s) and their history from {source.Root}.");
            return messages;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(temporary);
        }
    }

    /// <summary>Finds a file listed in this folder's database, which may have come from another PC.</summary>
    private string? Locate(string path) => GetLocations(path).FirstOrDefault(File.Exists);

    internal IEnumerable<string> GetLocations(string path)
    {
        // Through \\PC\C$, a path such as D:\app.msi means that PC's D drive, not ours.
        if (Regex.Match(Root, @"^(\\\\[^\\]+)\\[A-Za-z]\$(\\|$)") is { Success: true } share)
        {
            if (path.Length > 2 && path[1] == ':') yield return $@"{share.Groups[1].Value}\{path[0]}${path[2..]}";
            yield break;
        }
        // The whole folder may have been moved or copied.
        foreach (var folder in new[] { "Packages", "Logs" })
            if (path.IndexOf($@"\ShellOut\{folder}\", StringComparison.OrdinalIgnoreCase) is >= 0 and var i)
                yield return Path.Combine(Root, path[(i + @"\ShellOut\".Length)..]);
        yield return path;
    }

    private static void Copy(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target, overwrite: true);
    }
}
