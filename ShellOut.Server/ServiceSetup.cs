using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ShellOut.Core;

namespace ShellOut.Server;

/// <param name="AllowedAccounts">From versions without roles. They could do everything.</param>
/// <param name="AllowRemote">Whether they can connect from other PCs.</param>
public sealed record ServerSettings(string[]? AllowedAccounts = null, bool AllowRemote = false)
{
    /// <summary>Who can connect, without being an administrator of this PC.</summary>
    public AccessEntry[]? Access { get; init; }
    /// <summary>Custom ones.</summary>
    public Role[] Roles { get; init; } = [];

    [JsonIgnore]
    public AccessEntry[] Entries => Access ?? [.. (AllowedAccounts ?? []).Select(a => CreateEntry(new(a), Role.Admin.Id))];

    public Role? FindRole(string id) => Role.BuiltIn.Concat(Roles).FirstOrDefault(r => r.Id == id);

    public static ServerSettings Read(DataFolder data) => File.Exists(data.Settings)
        ? JsonSerializer.Deserialize<ServerSettings>(File.ReadAllText(data.Settings), ServerApi.Json)!
        : new();

    public void Save(DataFolder data)
    {
        // Replaced in one go, because the server may be reading it.
        var temporary = data.Settings + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this with { AllowedAccounts = null, Access = Entries }, ServerApi.Json));
        File.Move(temporary, data.Settings, overwrite: true);
    }

    /// <summary>Gives an account or group a role, or changes it.</summary>
    public ServerSettings Allow(SecurityIdentifier account, string? roleId = null) =>
        this with { Access = [.. Entries.Where(e => e.Sid != account.Value), CreateEntry(account, roleId ?? Role.Admin.Id)] };

    private static AccessEntry CreateEntry(SecurityIdentifier account, string roleId)
    {
        var name = account.Value;
        try
        {
            name = account.Translate(typeof(NTAccount)).Value;
        }
        catch (SystemException)
        {
            // It was deleted, or the domain can't be reached.
        }
        return new(account.Value, name, false, roleId);
    }
}

/// <summary>A setup step failed. The message is meant for the user.</summary>
public sealed class SetupException(string message) : Exception(message);

