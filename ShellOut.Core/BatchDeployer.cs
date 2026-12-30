using Microsoft.Data.Sqlite;

namespace ShellOut.Core;

public delegate Task<DeployResult> DeployFunction(DeployRequest request, IProgress<DeployProgress> progress,
    CancellationToken cancel);

/// <summary>Either progress on one PC or its final result.</summary>
public sealed record TargetUpdate(string Computer, DeployProgress? Progress = null, TargetResult? Result = null);

/// <summary>Deploys a package to several PCs, a few at a time, and records each in the history.</summary>
/// <param name="deploy">Replaces the real deployment in tests.</param>
public sealed class BatchDeployer(Store store, DeployFunction? deploy = null)
{
    /// <summary>Limits the load on the network and on the share holding the installer.</summary>
    public const int MaxParallel = 8;

    private readonly DeployFunction _deploy = deploy ?? Deployer.DeployAsync;

    /// <summary>Splits on spaces, commas, semicolons, and new lines, and removes duplicates.</summary>
    public static string[] ParseComputers(string text) => text
        .Split([' ', '\t', '\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Reports one result per PC. One PC failing or being cancelled doesn't throw.</summary>
    public async Task RunAsync(Package package, IEnumerable<string> computers, IProgress<TargetUpdate> updates,
        CancellationToken cancel = default)
    {
        using var slots = new SemaphoreSlim(MaxParallel);
        await Task.WhenAll(computers.Select(computer => Task.Run(async () =>
        {
            TargetResult result;
            try
            {
                await slots.WaitAsync(cancel);
                try
                {
                    result = await DeployOneAsync(package, computer, updates, cancel);
                }
                finally
                {
                    slots.Release();
                }
            }
            catch (OperationCanceledException)
            {
                result = new(DeploymentStatus.Cancelled, "Cancelled before it started.");
            }
            catch (SqliteException ex)
            {
                result = new(DeploymentStatus.Failed, $"Not deployed, because the history couldn't be saved: {ex.Message}");
            }
            updates.Report(new(computer, Result: result));
        }, CancellationToken.None)));
    }

    private async Task<TargetResult> DeployOneAsync(Package package, string computer,
        IProgress<TargetUpdate> updates, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var id = store.StartDeployment(package, computer);
        var result = await GetResultAsync(package, computer, updates, cancel);
        try
        {
            store.FinishDeployment(id, result);
            return result;
        }
        catch (SqliteException ex)
        {
            return result with { Message = $"{result.Message} The history couldn't be updated: {ex.Message}" };
        }
    }

    private async Task<TargetResult> GetResultAsync(Package package, string computer,
        IProgress<TargetUpdate> updates, CancellationToken cancel)
    {
        try
        {
            var request = new DeployRequest(computer, package.MsiPath) { ExtraArguments = package.Arguments };
            var result = await _deploy(request, new Relay(computer, updates), cancel);

            var status = !result.Success ? DeploymentStatus.Failed
                : result.RebootRequired ? DeploymentStatus.RebootRequired
                : DeploymentStatus.Succeeded;
            var message = result.Success ? result.Summary : $"{result.Summary.Trim()} (Exit code {result.ExitCode})";
            if (result.Warning is not null) message += $" {result.Warning}";
            return new(status, message, result.ExitCode, result.LogPath);
        }
        catch (OperationCanceledException)
        {
            return new(DeploymentStatus.Cancelled, "Cancelled. Nothing was installed.");
        }
        catch (DeployException ex)
        {
            return new(ex.MayStillBeRunning ? DeploymentStatus.Unknown : DeploymentStatus.Failed, ex.Message);
        }
        catch (Exception ex)
        {
            // An unexpected problem on one PC shouldn't stop the others.
            return new(DeploymentStatus.Failed, ex.Message);
        }
    }

    /// <summary>Tags progress with its PC. Unlike Progress&lt;T&gt;, it keeps reports in order.</summary>
    private sealed class Relay(string computer, IProgress<TargetUpdate> updates) : IProgress<DeployProgress>
    {
        public void Report(DeployProgress value) => updates.Report(new(computer, value));
    }
}
