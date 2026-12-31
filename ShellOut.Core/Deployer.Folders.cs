using System.Security.AccessControl;
using System.Security.Principal;

namespace ShellOut.Core;

/// <param name="Source">A folder on the server.</param>
/// <param name="TemporaryName">The name of a temporary folder to make, if there's no destination.</param>
/// <param name="Destination">Where to copy to on the PC, such as C:\Tools. Blank for a temporary folder.</param>
public sealed record CopyRequest(string Computer, string Source, string TemporaryName, string Destination);

/// <summary>Copies folders to PCs. Replaced in tests.</summary>
public interface IFolderCopier
{
    /// <exception cref="DeployException">It couldn't be copied, or only partly.</exception>
    Task CopyAsync(CopyRequest request, IProgress<DeployProgress> progress, CancellationToken cancel);

    /// <summary>Removes a temporary folder, unless something is still using it.</summary>
    /// <returns>Whether it's gone.</returns>
    Task<bool> RemoveAsync(string computer, string temporaryName);
}

public static partial class Deployer
{
    /// <summary>Where a temporary folder is, as the PC itself sees it.</summary>
    internal static string GetTemporaryPath(string name) => $@"%SystemRoot%\{name}";

    public sealed class FolderCopier : IFolderCopier
    {
        public Task CopyAsync(CopyRequest request, IProgress<DeployProgress> progress, CancellationToken cancel) => Task.Run(async () =>
        {
            var computer = request.Computer.Trim();
            if (!IsValidName(computer)) throw new DeployException("Enter a computer name, such as PC-042.");
            progress.Report(new(DeployStage.Connect));
            await CheckReachableAsync(computer, cancel);
            var share = request.Destination == "" ? $@"\\{computer}\ADMIN$" : $@"\\{computer}\{request.Destination[0]}$";
            var shareName = share[(share.LastIndexOf('\\') + 1)..];
            Attempt(() => _ = new DirectoryInfo(share).EnumerateFileSystemInfos().Any(), $"Couldn't open the {shareName} share on {computer}");
            try
            {
                var target = request.Destination == "" ? Path.Combine(share, request.TemporaryName) : Path.Combine(share, request.Destination[3..]);
                if (request.Destination == "") CreateFolderSecurity().CreateDirectory(target);
                else CreateDestination(share, request.Destination[3..]);
                CheckSpace(computer, share, request.Source);
                await CopyFilesAsync(request.Source, target, new Fraction(progress), cancel);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new DeployException($"Couldn't copy the folder to {computer}: {ex.Message}", ex);
            }
        }, CancellationToken.None);

        public Task<bool> RemoveAsync(string computer, string temporaryName) => Task.Run(async () =>
        {
            if (!JobNamePattern().IsMatch(temporaryName) || !await IsReachableAsync(computer)) return false;
            var folder = new DirectoryInfo($@"\\{computer}\ADMIN$\{temporaryName}");
            for (var i = 0; i < 10; i++)
            {
                if (i > 0) await Task.Delay(500);
                var isRemoved = false;
                // Checked first, so an installer that's still running doesn't lose half its files.
                if (Try(() =>
                    {
                        if (IsInUse(folder)) return;
                        folder.Delete(recursive: true);
                        isRemoved = true;
                    }) && isRemoved) return true;
                folder.Refresh();
                if (!folder.Exists) return true;
            }
            return false;
        });
    }

    /// <summary>
    /// Makes the folder and any above it. What it makes can only be changed by administrators, because folders made on
    /// the C drive can normally be changed by everyone, and scripts may run what's in it as SYSTEM.
    /// </summary>
    internal static void CreateDestination(string root, string path)
    {
        var folder = root;
        foreach (var part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            folder = Path.Combine(folder, part);
            if (Directory.Exists(folder)) CheckIsReal(folder);
            else CreateProtectedSecurity().CreateDirectory(folder);
        }
    }

    internal static async Task CopyFilesAsync(string source, string target, IProgress<double> progress, CancellationToken cancel)
    {
        var files = new DirectoryInfo(source).GetFiles("*", AllFiles);
        long total = files.Sum(f => f.Length), copied = 0;
        var buffer = new byte[Megabyte];
        progress.Report(0);
        foreach (var file in files)
        {
            var path = Path.Combine(target, Path.GetRelativePath(source, file.FullName));
            var folder = Path.GetDirectoryName(path)!;
            CreateFolders(target, folder);
            // Replacing a read-only file fails otherwise.
            if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
            await using var from = file.OpenRead();
            await using var to = File.Create(path);
            int read;
            while ((read = await from.ReadAsync(buffer, cancel)) > 0)
            {
                await to.WriteAsync(buffer.AsMemory(0, read), cancel);
                copied += read;
                progress.Report((double)copied / total);
            }
        }
    }

    /// <summary>Includes hidden files, but doesn't follow links out of the folder.</summary>
    public static readonly EnumerationOptions AllFiles = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };

    private static void CreateFolders(string root, string folder)
    {
        if (folder.Length <= root.Length) return;
        if (Directory.Exists(folder))
        {
            CheckIsReal(folder);
            return;
        }
        CreateFolders(root, Path.GetDirectoryName(folder)!);
        Directory.CreateDirectory(folder);
    }

    /// <summary>A link could lead somewhere else, such as into the Windows folder.</summary>
    private static void CheckIsReal(string folder)
    {
        if (File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"{Path.GetFileName(folder)} is a link to another folder.");
    }

    private static void CheckSpace(string computer, string share, string source)
    {
        if (!GetDiskFreeSpaceExW(share + '\\', out var free, 0, 0)) return;
        var needed = new DirectoryInfo(source).EnumerateFiles("*", AllFiles).Sum(f => f.Length) + 100 * Megabyte;
        if (free < (ulong)needed)
            throw new DeployException($"{computer} only has {free / (ulong)Megabyte:N0} MB free. This folder needs about {needed / Megabyte:N0} MB.");
    }

    private static DirectorySecurity CreateProtectedSecurity()
    {
        var security = CreateFolderSecurity();
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private sealed class Fraction(IProgress<DeployProgress> progress) : IProgress<double>
    {
        public void Report(double value) => progress.Report(new(DeployStage.Copy, value));
    }
}