/// <summary>Installs and removes the Windows service.</summary>
public static class ServiceSetup
{
    public const string ServiceName = "ShellOutServer";
    private const string DisplayName = "Shell Out Server";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private static string ProgramFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), DisplayName);

    /// <summary>Installs the service, or updates it if it's already installed. Settings and account are kept.</summary>
    public static void Install(DataFolder importFrom)
    {
        RequireAdministrator();
        // Without this, an administrator would have to run the app elevated.
        Install(importFrom, WindowsIdentity.GetCurrent().User);
    }

    /// <summary>For the MSI, which has already put the program in place and stopped the service.</summary>
    /// <param name="account">An account or group to allow, or blank to leave that as it is.</param>
    public static void InstallFromMsi(string account)
    {
        RequireAdministrator();
        Install(null, account.Trim() == "" ? null : FindAccount(account.Trim()));
    }

    private static void Install(DataFolder? importFrom, SecurityIdentifier? allowed)
    {
        var isUpdate = Exists();
        if (isUpdate) Stop();
        else CheckDataFolder(DataFolder.ForService.Root);

        CopyProgram();
        try
        {
            SetUp(isUpdate, importFrom, allowed);
        }
        catch when (!isUpdate && Exists())
        {
            // Don't leave half a service behind.
            Stop();
            RunSc("delete", ServiceName);
            throw;
        }
        Console.WriteLine(isUpdate ? "Updated and started the Shell Out server." : "Installed and started the Shell Out server.");
        if (GetAccount() == "LocalSystem")
            Console.WriteLine("""

                It runs as Local System for now, which usually can't deploy to other PCs. To change that, open the
                control panel, Shell Out Server in the Start menu, and choose an account that has local admin rights
                on those PCs.
                """);
    }

    private static void SetUp(bool isUpdate, DataFolder? importFrom, SecurityIdentifier? allowed)
    {
        if (!isUpdate)
            RunSc("create", ServiceName, "binPath=", $"\"{Path.Combine(ProgramFolder, "ShellOut.Server.exe")}\"",
                "start=", "delayed-auto", "DisplayName=", DisplayName);
        RunSc("description", ServiceName, "Deploys software to other PCs and checks for updates.");
        RunSc("failure", ServiceName, "reset=", "86400", "actions=", "restart/10000/restart/60000/restart/60000");
        // Gives the service its own identity, so its data stays private whichever account it runs as.
        RunSc("sidtype", ServiceName, "unrestricted");

        var data = DataFolder.ForService;
        Secure(data.Root);
        if (importFrom is not null)
            foreach (var message in data.ImportFrom(importFrom)) Console.WriteLine(message);
        if (allowed is not null) ServerSettings.Read(data).Allow(allowed).Save(data);
        if (!EventLog.SourceExists(ServiceName)) EventLog.CreateEventSource(ServiceName, "Application");

        Start();
    }

    public static void Uninstall()
    {
        RequireAdministrator();
        if (!Exists()) throw new SetupException("The Shell Out server isn't installed.");
        Stop();
        RunSc("delete", ServiceName);
        Console.WriteLine($"Removed the service. Its packages and history are still in {DataFolder.ForService.Root},");
        Console.WriteLine($"and its program files are in {ProgramFolder}. Delete those folders if you don't need them.");
    }

    /// <summary>For the MSI, which removes the program itself. Keeps the data.</summary>
    public static void UninstallFromMsi()
    {
        RequireAdministrator();
        if (!Exists()) return;
        Stop();
        RunSc("delete", ServiceName);
    }

    /// <param name="role">The name of a role, or null for Admin.</param>
    public static void Allow(string account, string? role = null)
    {
        RequireAdministrator();
        if (!Exists()) throw new SetupException("Install the Shell Out server first.");
        var settings = ServerSettings.Read(DataFolder.ForService);
        var chosen = role is null ? Role.Admin
            : Role.BuiltIn.Concat(settings.Roles).FirstOrDefault(r => r.Name.Equals(role, StringComparison.OrdinalIgnoreCase))
                ?? throw new SetupException($"There's no role called {role}. Choose from {string.Join(", ", Role.BuiltIn.Concat(settings.Roles).Select(r => r.Name))}.");
        settings.Allow(FindAccount(account), chosen.Id).Save(DataFolder.ForService);
        Console.WriteLine($"{account} can use the server as {chosen.Name}{ApplyNow()}.");
    }

    private static SecurityIdentifier FindAccount(string account)
    {
        try
        {
            return (SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
        }
        catch (IdentityNotMappedException)
        {
            throw new SetupException($"Couldn't find an account named {account}.");
        }
    }

    /// <summary>A running server notices changed settings the next time someone uses it, so this does.</summary>
    /// <returns>When it applies, to finish a sentence with.</returns>
    private static string ApplyNow()
    {
        using var service = new ServiceController(ServiceName);
        if (service.Status != ServiceControllerStatus.Running) return " once the service is running";
        try
        {
            using var client = new ServerClient();
            if (client.GetStateAsync(null).Wait(TimeSpan.FromSeconds(20))) return " now";
        }
        catch (AggregateException)
        {
            // Said below.
        }
        return " once you restart the Shell Out Server service";
    }

    public static void Control(bool stop, bool start)
    {
        RequireAdministrator();
        if (!Exists()) throw new SetupException("Install the Shell Out server first.");
        if (stop) Stop();
        if (start) Start();
    }

    /// <summary>Changes the account the service runs as and deploys with.</summary>
    /// <param name="account">Such as CORP\svc-shellout, or "system" for Local System.</param>
    /// <param name="readPassword">Only used if the account needs one.</param>
    public static void SetAccount(string account, Func<string> readPassword)
    {
        RequireAdministrator();
        if (!Exists()) throw new SetupException("Install the Shell Out server first.");
        account = account.Trim();
        if (account.Equals("system", StringComparison.OrdinalIgnoreCase)) ServiceAccount.Use(ServiceName, "LocalSystem", "");
        else
        {
            // Windows only knows ".\ann" as an account on this PC in some places.
            var sid = FindAccount(account.StartsWith(@".\") ? $@"{Environment.MachineName}\{account[2..]}" : account);
            var name = sid.Translate(typeof(NTAccount)).Value;
            // Windows looks after the passwords of managed service accounts and built-in ones.
            var needsPassword = !name.EndsWith('$') && !sid.IsWellKnown(WellKnownSidType.NetworkServiceSid)
                && !sid.IsWellKnown(WellKnownSidType.LocalServiceSid);
            var password = needsPassword ? readPassword() : "";
            ServiceAccount.AllowServiceLogOn(sid);
            // The service would only say that it couldn't start.
            if (needsPassword) ServiceAccount.CheckPassword(name, password);
            ServiceAccount.Use(ServiceName, name, password);
            account = name;
        }
        Stop();
        Start();
        Console.WriteLine($"The Shell Out server now runs as {(account.Equals("system", StringComparison.OrdinalIgnoreCase) ? "Local System" : account)}.");
    }

    /// <param name="requireSigning">Turns on what this needs, instead of refusing.</param>
    public static void SetRemote(bool isAllowed, bool requireSigning = false)
    {
        RequireAdministrator();
        if (!Exists()) throw new SetupException("Install the Shell Out server first.");
        if (isAllowed && requireSigning) RunPowerShell("Set-SmbServerConfiguration -RequireSecuritySignature $true -Force");
        if (isAllowed && !RequiresSigning())
            throw new SetupException("""
                Windows file sharing on this PC doesn't require signing yet. Without it, someone on the network could
                take over an administrator's connection. To require it, run this in PowerShell as an administrator,
                then try again:

                    Set-SmbServerConfiguration -RequireSecuritySignature $true

                It applies to all file sharing on this PC. Every supported version of Windows can sign, but check
                first if old devices, such as scanners, save files here.
                """);
        (ServerSettings.Read(DataFolder.ForService) with { AllowRemote = isAllowed }).Save(DataFolder.ForService);
        Console.WriteLine($"Apps on other PCs {(isAllowed ? "can" : "can't")} connect{ApplyNow()}.");
        if (isAllowed) Console.WriteLine($"In the app, choose Server and enter {Environment.MachineName}.");
    }

    /// <summary>Asks Windows, because the default differs between versions.</summary>
    private static bool RequiresSigning() =>
        RunPowerShell("(Get-SmbServerConfiguration).RequireSecuritySignature").Trim().Equals("True", StringComparison.OrdinalIgnoreCase);

    private static string RunPowerShell(string command)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            RedirectStandardOutput = true,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", command }
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }

    /// <summary>Windows works these out from the service's name, so it's the same on every PC.</summary>
    internal static SecurityIdentifier GetServiceSid(string serviceName)
    {
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes(serviceName.ToUpperInvariant()));
        return new($"S-1-5-80-{string.Join('-', Enumerable.Range(0, 5).Select(i => BitConverter.ToUInt32(hash, i * 4)))}");
    }

    internal static DirectorySecurity CreateFolderSecurity()
    {
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var security = new DirectorySecurity();
        security.SetOwner(administrators);
        // Drops the permissions ProgramData gives every user.
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var (sid, rights) in new[]
        {
            (administrators, FileSystemRights.FullControl),
            (new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl),
            (GetServiceSid(ServiceName), FileSystemRights.Modify)
        })
            security.AddAccessRule(new(sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private static void Secure(string folder)
    {
        if (Directory.Exists(folder)) new DirectoryInfo(folder).SetAccessControl(CreateFolderSecurity());
        else CreateFolderSecurity().CreateDirectory(folder);
    }

    /// <summary>Any user can create folders in ProgramData, so don't trust one that an administrator didn't make.</summary>
    private static void CheckDataFolder(string folder)
    {
        if (!Directory.Exists(folder)) return;
        var owner = new DirectoryInfo(folder).GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (owner is null || !(owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
                               || owner.IsWellKnown(WellKnownSidType.LocalSystemSid)))
            throw new SetupException($"{folder} already exists, but wasn't created by an administrator. "
                + "Check what's in it, then move or delete it and try again.");
    }

    private static void CopyProgram()
    {
        var source = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (source.Equals(ProgramFolder, StringComparison.OrdinalIgnoreCase)) return;
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(ProgramFolder, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyWhenUnlocked(file, target);
        }
    }

    /// <summary>A service counts as stopped slightly before Windows unlocks its files.</summary>
    private static void CopyWhenUnlocked(string source, string target)
    {
        for (var tries = 0; ; tries++)
        {
            try
            {
                File.Copy(source, target, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && tries < 20)
            {
                Thread.Sleep(500);
            }
        }
    }

    private static bool Exists() => ServiceController.GetServices().Any(s => s.ServiceName == ServiceName);

    private static string? GetAccount() => Microsoft.Win32.Registry.GetValue(
        $@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{ServiceName}", "ObjectName", null) as string;

    private static void Stop()
    {
        using var service = new ServiceController(ServiceName);
        if (service.Status == ServiceControllerStatus.Stopped) return;
        Console.WriteLine("Stopping the service…");
        if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
        Wait(service, ServiceControllerStatus.Stopped, "stop");
    }

    private static void Start()
    {
        using var service = new ServiceController(ServiceName);
        service.Start();
        Wait(service, ServiceControllerStatus.Running, "start");
    }

    private static void Wait(ServiceController service, ServiceControllerStatus status, string action)
    {
        try
        {
            service.WaitForStatus(status, Timeout);
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            throw new SetupException($"The service didn't {action}. Look in Event Viewer, under Windows Logs > Application.");
        }
    }

    private static void RunSc(params string[] arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe")) { RedirectStandardOutput = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new SetupException($"Couldn't set up the service: {output.Trim()}");
    }

    private static void RequireAdministrator()
    {
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
            throw new SetupException("Run this from a terminal opened with Run as administrator.");
    }
}
