using System.ComponentModel;
using Microsoft.Extensions.Hosting.WindowsServices;
using ShellOut.Core;
using ShellOut.Server;

const string usage = """
    The Shell Out server deploys software and checks for updates in the background.

    ShellOut.Server install [--from <folder>]   Installs or updates the Windows service. The first time, it copies
                                                your packages and history, or those in another data folder.
    ShellOut.Server allow <account> [role]      Lets an account or group connect. Without a role, they're an Admin,
                                                who can run anything as SYSTEM on every PC the server can manage.
    ShellOut.Server account <account>           Changes the account it runs as and deploys with, then asks for its password.
                                                Use "system" for Local System.
    ShellOut.Server remote on|off               Lets the same accounts connect from other PCs, or stops them. Add
                                                --require-signing to turn that on for file sharing if it's needed.
    ShellOut.Server start|stop|restart          Controls the service.
    ShellOut.Server uninstall                   Removes the service and keeps its data.
    ShellOut.Server                             Runs in this window, just for you, until you press Ctrl+C.
    """;

try
{
    switch (args)
    {
        case []:
            await RunAsync();
            return 0;
        case ["install"]:
            ServiceSetup.Install(DataFolder.ForCurrentUser);
            return 0;
        case ["install", "--from", var folder]:
            ServiceSetup.Install(new(Path.GetFullPath(folder)));
            return 0;
        // The MSI runs these two as SYSTEM.
        case ["msi-install", var account]:
            ServiceSetup.InstallFromMsi(account);
            return 0;
        case ["msi-uninstall"]:
            ServiceSetup.UninstallFromMsi();
            return 0;
        case ["allow", var account]:
            ServiceSetup.Allow(account);
            return 0;
        case ["allow", var account, var role]:
            ServiceSetup.Allow(account, role);
            return 0;
        case ["account", var account]:
            ServiceSetup.SetAccount(account, ReadPassword);
            return 0;
        case ["remote", "on" or "off"]:
            ServiceSetup.SetRemote(args[1] == "on");
            return 0;
        case ["remote", "on", "--require-signing"]:
            ServiceSetup.SetRemote(true, requireSigning: true);
            return 0;
        case ["start" or "stop" or "restart"]:
            ServiceSetup.Control(stop: args[0] != "start", start: args[0] != "stop");
            return 0;
        case ["uninstall"]:
            ServiceSetup.Uninstall();
            return 0;
        default:
            Console.Error.WriteLine(usage);
            return 2;
    }
}
catch (Exception ex) when (!WindowsServiceHelpers.IsWindowsService()
    && ex is SetupException or IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

// Never taken from the command line, where other programs could see it.
static string ReadPassword()
{
    if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
    Console.Write("Password: ");
    var password = new System.Text.StringBuilder();
    while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
    {
        if (key.Key != ConsoleKey.Backspace) password.Append(key.KeyChar);
        else if (password.Length > 0) password.Length--;
    }
    Console.WriteLine();
    return password.ToString();
}

static async Task RunAsync()
{
    var isService = WindowsServiceHelpers.IsWindowsService();
    var data = isService ? DataFolder.ForService : DataFolder.ForCurrentUser;
    await using var app = ServerHost.Build(data, ServerApi.PipeName);
    if (!isService) Console.WriteLine($"Using {data.Root}. Press Ctrl+C to stop.");
    await app.RunAsync();
}
