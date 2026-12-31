using System.Text.RegularExpressions;

namespace ShellOut.Core;

public static partial class Deployer
{
    /// <summary>
    /// Removes temporary folders and services that interrupted deployments left on a PC, for example because it lost its
    /// connection. Leaves anything that's still in use. Problems are ignored, because the deployment itself matters more.
    /// </summary>
    /// <param name="days">How old they have to be, or 0 to leave them.</param>
    private static void RemoveLeftovers(string computer, int days)
    {
        if (days > 0)
            RemoveLeftovers($@"\\{computer}\ADMIN$", DateTime.UtcNow.AddDays(-days),
                job => RemoteService.IsStopped(computer, job), job => RemoteService.Remove(computer, job));
    }

    internal static void RemoveLeftovers(string windowsFolder, DateTime before, Func<string, bool> isStopped, Action<string> removeService)
    {
        try
        {
            foreach (var folder in new DirectoryInfo(windowsFolder).EnumerateDirectories("ShellOut-*"))
                // The whole name has to match, because this is the Windows folder.
                if (JobNamePattern().IsMatch(folder.Name) && !folder.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    && folder.CreationTimeUtc < before)
                    Try(() =>
                    {
                        if (!isStopped(folder.Name) || IsInUse(folder)) return;
                        removeService(folder.Name);
                        folder.Delete(recursive: true);
                    });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another deployment may be tidying up as well.
        }
    }

    /// <summary>An installer can keep running after our service has stopped.</summary>
    private static bool IsInUse(DirectoryInfo folder)
    {
        foreach (var file in folder.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            try
            {
                // Windows refuses this for programs that are running, and for files that something has open.
                using var opened = file.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }
        return false;
    }

    [GeneratedRegex(@"^ShellOut-[0-9a-f]{32}\z")]
    private static partial Regex JobNamePattern();
}
