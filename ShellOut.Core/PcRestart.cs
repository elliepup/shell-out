using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ShellOut.Core;

/// <summary>How long to wait around a restart. Shorter in tests.</summary>
/// <param name="ShutDown">How long a PC gets to go down before asking whether it's back.</param>
internal sealed record RestartPace(TimeSpan ShutDown, TimeSpan Poll)
{
    public static readonly RestartPace Usual = new(TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(15));
}

/// <summary>
/// Restarts a PC and waits until it can run things again. A registry key that Windows only keeps in memory shows whether
/// it really restarted, because a PC that answers may not have gone down yet.
/// </summary>
internal sealed partial class PcRestart(string computer, ScriptFunction runScript, TimeSpan timeLimit, RestartPace pace)
{
    /// <summary>Enough for our temporary service to report back and be removed.</summary>
    private const int ShortestDelay = 15;
    private static readonly TimeSpan ScriptLimit = TimeSpan.FromMinutes(1);
    private readonly string _key = $"SOFTWARE\\ShellOut-Restart-{Guid.NewGuid():N}";

    /// <exception cref="DeployException">The PC couldn't be asked to restart.</exception>
    public async Task<DeployResult> RunAsync(int warnMinutes, IProgress<DeployProgress> progress, CancellationToken cancel)
    {
        progress.Report(new(DeployStage.Restart));
        ScriptResult started;
        try
        {
            started = await RunAsync(GetStartScript(_key, warnMinutes, Environment.MachineName), cancel);
        }
        catch (OperationCanceledException)
        {
            return await CallOffAsync();
        }
        if (started.Output.Contains("this-is-the-server"))
            return new(DeploymentStatus.Failed, "The Shell Out server runs on this PC, so a sequence can't restart it.");
        if (started.ExitCode != 0 || !int.TryParse(DelayPattern().Match(started.Output).Groups[1].Value, out var seconds))
            return new(DeploymentStatus.Failed, $"Windows didn't accept the restart. {started.Error ?? started.Output}".Trim(), started.ExitCode);

        if (seconds > ShortestDelay) progress.Report(new(DeployStage.Warn));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), cancel);
        }
        catch (OperationCanceledException)
        {
            return await CallOffAsync();
        }

        if (seconds > ShortestDelay) progress.Report(new(DeployStage.Restart));
        try
        {
            return await WaitUntilBackAsync(cancel);
        }
        catch (OperationCanceledException)
        {
            return new(DeploymentStatus.Cancelled, $"Stopped waiting for {computer}, which is still restarting.");
        }
    }

    private async Task<DeployResult> WaitUntilBackAsync(CancellationToken cancel)
    {
        var elapsed = Stopwatch.StartNew();
        await Task.Delay(pace.ShutDown, cancel);
        while (true)
        {
            string problem;
            try
            {
                var result = await RunAsync(GetCheckScript(_key), cancel);
                if (result.Output.Contains("has-restarted")) return new(DeploymentStatus.Succeeded, "Restarted.");
                problem = result.Output.Contains("not-yet")
                    ? $"{computer} didn't restart within {timeLimit.TotalMinutes:0} minutes. Someone may have cancelled it."
                    : $"Couldn't tell whether {computer} restarted. {result.Error}";
            }
            catch (DeployException ex)
            {
                // Expected while it's down.
                problem = $"{computer} didn't come back within {timeLimit.TotalMinutes:0} minutes of restarting. {ex.Message}";
            }
            if (elapsed.Elapsed > timeLimit) return new(DeploymentStatus.Failed, problem.Trim());
            await Task.Delay(pace.Poll, cancel);
        }
    }

    private async Task<DeployResult> CallOffAsync()
    {
        try
        {
            if ((await RunAsync(GetCallOffScript(_key), CancellationToken.None)).ExitCode == 0)
                return new(DeploymentStatus.Cancelled, "Cancelled before the restart.");
        }
        catch (Exception ex) when (ex is DeployException or OperationCanceledException)
        {
            // Said below.
        }
        return new(DeploymentStatus.Cancelled, $"Cancelled, but {computer} may still restart.");
    }

    private Task<ScriptResult> RunAsync(string script, CancellationToken cancel) =>
        runScript(new(computer, script, ScriptLimit), new NoProgress(), cancel);

    /// <summary>Starts the countdown, and writes how many seconds it is. Nobody needs a warning if nobody is signed in.</summary>
    internal static string GetStartScript(string key, int warnMinutes, string server) => $$"""
        if ($env:COMPUTERNAME -eq '{{server.Replace("'", "''")}}') {
            Write-Output 'this-is-the-server'
            exit 0
        }
        $key = [Microsoft.Win32.Registry]::LocalMachine.CreateSubKey('{{key}}',
            [Microsoft.Win32.RegistryKeyPermissionCheck]::ReadWriteSubTree, [Microsoft.Win32.RegistryOptions]::Volatile)
        $key.Close()
        $seconds = {{ShortestDelay}}
        if (Get-Process explorer -ErrorAction SilentlyContinue) { $seconds = {{Math.Max(ShortestDelay, warnMinutes * 60)}} }
        $message = 'This PC needs to restart to finish a software installation. Please save your work.'
        shutdown.exe /r /t $seconds /d p:4:1 /c $message
        if ($LASTEXITCODE -eq 1190) {
            # Another restart was already planned, perhaps for much later.
            shutdown.exe /a
            shutdown.exe /r /t $seconds /d p:4:1 /c $message
        }
        # 1115 means it's already shutting down.
        if ($LASTEXITCODE -notin 0, 1115) { exit $LASTEXITCODE }
        Write-Output "restarts-in=$seconds"
        """;

    internal static string GetCheckScript(string key) =>
        $"if (Test-Path 'HKLM:\\{key}') {{ Write-Output 'not-yet' }} else {{ Write-Output 'has-restarted' }}";

    /// <summary>Leaves restarts that something else planned alone.</summary>
    internal static string GetCallOffScript(string key) => $$"""
        if (Test-Path 'HKLM:\{{key}}') {
            shutdown.exe /a
            if ($LASTEXITCODE -notin 0, 1116) { exit $LASTEXITCODE }
            Remove-Item 'HKLM:\{{key}}'
        }
        """;

    [GeneratedRegex(@"restarts-in=(\d+)")]
    private static partial Regex DelayPattern();

    private sealed class NoProgress : IProgress<DeployProgress>
    {
        public void Report(DeployProgress value) { }
    }
}
