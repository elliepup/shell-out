using ShellOut.Core;

namespace ShellOut.Server;

/// <summary>Once a day, deletes installers and folders that nothing uses anymore, and history that's older than anyone wants to keep.</summary>
public sealed class Cleanup(DataFolder data, Store store, Runs runs, TimeProvider time, ILogger<Cleanup> logger) : BackgroundService
{
    private const int MaxNamesInChange = 20;
    // Keeps an installer from being deleted while someone is choosing it.
    private readonly Lock _cleaning = new();

    /// <summary>Call before using an installer, which then gets the full time again.</summary>
    public void Keep(string installer)
    {
        lock (_cleaning)
            if (GetKey(installer) is { } key) store.ForgetUnusedInstallers([key]);
    }

    /// <inheritdoc cref="Keep"/>
    public void KeepFolder(string id)
    {
        lock (_cleaning) store.ForgetUnusedInstallers([GetFolderKey(id)]);
    }

    public void Run()
    {
        lock (_cleaning)
        {
            var options = store.GetOptions();
            // Even if they're kept, notice when they stop being used, in case that changes.
            Try(() => CleanInstallers(options.InstallerDays));
            if (options.HistoryDays > 0) Try(() => CleanHistory(time.GetUtcNow().AddDays(-options.HistoryDays)));
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
        do await Task.Run(Run, CancellationToken.None); while (await timer.WaitForNextTickAsync(stopping));
    }

    private void CleanInstallers(int days)
    {
        var now = time.GetUtcNow();
        var used = store.GetPackages().Select(p => GetKey(p.InstallerPath)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var known = store.GetUnusedInstallers();
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deleted = new List<string>();

        var usedFolders = store.GetSequences().SelectMany(s => s.Steps).Select(s => s.FolderId).ToHashSet();
        var deletedFolders = 0;
        foreach (var folder in GetFolders(data.Folders))
        {
            var name = Path.GetFileName(folder);
            // Ones that were never finished have an ending after the ID.
            if (!SequenceStep.IsFolderId(Path.GetFileNameWithoutExtension(name)) || usedFolders.Contains(name)) continue;
            var key = GetFolderKey(name);
            found.Add(key);
            if (!known.TryGetValue(key, out var since)) store.AddUnusedInstaller(key, now);
            else if (days > 0 && since <= now.AddDays(-days))
                Try(() =>
                {
                    Directory.Delete(folder, recursive: true);
                    found.Remove(key);
                    deletedFolders++;
                });
        }
        if (deletedFolders > 0)
            store.AddChange("Shell Out", ChangeArea.Settings, "Cleanup", $"Deleted {(deletedFolders == 1 ? "a copied folder" : $"{deletedFolders} copied folders")} "
                + $"that no sequence had used for {days} days");

        // Exactly where uploads, downloads, and imports are saved. Anything else isn't ours.
        foreach (var folder in GetFolders(data.Packages).SelectMany(GetFolders))
        {
            foreach (var file in new DirectoryInfo(folder).GetFiles())
            {
                if (!InstallerType.IsSupported(file.Name) && !IsPartialDownload(file.Name)) continue;
                var key = GetKey(file.FullName)!;
                if (used.Contains(key)) continue;
                found.Add(key);
                if (!known.TryGetValue(key, out var since))
                {
                    store.AddUnusedInstaller(key, now);
                    continue;
                }
                // It may have been downloaded again since.
                if (file.LastWriteTimeUtc > since) since = file.LastWriteTimeUtc;
                if (days == 0 || since > now.AddDays(-days)) continue;
                Try(() =>
                {
                    file.Delete();
                    deleted.Add(file.Name);
                    found.Remove(key);
                    foreach (var parent in new[] { file.Directory!, file.Directory!.Parent! })
                        if (!parent.EnumerateFileSystemInfos().Any()) parent.Delete();
                });
            }
        }
        store.ForgetUnusedInstallers(known.Keys.Where(k => !found.Contains(k)));
        if (deleted.Count > 0)
            store.AddChange("Shell Out", ChangeArea.Settings, "Cleanup", $"Deleted {(deleted.Count == 1 ? "an installer" : $"{deleted.Count} installers")} "
                + $"that no package had used for {days} days: {string.Join(", ", deleted.Take(MaxNamesInChange))}"
                + (deleted.Count > MaxNamesInChange ? $", and {deleted.Count - MaxNamesInChange} more" : ""));
    }

    private void CleanHistory(DateTimeOffset before)
    {
        if (store.DeleteHistory(before) > 0) runs.HistoryChanged();
        if (!Directory.Exists(data.Logs)) return;
        var kept = store.GetLogPaths().Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Installers in a sequence have logs that only the sequence's own log mentions, so go by age.
        foreach (var file in new DirectoryInfo(data.Logs).GetFiles("*.log").Where(f => f.LastWriteTimeUtc < before && !kept.Contains(f.Name)))
            Try(file.Delete);
    }

    /// <summary>Its last three parts, such as "App.Id\1.0\app.msi", because the same file can be written in several ways.</summary>
    /// <returns>Null if the path is too short to be one of ours.</returns>
    private static string? GetKey(string path)
    {
        var parts = path.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 3 ? null : string.Join('\\', parts[^3..]).ToLowerInvariant();
    }

    private static string GetFolderKey(string name) => $"folders\\{name}";

    /// <summary>Leaves out links, which lead somewhere else.</summary>
    private static string[] GetFolders(string folder) => !Directory.Exists(folder) ? []
        : [.. Directory.GetDirectories(folder).Where(f => !File.GetAttributes(f).HasFlag(FileAttributes.ReparsePoint))];

    private static bool IsPartialDownload(string name) =>
        name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && InstallerType.IsSupported(Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(name)));

    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Couldn't clean something up"); // Tries again tomorrow.
        }
    }
}
