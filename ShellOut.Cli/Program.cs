using ShellOut.Core;

const string usage = """
    Runs an MSI or EXE installer on another PC.

    Usage: ShellOut.Cli <computer> <path-to-installer> [--args "<options>"] [--timeout <minutes>] [--force]

    MSIs install silently. For an EXE, pass its silent option with --args, such as "/S".
    PCs that already have the same MSI or a newer version are left alone, unless you use --force.

    Exits with the installer's own code, 0 if it wasn't needed, 1 if it never reported one,
    or 2 for incorrect usage.
    """;

var force = args.Contains("--force");
args = [.. args.Where(a => a != "--force")];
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

if (extra == "" && !InstallerType.IsMsi(args[1]))
    Console.Error.WriteLine("Warning: without a silent option, an EXE may wait forever for someone to click a button.");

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
        Force = force,
        Timeout = TimeSpan.FromMinutes(minutes)
    };
    var result = await Deployer.DeployAsync(request, new StagePrinter(), cancel.Token);

    Console.WriteLine(result.Message);
    if (result.LogPath is not null) Console.WriteLine($"Log: {result.LogPath}");
    return result.ExitCode ?? 0;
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
            DeployStage.Check => "Checking...",
            DeployStage.Copy => "Copying installer...",
            DeployStage.Install => "Installing...",
            _ => "Cleaning up..."
        });
    }
}
