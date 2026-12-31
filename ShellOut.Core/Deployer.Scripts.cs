namespace ShellOut.Core;

public delegate Task<ScriptResult> ScriptFunction(ScriptRequest request, IProgress<DeployProgress> progress, CancellationToken cancel);

/// <param name="TimeLimit">The script is stopped if it takes longer.</param>
public sealed record ScriptRequest(string Computer, string Script, TimeSpan TimeLimit)
{
    /// <inheritdoc cref="DeployRequest.LeftoverDays"/>
    public int LeftoverDays { get; init; }
    /// <summary>Where the script starts, as the PC sees it. Blank for our own temporary folder.</summary>
    public string StartIn { get; init; } = "";
}

/// <param name="Error">Why it failed, or null if it didn't say.</param>
/// <param name="Output">Everything it wrote.</param>
public sealed record ScriptResult(int ExitCode, string? Error = null, string Output = "", bool TimedOut = false);

public static partial class Deployer
{
    /// <summary>Runs a PowerShell script on another PC as SYSTEM, using the same kind of temporary service as an installer.</summary>
    /// <exception cref="DeployException">The script didn't report a result.</exception>
    /// <exception cref="OperationCanceledException">Cancelled. The script isn't running anymore, if it had started.</exception>
    public static Task<ScriptResult> RunScriptAsync(ScriptRequest request, IProgress<DeployProgress>? progress = null,
        CancellationToken cancel = default) => Task.Run(async () =>
    {
        var computer = request.Computer.Trim();
        if (!IsValidName(computer)) throw new DeployException("Enter a computer name, such as PC-042.");

        var jobName = $"ShellOut-{Guid.NewGuid():N}";
        var folder = $@"\\{computer}\ADMIN$\{jobName}";
        var folderCreated = false;
        var mayBeRunning = false;
        try
        {
            progress?.Report(new(DeployStage.Connect));
            await CheckReachableAsync(computer, cancel);
            Attempt(() => RemoteService.CheckAccess(computer), $"Couldn't manage services on {computer}");
            Attempt(() => CreateFolderSecurity().CreateDirectory(folder), $"Couldn't open the ADMIN$ share on {computer}");
            folderCreated = true;
            RemoveLeftovers(computer, request.LeftoverDays);

            await CopyRunnerAsync(folder, cancel);
            await WriteScriptJobAsync(folder, jobName, request, cancel);
            Attempt(() => RemoteService.Create(computer, jobName, $@"""%SystemRoot%\{jobName}\{RunnerName}"""),
                $"Couldn't create the deployment service on {computer}");
            cancel.ThrowIfCancellationRequested();
            progress?.Report(new(DeployStage.Script));
            Attempt(() => RemoteService.Start(computer, jobName, "script"), $"Couldn't start the deployment service on {computer}");
            mayBeRunning = true;

            var output = await WaitForScriptAsync(request, computer, jobName, folder, cancel);
            mayBeRunning = false;
            if (output.Error is not null) throw new DeployException($"The script couldn't run on {computer}: {output.Error}");
            if (output.WasStopped) throw new OperationCanceledException();
            return new ScriptResult(output.ExitCode, output.ScriptError, ReadScriptLog(folder), output.TimedOut);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DeployException($"Couldn't copy files to {computer}: {ex.Message}", ex) { MayStillBeRunning = mayBeRunning };
        }
        finally
        {
            // If it may still be running, leave its files alone.
            if (mayBeRunning) Try(() => RemoteService.Remove(computer, jobName));
            else if (folderCreated) await CleanUpAsync(computer, jobName, folder);
        }
    }, CancellationToken.None);

    internal static async Task WriteScriptJobAsync(string folder, string jobName, ScriptRequest request, CancellationToken cancel)
    {
        // Windows PowerShell misreads accented letters and symbols unless the file starts with a byte order mark.
        await File.WriteAllTextAsync(Path.Combine(folder, "script.ps1"), request.Script, new System.Text.UTF8Encoding(true), cancel);
        await File.WriteAllTextAsync(Path.Combine(folder, "job.json"),
            JobJson.Write(new Job { ServiceName = jobName, TimeLimitSeconds = (int)request.TimeLimit.TotalSeconds, StartIn = request.StartIn }), cancel);
        // Created up front because Windows briefly caches "file not found" on network shares.
        await File.WriteAllTextAsync(Path.Combine(folder, "script-output.json"), "", cancel);
    }

    private static async Task<JobOutput> WaitForScriptAsync(ScriptRequest request, string computer, string jobName, string folder,
        CancellationToken cancel)
    {
        var path = Path.Combine(folder, "script-output.json");
        try
        {
            JobOutput? output;
            try
            {
                // The runner enforces the limit itself, so this only covers losing touch with the PC.
                output = await WaitForOutputAsync(computer, jobName, path, request.TimeLimit + TimeSpan.FromMinutes(1), cancel);
            }
            catch (OperationCanceledException)
            {
                // Its presence tells the runner to stop the script.
                Try(() => File.WriteAllText(Path.Combine(folder, "stop"), ""));
                output = await WaitForOutputAsync(computer, jobName, path, TimeSpan.FromSeconds(30), CancellationToken.None);
            }
            return output ?? throw new DeployException($"The script on {computer} stopped without reporting a result. The PC may have "
                + $"restarted, or security software may have blocked it. Files were left in {folder}.") { MayStillBeRunning = true };
        }
        catch (TimeoutException ex)
        {
            throw new DeployException($"Lost touch with {computer}, so the script may still be running. Its files are in {folder}.", ex)
                { MayStillBeRunning = true };
        }
    }

    private static string ReadScriptLog(string folder)
    {
        try
        {
            return ReadShared(Path.Combine(folder, "script.log")).TrimEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"(Its output couldn't be read: {ex.Message})";
        }
    }
}
