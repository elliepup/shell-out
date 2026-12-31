using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using System.Text.Json;
using Microsoft.Win32;
using ShellOut.Core;

namespace ShellOut.Manager;

/// <param name="Output">What it said, which explains any failure.</param>
public sealed record CommandResult(bool Succeeded, string Output);

/// <param name="input">Something private to pass on, such as a password.</param>
public delegate Task<CommandResult> RunFunction(string[] arguments, string? input = null);

/// <summary>Runs ShellOut.Server.exe, which is in the same folder.</summary>
internal static class ServerProgram
{
    private const int Cancelled = 1223;
    private static string Path => System.IO.Path.Combine(AppContext.BaseDirectory, "ShellOut.Server.exe");

    /// <summary>Only works for an administrator.</summary>
    public static async Task<CommandResult> RunAsync(string[] arguments, string? input = null)
    {
        var start = new ProcessStartInfo(Path)
        {
            CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            var (output, errors) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
            try
            {
                if (input is not null) await process.StandardInput.WriteLineAsync(input);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // It ended without needing it, and its output says why.
            }
            await process.WaitForExitAsync();
            return new(process.ExitCode == 0, (process.ExitCode == 0 ? await output : await errors).Trim());
        }
        catch (Win32Exception ex)
        {
            return new(false, $"Couldn't run ShellOut.Server.exe: {ex.Message}");
        }
    }

    /// <summary>Asks for an administrator first.</summary>
    /// <returns>False if that was refused or it failed.</returns>
    public static async Task<bool> RunElevatedAsync(string argument)
    {
        using var process = StartElevated(Path, argument, ProcessWindowStyle.Hidden);
        if (process is null) return true; // They changed their mind, so there's nothing to explain.
        await process.WaitForExitAsync();
        return process.ExitCode == 0;
    }

    public static void OpenPanel() => StartElevated(Environment.ProcessPath!, "", ProcessWindowStyle.Normal)?.Dispose();

    private static Process? StartElevated(string program, string arguments, ProcessWindowStyle style)
    {
        try
        {
            return Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = true, Verb = "runas", WindowStyle = style });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == Cancelled)
        {
            return null;
        }
    }
}

/// <param name="State">Null if the service isn't installed.</param>
/// <param name="Account">Blank if it isn't known.</param>
/// <param name="AllowRemote">Null if it isn't known, because only administrators can read that.</param>
public sealed record ServiceStatus(ServiceControllerStatus? State, string Account, bool? AllowRemote)
{
    private const string ServiceName = "ShellOutServer";

    public bool IsRunning => State == ServiceControllerStatus.Running;
    public bool IsLocalSystem => Account.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase);

    public string Describe() => State switch
    {
        null => "Not installed",
        ServiceControllerStatus.Running => "Running",
        ServiceControllerStatus.Stopped => "Stopped",
        ServiceControllerStatus.StartPending or ServiceControllerStatus.ContinuePending => "Starting…",
        ServiceControllerStatus.StopPending or ServiceControllerStatus.PausePending => "Stopping…",
        _ => "Paused"
    };

    public static ServiceControllerStatus? ReadState()
    {
        try
        {
            using var service = new ServiceController(ServiceName);
            return service.Status;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static ServiceStatus Read() => new(ReadState(),
        Registry.GetValue($@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{ServiceName}", "ObjectName", null) as string ?? "", ReadAllowRemote());

    private static bool? ReadAllowRemote()
    {
        try
        {
            if (!File.Exists(DataFolder.ForService.Settings)) return false;
            using var settings = JsonDocument.Parse(File.ReadAllText(DataFolder.ForService.Settings));
            return settings.RootElement.TryGetProperty("allowRemote", out var value) && value.GetBoolean();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
