using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ShellOut.Core;

/// <summary>
/// Manages a service on another PC. Each call opens its own connection, so a dropped
/// network connection only affects the call in progress.
/// </summary>
internal static class RemoteService
{
    private const uint ScManagerConnect = 0x0001, ScManagerCreateService = 0x0002;
    private const uint ServiceQueryStatus = 0x0004, ServiceStart = 0x0010, Delete = 0x00010000;
    private const uint OwnProcess = 0x10, DemandStart = 3, ErrorNormal = 1;
    private const int ErrorServiceDoesNotExist = 1060, ErrorMarkedForDelete = 1072;
    private const uint StateStopped = 1;

    /// <summary>Throws if we can't create services on the PC.</summary>
    public static void CheckAccess(string computer) =>
        OpenManager(computer, ScManagerConnect | ScManagerCreateService).Dispose();

    public static void Create(string computer, string name, string commandLine)
    {
        using var manager = OpenManager(computer, ScManagerConnect | ScManagerCreateService);
        // A null account means LocalSystem.
        using var service = CreateServiceW(manager, name, name, ServiceQueryStatus | ServiceStart | Delete,
            OwnProcess, DemandStart, ErrorNormal, commandLine, null, 0, null, null, null);
        ThrowIfInvalid(service);
    }

    public static void Start(string computer, string name, string argument)
    {
        using var manager = OpenManager(computer, ScManagerConnect);
        using var service = OpenServiceW(manager, name, ServiceStart);
        ThrowIfInvalid(service);
        if (!StartServiceW(service, 1, [argument])) throw new Win32Exception();
    }

    /// <summary>True if the service has stopped or no longer exists.</summary>
    public static bool IsStopped(string computer, string name)
    {
        using var manager = OpenManager(computer, ScManagerConnect);
        using var service = OpenServiceW(manager, name, ServiceQueryStatus);
        if (service.IsInvalid && Marshal.GetLastPInvokeError() == ErrorServiceDoesNotExist) return true;
        ThrowIfInvalid(service);
        if (!QueryServiceStatus(service, out var status)) throw new Win32Exception();
        return status.CurrentState == StateStopped;
    }

    /// <summary>Removes the service. If it is running, Windows removes it once it stops.</summary>
    public static void Remove(string computer, string name)
    {
        using var manager = OpenManager(computer, ScManagerConnect);
        using var service = OpenServiceW(manager, name, Delete);
        if (service.IsInvalid && Marshal.GetLastPInvokeError() == ErrorServiceDoesNotExist) return;
        ThrowIfInvalid(service);
        if (!DeleteService(service) && Marshal.GetLastPInvokeError() != ErrorMarkedForDelete)
            throw new Win32Exception();
    }

    private static ServiceHandle OpenManager(string computer, uint access)
    {
        var manager = OpenSCManagerW($@"\\{computer}", null, access);
        ThrowIfInvalid(manager);
        return manager;
    }

    private static void ThrowIfInvalid(ServiceHandle handle)
    {
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode,
            ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManagerW(string machine, string? database, uint access);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle CreateServiceW(ServiceHandle manager, string name, string displayName,
        uint access, uint type, uint startType, uint errorControl, string binaryPath, string? loadOrderGroup,
        nint tagId, string? dependencies, string? account, string? password);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string name, uint access);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceW(ServiceHandle service, uint argCount, string[] args);

    [DllImport("advapi32", SetLastError = true)]
    private static extern bool QueryServiceStatus(ServiceHandle service, out ServiceStatus status);

    [DllImport("advapi32", SetLastError = true)]
    private static extern bool DeleteService(ServiceHandle service);

    [DllImport("advapi32")]
    private static extern bool CloseServiceHandle(nint handle);
}
