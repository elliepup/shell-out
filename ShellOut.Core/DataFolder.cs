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
                if (!File.Exists(package.InstallerPath))
                {
                    messages.Add($"Couldn't find the installer for {package.Name}: {package.InstallerPath}");
                    continue;
                }
                var target = Path.Combine(Packages, "Imported", package.Id.ToString(), Path.GetFileName(package.InstallerPath));
                Copy(package.InstallerPath, target);
                store.SavePackage(package with { InstallerPath = target });
            }
            foreach (var log in store.GetLogPaths().Where(File.Exists))
            {
                var target = Path.Combine(Logs, Path.GetFileName(log));
                Copy(log, target);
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

    private static void Copy(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target, overwrite: true);
    }
}
