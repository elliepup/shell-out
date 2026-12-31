using System.Text;

namespace ShellOut.Core;

/// <summary>Runs a sequence's steps on one PC. A failure skips the rest, except steps marked to always run.</summary>
/// <param name="getFolder">Finds a saved folder on the server from its ID.</param>
/// <param name="deploy">Installs a package, turning any problem into a result.</param>
internal sealed class SequenceRun(Sequence sequence, IReadOnlyDictionary<long, Package> packages, string computer,
    Func<Package, IProgress<DeployProgress>, CancellationToken, Task<DeployResult>> deploy, ScriptFunction runScript,
    TimeSpan scriptTimeLimit, IProgress<DeployProgress> progress, IFolderCopier copier, Func<string, string> getFolder, RestartPace? pace = null)
{
    private readonly StringBuilder _log = new();
    /// <summary>Temporary folders on the PC. They're needed until the end, and survive a restart.</summary>
    private readonly List<string> _temporary = [];

    /// <summary>What happened, including everything the scripts wrote.</summary>
    public string Log => _log.ToString();

    /// <param name="starting">Called with a description of each step before it runs.</param>
    public async Task<DeployResult> RunAsync(Action<string> starting, CancellationToken cancel)
    {
        DeployResult? failure = null;
        var hasRun = false;
        bool needsRestart = false, isUnconfirmed = false;
        var notes = new List<string>();
        _log.AppendLine($"{sequence.Name} on {computer}");

        for (var i = 0; i < sequence.Steps.Count; i++)
        {
            var step = sequence.Steps[i];
            var title = step.GetTitle(packages.GetValueOrDefault(step.PackageId)?.Name);
            var place = $"Step {i + 1} of {sequence.Steps.Count}, {title}";
            if (failure is null && cancel.IsCancellationRequested)
                failure = new(DeploymentStatus.Cancelled, $"Cancelled before step {i + 1} of {sequence.Steps.Count}, {title}.");

            _log.AppendLine().AppendLine($"=== {place}");
            // Cancelling has to stop restarts, which don't put anything back.
            var ignoresCancelling = step.AlwaysRun && step.Kind != StepKind.Restart;
            // If nothing ran, there's nothing to put back.
            if (failure is not null && !(step.AlwaysRun && hasRun && (ignoresCancelling || !cancel.IsCancellationRequested)))
            {
                _log.AppendLine("Skipped.");
                continue;
            }

            if (step is { Kind: StepKind.Restart, OnlyIfNeeded: true } && !needsRestart)
            {
                _log.AppendLine("Skipped, because no earlier step needs a restart.");
                continue;
            }

            starting(place);
            _log.AppendLine($"Started {DateTime.Now:T}");
            // Cancelling shouldn't interrupt a step that puts things back.
            var result = await RunStepAsync(step, new Relay(progress, $"{i + 1} of {sequence.Steps.Count} \u00b7 {title}"),
                ignoresCancelling ? CancellationToken.None : cancel);
            _log.AppendLine($"Finished {DateTime.Now:T}. {result.Message}");
            if (result.LogPath is not null) _log.AppendLine($"Installer log: {result.LogPath}");
            hasRun |= !result.IsOffline && step.Kind != StepKind.Wait;

            switch (result.Status)
            {
                case DeploymentStatus.Failed or DeploymentStatus.Unknown or DeploymentStatus.Cancelled:
                    if (failure is null)
                        // Only worth trying again later if this PC hasn't been touched.
                        failure = result with { Message = $"Stopped at step {i + 1} of {sequence.Steps.Count}, {title}. {result.Message}",
                            IsOffline = result.IsOffline && !hasRun, LogPath = null };
                    else notes.Add($"Step {i + 1}, {title}, also failed: {result.Message}");
                    break;
                case DeploymentStatus.RebootRequired:
                    needsRestart = true;
                    break;
                case DeploymentStatus.Unconfirmed:
                    isUnconfirmed = true;
                    notes.Add($"Step {i + 1}, {title}: {result.Message}");
                    break;
                case DeploymentStatus.Skipped:
                    notes.Add($"Step {i + 1}, {title}: {result.Message}");
                    break;
            }
            if (step.Kind == StepKind.Restart && result.Status == DeploymentStatus.Succeeded) needsRestart = false;
            if (failure is not null && step.AlwaysRun && result.Status is DeploymentStatus.Succeeded)
                notes.Add($"Step {i + 1}, {title}, still ran.");
        }

        if (_temporary.Count > 0)
        {
            progress.Report(new(DeployStage.CleanUp));
            _log.AppendLine();
            foreach (var name in _temporary)
                _log.AppendLine(await copier.RemoveAsync(computer, name) ? "Removed a temporary folder."
                    : $"Couldn't remove {Deployer.GetTemporaryPath(name)}. Something may still be using it. A later deployment to this PC tries again.");
        }

        if (failure is not null && needsRestart) notes.Add("The PC also needs a restart.");
        var final = failure ?? new DeployResult(
            needsRestart ? DeploymentStatus.RebootRequired : isUnconfirmed ? DeploymentStatus.Unconfirmed : DeploymentStatus.Succeeded,
            (sequence.Steps.Count == 1 ? "The step finished." : $"All {sequence.Steps.Count} steps finished.")
            + (needsRestart ? " The PC needs a restart." : ""));
        if (notes.Count > 0) final = final with { Message = $"{final.Message} {string.Join(" ", notes)}" };
        _log.AppendLine().AppendLine("=== Result").AppendLine(final.Message);
        return final;
    }

    private async Task<DeployResult> RunStepAsync(SequenceStep step, IProgress<DeployProgress> stepProgress, CancellationToken cancel)
    {
        switch (step.Kind)
        {
            case StepKind.Package:
                return packages.TryGetValue(step.PackageId, out var package)
                    ? await deploy(package, stepProgress, cancel)
                    : new(DeploymentStatus.Failed, "Its package was removed.");
            case StepKind.Wait:
                stepProgress.Report(new(DeployStage.Wait));
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(step.WaitSeconds), cancel);
                    return new(DeploymentStatus.Succeeded, "Waited.");
                }
                catch (OperationCanceledException)
                {
                    return new(DeploymentStatus.Cancelled, "Cancelled.");
                }
            case StepKind.Restart:
                return await TryAsync(() => new PcRestart(computer, runScript, scriptTimeLimit, pace ?? RestartPace.Usual)
                    .RunAsync(step.WarnMinutes, stepProgress, cancel));
            case StepKind.Copy:
                return await TryAsync(() => CopyAsync(step, stepProgress, cancel));
            default:
                return await TryAsync(() => RunScriptStepAsync(step, stepProgress, cancel));
        }
    }

    private async Task<DeployResult> CopyAsync(SequenceStep step, IProgress<DeployProgress> stepProgress, CancellationToken cancel)
    {
        var source = getFolder(step.FolderId);
        if (!Directory.Exists(source)) return new(DeploymentStatus.Failed, "The server no longer has that folder. Edit the sequence and choose it again.");
        var destination = step.Destination.Trim();
        var name = $"ShellOut-{Guid.NewGuid():N}";
        // Added first, so it's removed even if copying stops partway.
        if (destination == "") _temporary.Add(name);
        try
        {
            await copier.CopyAsync(new(computer, source, name, destination), stepProgress, cancel);
        }
        catch (DeployException ex) when (ex.IsOffline)
        {
            _temporary.Remove(name); // It never got that far.
            throw;
        }
        return new(DeploymentStatus.Succeeded, $"Copied {step.DescribeFolder()} to {(destination == "" ? Deployer.GetTemporaryPath(name) : destination)}.");
    }

    private async Task<DeployResult> RunScriptStepAsync(SequenceStep step, IProgress<DeployProgress> stepProgress, CancellationToken cancel)
    {
        var result = await runScript(new(computer, step.Script, scriptTimeLimit)
        {
            StartIn = step.StartIn.Trim() is { Length: > 0 } folder ? folder : _temporary.Count > 0 ? Deployer.GetTemporaryPath(_temporary[^1]) : ""
        }, stepProgress, cancel);
        if (result.Output != "") _log.AppendLine(result.Output);
        return result switch
        {
            { TimedOut: true } => new(DeploymentStatus.Failed,
                $"The script was stopped, because it took longer than {scriptTimeLimit.TotalMinutes:0} minutes."),
            { ExitCode: 0 } => new(DeploymentStatus.Succeeded, "Done."),
            { ExitCode: 3010 or 1641 } => new(DeploymentStatus.RebootRequired, "Done. The PC needs a restart.", result.ExitCode),
            { Error: { Length: > 0 } error } => new(DeploymentStatus.Failed, error, result.ExitCode),
            _ => new(DeploymentStatus.Failed, $"The script ended with exit code {result.ExitCode}.", result.ExitCode)
        };
    }

    /// <summary>Turns any problem into a result.</summary>
    private static async Task<DeployResult> TryAsync(Func<Task<DeployResult>> run)
    {
        try
        {
            return await run();
        }
        catch (OperationCanceledException)
        {
            return new(DeploymentStatus.Cancelled, "Cancelled.");
        }
        catch (DeployException ex)
        {
            return new(ex.MayStillBeRunning ? DeploymentStatus.Unknown : DeploymentStatus.Failed, ex.Message) { IsOffline = ex.IsOffline };
        }
        catch (Exception ex)
        {
            return new(DeploymentStatus.Failed, ex.Message);
        }
    }

    private sealed class Relay(IProgress<DeployProgress> progress, string step) : IProgress<DeployProgress>
    {
        public void Report(DeployProgress value) => progress.Report(value with { Step = step });
    }
}
