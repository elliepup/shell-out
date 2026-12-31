using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ShellOut.Server;

/// <summary>Changes which account a service on this PC runs as, the way Services does.</summary>
internal static class ServiceAccount
{
    private const uint NoChange = 0xFFFFFFFF, ScManagerConnect = 0x1, ServiceChangeConfig = 0x2;
    private const int LogonAsService = 5, WrongPassword = 1326, NotAllowed = 1385;

    /// <exception cref="SetupException">Windows doesn't accept it.</exception>
    public static void CheckPassword(string account, string password)
    {
        var parts = account.Split('\\', 2);
        if (LogonUserW(parts[^1], parts.Length == 2 ? parts[0] : ".", password, LogonAsService, 0, out var token))
        {
            token.Dispose();
            return;
        }
        var error = Marshal.GetLastPInvokeError();
        throw new SetupException(error switch
        {
            WrongPassword => $"The password for {account} isn't right.",
            NotAllowed => $"{account} isn't allowed to run services on this PC. Group Policy may control that, under Log on as a service.",
            _ => $"{account} can't sign in: {new Win32Exception(error).Message}"
        });
    }

    public static void Use(string service, string account, string password)
    {
        var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager == 0) throw new Win32Exception();
        try
        {
            var handle = OpenServiceW(manager, service, ServiceChangeConfig);
            if (handle == 0) throw new Win32Exception();
            try
            {
                if (!ChangeServiceConfigW(handle, NoChange, NoChange, NoChange, null, null, 0, null, account, password, null)) throw new Win32Exception();
            }
            finally
            {
                CloseServiceHandle(handle);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    /// <summary>Lets the account run services. Does nothing if it already can.</summary>
    public static void AllowServiceLogOn(SecurityIdentifier account)
    {
        const uint createAccount = 0x10, lookupNames = 0x800;
        var attributes = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>() };
        ThrowIfFailed(LsaOpenPolicy(0, ref attributes, createAccount | lookupNames, out var policy));
        try
        {
            var sid = new byte[account.BinaryLength];
            account.GetBinaryForm(sid, 0);
            const string right = "SeServiceLogonRight";
            var text = Marshal.StringToHGlobalUni(right);
            try
            {
                var rights = new[] { new UnicodeString { Length = (ushort)(right.Length * 2), MaximumLength = (ushort)(right.Length * 2 + 2), Buffer = text } };
                ThrowIfFailed(LsaAddAccountRights(policy, sid, rights, 1));
            }
            finally
            {
                Marshal.FreeHGlobal(text);
            }
        }
        finally
        {
            _ = LsaClose(policy);
        }
    }

    private static void ThrowIfFailed(uint status)
    {
        if (status != 0) throw new Win32Exception(LsaNtStatusToWinError(status));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public nint RootDirectory, ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length, MaximumLength;
        public nint Buffer;
    }

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUserW(string user, string domain, string password, int type, int provider, out SafeAccessTokenHandle token);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenServiceW(nint manager, string name, uint access);

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ChangeServiceConfigW(nint service, uint type, uint startType, uint errorControl, string? path, string? group,
        nint tag, string? dependencies, string? account, string? password, string? displayName);

    [DllImport("advapi32")]
    private static extern bool CloseServiceHandle(nint handle);

    [DllImport("advapi32")]
    private static extern uint LsaOpenPolicy(nint system, ref ObjectAttributes attributes, uint access, out nint policy);

    [DllImport("advapi32")]
    private static extern uint LsaAddAccountRights(nint policy, byte[] sid, UnicodeString[] rights, uint count);

    [DllImport("advapi32")]
    private static extern uint LsaClose(nint policy);

    [DllImport("advapi32")]
    private static extern int LsaNtStatusToWinError(uint status);
}
