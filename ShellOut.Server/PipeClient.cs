using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ShellOut.Server;

/// <param name="Sids">Their own security ID, and those of the groups they're in.</param>
/// <param name="IsAdministrator">Of the server's PC, or running the server themselves.</param>
/// <param name="IsWeakSignIn">Connected from another PC using NTLM, which can be forged in ways Kerberos can't.</param>
public sealed record Caller(string Name, string[] Sids, bool IsAdministrator, bool IsWeakSignIn);

/// <summary>Finds out which Windows account is at the other end of a pipe.</summary>
internal static class PipeClient
{
    private const string Administrators = "S-1-5-32-544";
    private const uint TokenQuery = 0x8;
    private const nint CurrentThread = -2;

    /// <remarks>
    /// NamedPipeServerStream.RunAsClient isn't used because .NET code that runs as the client can't open files,
    /// not even .NET's own. This only holds the client's identity long enough to copy it.
    /// </remarks>
    public static Caller Identify(NamedPipeServerStream pipe)
    {
        RevertToSelf(); // Loads what the calls below need while we're still ourselves.
        SafeAccessTokenHandle token;
        bool opened;
        int error;
        if (!ImpersonateNamedPipeClient(pipe.SafePipeHandle)) throw new Win32Exception();
        try
        {
            opened = OpenThreadToken(CurrentThread, TokenQuery, openAsSelf: true, out token);
            error = Marshal.GetLastPInvokeError();
        }
        finally
        {
            // Carrying on as someone else would be unsafe.
            if (!RevertToSelf()) Environment.FailFast("Couldn't stop impersonating a client.");
        }
        using (token)
        {
            if (!opened) throw new Win32Exception(error);
            using var identity = new WindowsIdentity(token.DangerousGetHandle());
            // Leaves out groups that Windows has turned off, such as Administrators without elevation.
            string[] sids = [identity.User!.Value, .. identity.Groups!.Select(g => g.Value)];
            using var server = WindowsIdentity.GetCurrent();
            return new(identity.Name, sids, sids.Contains(Administrators) || identity.User == server.User, IsWeakSignIn(sids));
        }
    }

    /// <summary>Windows adds these groups to show how someone signed in.</summary>
    internal static bool IsWeakSignIn(IEnumerable<string> groups)
    {
        const string network = "S-1-5-2", ntlm = "S-1-5-64-10";
        var all = groups.ToHashSet();
        return all.Contains(network) && all.Contains(ntlm);
    }

    [DllImport("advapi32", SetLastError = true)]
    private static extern bool ImpersonateNamedPipeClient(SafePipeHandle pipe);

    [DllImport("advapi32", SetLastError = true)]
    private static extern bool OpenThreadToken(nint thread, uint access, bool openAsSelf, out SafeAccessTokenHandle token);

    [DllImport("advapi32", SetLastError = true)]
    private static extern bool RevertToSelf();
}
