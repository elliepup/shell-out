using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ShellOut.Core;

/// <summary>
/// Installs an MSI on another PC: copies it over the ADMIN$ share, runs it as SYSTEM
/// through a temporary service, then collects the exit code and log.
/// </summary>
public static partial class Deployer
{
    private const int Megabyte = 1024 * 1024;
    private const string RunnerName = "ShellOut.Runner.exe";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <exception cref="DeployException">The installer didn't report a result.</exception>
    /// <exception cref="OperationCanceledException">Cancelled before the installer started.</exception>
    public static Task<DeployResult> DeployAsync(DeployRequest request,
        IProgress<DeployProgress>? progress = null, CancellationToken cancel = default) =>
        // Remote file and service calls block, so keep them off the caller's (UI) thread.
        Task.Run(() => RunAsync(request, progress, cancel), cancel);

    private static async Task<DeployResult> RunAsync(DeployRequest request,
        IProgress<DeployProgress>? progress, CancellationToken cancel)
    {
        var computer = request.Computer.Trim();
        Validate(request, computer);

        var jobName = $"ShellOut-{Guid.NewGuid():N}";
        // ADMIN$ is the Windows folder, where only administrators can write.
        var folder = $@"\\{computer}\ADMIN$\{jobName}";
        var folderCreated = false;
        var installerStarted = false;
        var finished = false;

        try
        {
            progress?.Report(new(DeployStage.Connect));
            await CheckReachableAsync(computer, cancel);
            Attempt(() => RemoteService.CheckAccess(computer), $"Couldn't manage services on {computer}");
            CheckFreeSpace(computer, request.MsiPath);
            Attempt(() => Directory.CreateDirectory(folder), $"Couldn't open the ADMIN$ share on {computer}");
            folderCreated = true;

            progress?.Report(new(DeployStage.Copy, 0));
            await CopyFilesAsync(request, folder, progress, cancel);

            cancel.ThrowIfCancellationRequested();
            progress?.Report(new(DeployStage.Install));
            Attempt(() =>
            {
                RemoteService.Create(computer, jobName, $@"""%SystemRoot%\{jobName}\{RunnerName}""");
                RemoteService.Start(computer, jobName);
            }, $"Couldn't start the installer on {computer}");
            installerStarted = true;

            var exitCode = await WaitForExitCodeAsync(request, computer, jobName, folder, cancel);
            finished = true;

            progress?.Report(new(DeployStage.CleanUp));
            var log = TrySaveLog(computer, request.MsiPath, folder);
            var warning = await CleanUpAsync(computer, jobName, folder);
            return new DeployResult(exitCode, log, warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DeployException($"Couldn't copy files to {computer}: {ex.Message}", ex);
        }
        finally
        {
            if (folderCreated && !finished)
            {
                if (installerStarted)
                    // It may still be installing, so leave its files alone.
                    Try(() => RemoteService.Remove(computer, jobName));
                else
                    await CleanUpAsync(computer, jobName, folder);
            }
        }
    }

    private static void Validate(DeployRequest request, string computer)
    {
        if (!ComputerNamePattern().IsMatch(computer))
            throw new DeployException("Enter a computer name, such as PC-042.");
        if (!request.MsiPath.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            throw new DeployException("Only MSI installers are supported for now.");
        if (!File.Exists(request.MsiPath))
            throw new DeployException($"Couldn't find the installer: {request.MsiPath}");
        if (request.ExtraArguments.AsSpan().ContainsAny('\r', '\n'))
            throw new DeployException("Installer options must be on one line.");
    }

    private static async Task CheckReachableAsync(string computer, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(computer, 445, timeout.Token);
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        {
            throw new DeployException($"Couldn't find a PC named {computer}. Check the name.", ex);
        }
        catch (Exception ex) when (ex is SocketException ||
                                   (ex is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            throw new DeployException(
                $"{computer} didn't respond. It may be off, or its firewall may block file sharing (TCP 445).", ex);
        }
    }

    private static void CheckFreeSpace(string computer, string msiPath)
    {
        // If this fails, opening the share will too, with a clearer error.
        if (!GetDiskFreeSpaceExW($@"\\{computer}\ADMIN$\", out var free, 0, 0)) return;
        var needed = EstimateSpaceNeeded(new FileInfo(msiPath).Length);
        if (free < (ulong)needed)
            throw new DeployException(
                $"{computer} only has {free / (ulong)Megabyte:N0} MB free. " +
                $"This installer needs about {needed / Megabyte:N0} MB.");
    }

    /// <summary>Allows for our copy, the copy Windows Installer keeps, the installed files, and some headroom.</summary>
    internal static long EstimateSpaceNeeded(long msiSize) => msiSize * 4 + 100 * Megabyte;

    private static async Task CopyFilesAsync(DeployRequest request, string folder,
        IProgress<DeployProgress>? progress, CancellationToken cancel)
    {
        await using (var runner = typeof(Deployer).Assembly.GetManifestResourceStream(RunnerName)!)
        await using (var target = File.Create(Path.Combine(folder, RunnerName)))
            await runner.CopyToAsync(target, cancel);

        var msiName = Path.GetFileName(request.MsiPath);
        await File.WriteAllLinesAsync(Path.Combine(folder, "job.txt"), [msiName, request.ExtraArguments], cancel);
        // Created up front because Windows briefly caches "file not found" on network shares.
        await File.WriteAllTextAsync(Path.Combine(folder, "result.txt"), "", cancel);

        await using var source = File.OpenRead(request.MsiPath);
        await using var destination = File.Create(Path.Combine(folder, msiName));
        var buffer = new byte[1024 * 1024];
        long copied = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancel)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancel);
            copied += read;
            progress?.Report(new(DeployStage.Copy, (double)copied / source.Length));
        }
    }

    private static async Task<int> WaitForExitCodeAsync(DeployRequest request, string computer,
        string jobName, string folder, CancellationToken cancel)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                // Check the service before the result, so a result written in between isn't missed.
                var stopped = RemoteService.IsStopped(computer, jobName);
                var result = ReadShared(Path.Combine(folder, "result.txt"));
                if (result.EndsWith('\n'))
                {
                    result = result.Trim();
                    if (result.StartsWith("exit ") && int.TryParse(result.AsSpan(5), out var code)) return code;
                    throw new DeployException($"The installer couldn't run on {computer}: {result}");
                }
                if (stopped)
                    throw new DeployException(
                        $"The installer on {computer} stopped without reporting a result. The PC may have restarted, " +
                        $"or security software may have blocked it. Files were left in {folder}.") { MayStillBeRunning = true };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                // Installers can briefly interrupt the network, so keep trying until the timeout.
            }

            if (elapsed.Elapsed > request.Timeout)
                throw new DeployException(
                    $"No result after {request.Timeout.TotalMinutes:0} minutes. The installer may still be running " +
                    $"on {computer}. Its files are in {folder}.") { MayStillBeRunning = true };
            try
            {
                await Task.Delay(PollInterval, cancel);
            }
            catch (OperationCanceledException ex)
            {
                throw new DeployException(
                    $"Stopped waiting. The installer may still be running on {computer}. Its files are in {folder}.", ex)
                    { MayStillBeRunning = true };
            }
        }
    }

    private static string? TrySaveLog(string computer, string msiPath, string folder)
    {
        try
        {
            var logs = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShellOut", "Logs");
            Directory.CreateDirectory(logs);
            var path = Path.Combine(logs,
                $"{DateTime.Now:yyyy-MM-dd_HHmmss}_{computer}_{Path.GetFileNameWithoutExtension(msiPath)}.log");
            File.Copy(Path.Combine(folder, "install.log"), path);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <returns>A warning if anything was left behind.</returns>
    private static async Task<string?> CleanUpAsync(string computer, string jobName, string folder)
    {
        var serviceRemoved = Try(() => RemoteService.Remove(computer, jobName));

        // The runner's file stays locked until its process exits.
        var folderRemoved = false;
        for (var i = 0; i < 20 && !folderRemoved; i++)
        {
            if (i > 0) await Task.Delay(500);
            folderRemoved = Try(() => Directory.Delete(folder, recursive: true));
        }

        return (serviceRemoved, folderRemoved) switch
        {
            (true, true) => null,
            (true, false) => $"Couldn't delete the temporary folder {folder}.",
            (false, true) => $"Couldn't remove the temporary service {jobName} from {computer}.",
            _ => $"Couldn't remove the temporary service {jobName} or the folder {folder}."
        };
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static bool Try(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true; // Already gone.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return false;
        }
    }

    private static void Attempt(Action action, string failure)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 })
        {
            throw new DeployException($"{failure}: access denied. Your account needs local admin rights on that PC.", ex);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            throw new DeployException($"{failure}: {ex.Message}", ex);
        }
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string folder, out ulong freeForCaller, nint total, nint totalFree);

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9._-]*[A-Za-z0-9])?\z")]
    private static partial Regex ComputerNamePattern();
}
