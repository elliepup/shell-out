using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace ShellOut.Core;

/// <summary>
/// Runs an MSI or EXE installer on another PC. A temporary service, copied over the ADMIN$ share, checks whether
/// the PC needs the package, runs the installer as SYSTEM, and reports the exit code and log.
/// </summary>
public static partial class Deployer
{
    private const int Megabyte = 1024 * 1024;
    private const string RunnerName = "ShellOut.Runner.exe";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(2);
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
        var msi = InstallerType.IsMsi(request.InstallerPath) ? ReadMsi(request.InstallerPath) : null;

        var jobName = $"ShellOut-{Guid.NewGuid():N}";
        // ADMIN$ is the Windows folder.
        var folder = $@"\\{computer}\ADMIN$\{jobName}";
        var folderCreated = false;
        var installerStarted = false;
        var finished = false;

        try
        {
            progress?.Report(new(DeployStage.Connect));
            await CheckReachableAsync(computer, cancel);
            Attempt(() => RemoteService.CheckAccess(computer), $"Couldn't manage services on {computer}");
            Attempt(() => CreateFolderSecurity().CreateDirectory(folder), $"Couldn't open the ADMIN$ share on {computer}");
            folderCreated = true;

            RemoveLeftovers(computer, request.LeftoverDays);

            // Check first, so large installers aren't copied to PCs that don't need them.
            progress?.Report(new(DeployStage.Check));
            await CopyRunnerAsync(request, msi, jobName, folder, cancel);
            Attempt(() =>
            {
                RemoteService.Create(computer, jobName, $@"""%SystemRoot%\{jobName}\{RunnerName}""");
                RemoteService.Start(computer, jobName, "check");
            }, $"Couldn't start the deployment service on {computer}");
            var checks = await WaitForChecksAsync(computer, jobName, folder, cancel);

            var result = DeployResult.FromChecks(checks, msi?.ProductVersion, request.Force);
            if (result is null)
            {
                progress?.Report(new(DeployStage.Copy, 0));
                CheckFreeSpace(computer, request.InstallerPath);
                await CopyInstallerAsync(request.InstallerPath, folder, progress, cancel);

                cancel.ThrowIfCancellationRequested();
                progress?.Report(new(DeployStage.Install));
                Attempt(() => RemoteService.Start(computer, jobName, "install"), $"Couldn't start the installer on {computer}");
                installerStarted = true;
                var output = await WaitForInstallAsync(request, computer, jobName, folder, cancel);
                result = DeployResult.FromInstaller(request, output, TrySaveLog(request, computer, folder));
            }
            finished = true;

            progress?.Report(new(DeployStage.CleanUp));
            var warning = await CleanUpAsync(computer, jobName, folder);
            return warning is null ? result : result with { Message = $"{result.Message} {warning}" };
        }
        catch (TimeoutException ex)
        {
            throw new DeployException($"{ex.Message} Nothing was installed.", ex);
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

    private static MsiInfo ReadMsi(string path)
    {
        try
        {
            return MsiInfo.Read(path);
        }
        catch (Win32Exception ex)
        {
            throw new DeployException($"Couldn't read {Path.GetFileName(path)}: {ex.Message}", ex);
        }
    }

    private static void Validate(DeployRequest request, string computer)
    {
        if (!ComputerNamePattern().IsMatch(computer))
            throw new DeployException("Enter a computer name, such as PC-042.");
        if (!InstallerType.IsSupported(request.InstallerPath))
            throw new DeployException("Choose an MSI or EXE installer.");
        if (!File.Exists(request.InstallerPath))
            throw new DeployException($"Couldn't find the installer: {request.InstallerPath}");
        if (request.ExtraArguments.AsSpan().ContainsAny('\r', '\n'))
            throw new DeployException("Installer options must be on one line.");
        if (request.Checks.Select(c => c.GetProblem()).FirstOrDefault(p => p is not null) is { } problem)
            throw new DeployException($"One of the package's checks isn't valid. {problem}");
    }

    public static bool IsValidName(string computer) => ComputerNamePattern().IsMatch(computer);

    /// <summary>A quick test of whether a PC is on.</summary>
    public static async Task<bool> IsReachableAsync(string computer, CancellationToken cancel = default)
    {
        try
        {
            await CheckReachableAsync(computer, cancel);
            return true;
        }
        catch (DeployException)
        {
            return false;
        }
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
            throw new DeployException($"Couldn't find a PC named {computer}. Check the name.", ex) { IsOffline = true };
        }
        catch (Exception ex) when (ex is SocketException ||
                                   (ex is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            throw new DeployException(
                $"{computer} didn't respond. It may be off, or its firewall may block file sharing (TCP 445).", ex)
                { IsOffline = true };
        }
    }

    /// <summary>
    /// Only for administrators and SYSTEM. Folders in the Windows folder can normally be read by every user of the PC,
    /// and this one holds the installer's options and log.
    /// </summary>
    internal static DirectorySecurity CreateFolderSecurity()
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            security.AddAccessRule(new(new SecurityIdentifier(account, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private static void CheckFreeSpace(string computer, string installerPath)
    {
        // If this fails, opening the share will too, with a clearer error.
        if (!GetDiskFreeSpaceExW($@"\\{computer}\ADMIN$\", out var free, 0, 0)) return;
        var needed = EstimateSpaceNeeded(new FileInfo(installerPath).Length);
        if (free < (ulong)needed)
            throw new DeployException(
                $"{computer} only has {free / (ulong)Megabyte:N0} MB free. " +
                $"This installer needs about {needed / Megabyte:N0} MB.");
    }

    /// <summary>Allows for our copy, the copy Windows Installer keeps, the installed files, and some headroom.</summary>
    internal static long EstimateSpaceNeeded(long msiSize) => msiSize * 4 + 100 * Megabyte;

    private static async Task CopyRunnerAsync(DeployRequest request, MsiInfo? msi, string jobName, string folder,
        CancellationToken cancel)
    {
        await CopyRunnerAsync(folder, cancel);
        var job = new Job
        {
            ServiceName = jobName,
            InstallerName = Path.GetFileName(request.InstallerPath),
            ExtraArguments = request.ExtraArguments,
            ProductCode = msi?.ProductCode,
            UpgradeCode = msi?.UpgradeCode,
            Force = request.Force,
            SuccessCodes = [.. DeployResult.UsualSuccessCodes, .. request.SuccessCodes],
            Checks = [.. request.Checks]
        };
        await File.WriteAllTextAsync(Path.Combine(folder, "job.json"), JobJson.Write(job), cancel);
        // Created up front because Windows briefly caches "file not found" on network shares.
        await File.WriteAllTextAsync(Path.Combine(folder, "check-output.json"), "", cancel);
        await File.WriteAllTextAsync(Path.Combine(folder, "install-output.json"), "", cancel);
    }

    internal static async Task CopyRunnerAsync(string folder, CancellationToken cancel)
    {
        await using var runner = typeof(Deployer).Assembly.GetManifestResourceStream(RunnerName)!;
        await using var target = File.Create(Path.Combine(folder, RunnerName));
        await runner.CopyToAsync(target, cancel);
    }

    private static async Task CopyInstallerAsync(string installerPath, string folder, IProgress<DeployProgress>? progress,
        CancellationToken cancel)
    {
        await using var source = File.OpenRead(installerPath);
        await using var destination = File.Create(Path.Combine(folder, Path.GetFileName(installerPath)));
        var buffer = new byte[Megabyte];
        long copied = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancel)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancel);
            copied += read;
            progress?.Report(new(DeployStage.Copy, (double)copied / source.Length));
        }
    }

    private static async Task<JobOutput> WaitForChecksAsync(string computer, string jobName, string folder,
        CancellationToken cancel)
    {
        const string blocked = "Security software may have blocked it.";
        var output = await WaitForOutputAsync(computer, jobName, Path.Combine(folder, "check-output.json"), CheckTimeout, cancel)
            ?? throw new DeployException($"The deployment service on {computer} stopped without a result. {blocked}");
        if (output.Error is not null)
            throw new DeployException($"Couldn't run the checks on {computer}: {output.Error}");

        // The same service runs the installer, so it has to stop before it can start again.
        for (var i = 0; i < 30; i++)
        {
            if (Try(() => { if (!RemoteService.IsStopped(computer, jobName)) throw new IOException(); })) return output;
            await Task.Delay(500, cancel);
        }
        throw new DeployException($"The deployment service on {computer} didn't stop after its checks.");
    }

    private static async Task<JobOutput> WaitForInstallAsync(DeployRequest request, string computer, string jobName,
        string folder, CancellationToken cancel)
    {
        try
        {
            var output = await WaitForOutputAsync(computer, jobName, Path.Combine(folder, "install-output.json"),
                request.Timeout, cancel)
                ?? throw new DeployException(
                    $"The installer on {computer} stopped without reporting a result. The PC may have restarted, " +
                    $"or security software may have blocked it. Files were left in {folder}.") { MayStillBeRunning = true };
            return output.Error is null
                ? output
                : throw new DeployException($"The installer couldn't run on {computer}: {output.Error}");
        }
        catch (OperationCanceledException ex)
        {
            throw new DeployException(
                $"Stopped waiting. The installer may still be running on {computer}. Its files are in {folder}.", ex)
                { MayStillBeRunning = true };
        }
        catch (TimeoutException ex)
        {
            throw new DeployException(
                $"No result after {request.Timeout.TotalMinutes:0} minutes. The installer may still be running " +
                $"on {computer}. Its files are in {folder}.", ex) { MayStillBeRunning = true };
        }
    }

    /// <returns>The runner's output, or null if its service stopped without writing any.</returns>
    /// <exception cref="TimeoutException">There was no output in time.</exception>
    private static async Task<JobOutput?> WaitForOutputAsync(string computer, string jobName, string path,
        TimeSpan timeout, CancellationToken cancel)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                // Check the service before the output, so output written in between isn't missed.
                var stopped = RemoteService.IsStopped(computer, jobName);
                var text = ReadShared(path);
                if (text.EndsWith('\n')) return JobJson.Read<JobOutput>(text);
                if (stopped) return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                // Installers can briefly interrupt the network, so keep trying until the timeout.
            }
            if (elapsed.Elapsed > timeout) throw new TimeoutException($"No response from {computer}.");
            await Task.Delay(PollInterval, cancel);
        }
    }

    /// <returns>Null if there is no log, which is normal for EXE installers.</returns>
    private static string? TrySaveLog(DeployRequest request, string computer, string folder)
    {
        try
        {
            Directory.CreateDirectory(request.LogFolder);
            var path = Path.Combine(request.LogFolder,
                $"{DateTime.Now:yyyy-MM-dd_HHmmss}_{computer}_{Path.GetFileNameWithoutExtension(request.InstallerPath)}.log");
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
            throw new DeployException($"{failure}: access denied. "
                + $@"{Environment.UserDomainName}\{Environment.UserName} needs local admin rights on that PC.", ex);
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
