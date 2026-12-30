using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ShellOut.Core;

public static class InstallerSignature
{
    /// <returns>Who signed the file, or null if it has no signature that Windows trusts.</returns>
    public static string? GetSigner(string path)
    {
        try
        {
            if (!File.Exists(path) || !IsTrusted(path)) return null;
#pragma warning disable SYSLIB0057 // There is no replacement for reading a file's signature.
            using var certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            return certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException)
        {
            return null;
        }
    }

    private static bool IsTrusted(string path)
    {
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // Standard signature check.
        var file = new FileInfo { Size = Marshal.SizeOf<FileInfo>(), Path = path };
        var filePointer = Marshal.AllocHGlobal(file.Size);
        try
        {
            Marshal.StructureToPtr(file, filePointer, false);
            var data = new TrustData
            {
                Size = Marshal.SizeOf<TrustData>(),
                UiChoice = 2, // No windows.
                UnionChoice = 1, // A file.
                File = filePointer,
                StateAction = 1 // Verify.
            };
            var result = WinVerifyTrust(-1, ref action, ref data);
            data.StateAction = 2; // Release what verifying allocated.
            WinVerifyTrust(-1, ref action, ref data);
            return result == 0;
        }
        finally
        {
            Marshal.DestroyStructure<FileInfo>(filePointer);
            Marshal.FreeHGlobal(filePointer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public int Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string Path;
        public nint Handle, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public int Size;
        public nint PolicyData, SipData;
        public int UiChoice, RevocationChecks, UnionChoice;
        public nint File;
        public int StateAction;
        public nint StateHandle, UrlReference;
        public int ProviderFlags, UiContext;
        public nint SignatureSettings;
    }

    [DllImport("wintrust")]
    private static extern int WinVerifyTrust(nint window, ref Guid action, ref TrustData data);
}
