using System.ComponentModel;
using System.Security.Principal;
using Microsoft.Extensions.Hosting.WindowsServices;
using ShellOut.Core;
using ShellOut.Server;

const string usage = """
    The Shell Out server deploys software and checks for updates in the background.

    ShellOut.Server install [--from <folder>]   Installs or updates the Windows service. The first time, it copies
                                                your packages and history, or those in another data folder.
    ShellOut.Server allow <account>             Lets an account or group connect. They'll be able to run software as
                                                SYSTEM on every PC the server can manage.
    ShellOut.Server remote on|off               Lets the same accounts connect from other PCs, or stops them.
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
        case ["remote", "on" or "off"]:
            ServiceSetup.SetRemote(args[1] == "on");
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

static async Task RunAsync()
{
    var isService = WindowsServiceHelpers.IsWindowsService();
    var data = isService ? DataFolder.ForService : DataFolder.ForCurrentUser;
    var settings = isService ? ServerSettings.Read(data) : new([]);
    await using var app = ServerHost.Build(data, ServerApi.PipeName,
        settings.AllowedAccounts.Select(a => new SecurityIdentifier(a)), allowRemote: settings.AllowRemote);
    if (!isService) Console.WriteLine($"Using {data.Root}. Press Ctrl+C to stop.");
    await app.RunAsync();
}
