using ShellOut.Core;

const string usage = """
    Installs an MSI on another PC.

    Usage: ShellOut.Cli <computer> <path-to-msi> [--args "<options>"] [--timeout <minutes>]

    Exits with the installer's own code, 1 if it never reported one, or 2 for incorrect usage.
    """;

var extra = "";
var minutes = 30;
var valid = args.Length >= 2 && args.Length % 2 == 0;
for (var i = 2; valid && i < args.Length; i += 2)
{
    if (args[i] == "--args") extra = args[i + 1];
    else valid = args[i] == "--timeout" && int.TryParse(args[i + 1], out minutes) && minutes > 0;
}
if (!valid)
{
    Console.Error.WriteLine(usage);
    return 2;
}

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // Let the deployer clean up first.
    cancel.Cancel();
};

try
{
    var request = new DeployRequest(args[0], Path.GetFullPath(args[1]))
    {
        ExtraArguments = extra,
        Timeout = TimeSpan.FromMinutes(minutes)
    };
    var result = await Deployer.DeployAsync(request, new StagePrinter(), cancel.Token);

    Console.WriteLine($"{result.Summary} (exit code {result.ExitCode})");
    if (result.LogPath is not null) Console.WriteLine($"Log: {result.LogPath}");
    if (result.Warning is not null) Console.Error.WriteLine($"Warning: {result.Warning}");
    return result.ExitCode;
}
catch (DeployException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Cancelled. Nothing was installed.");
    return 1;
}

/// <summary>Prints each stage once. Progress&lt;T&gt; isn't used because it can report out of order here.</summary>
internal sealed class StagePrinter : IProgress<DeployProgress>
{
    private DeployStage? _last;

    public void Report(DeployProgress value)
    {
        if (value.Stage == _last) return;
        _last = value.Stage;
        Console.WriteLine(value.Stage switch
        {
            DeployStage.Connect => "Connecting...",
            DeployStage.Copy => "Copying installer...",
            DeployStage.Install => "Installing...",
            _ => "Cleaning up..."
        });
    }
}
