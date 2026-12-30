using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace ShellOut.Core;

/// <summary>Recognizes the tool an EXE installer was made with, to suggest its silent options.</summary>
/// <param name="SilentOptions">Null if the tool wasn't recognized.</param>
public sealed record InstallerType(string Name, string? SilentOptions)
{
    // Markers appear near the start of the file, before the compressed contents.
    private const int BytesToSearch = 8 * 1024 * 1024;

    private static readonly (string Marker, InstallerType Type)[] Known =
    [
        (".wixburn", new("WiX", "/quiet /norestart")),
        ("Nullsoft.NSIS", new("NSIS", "/S")),
        ("NullsoftInst", new("NSIS", "/S")),
        ("JR.Inno.Setup", new("Inno Setup", "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART")),
        ("Inno Setup Setup Data", new("Inno Setup", "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART"))
    ];

    public static bool IsMsi(string path) => path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);

    public static bool IsSupported(string path) => IsMsi(path) || path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    /// <returns>The version in the file's details, or null if it has none or can't be read.</returns>
    public static string? ReadVersion(string path)
    {
        try
        {
            if (IsMsi(path)) return MsiInfo.Read(path).ProductVersion;
            var info = FileVersionInfo.GetVersionInfo(path);
            // Some files use commas, such as "3, 0, 24, 0".
            return new[] { info.ProductVersion, info.FileVersion }
                .Select(v => v?.Replace(" ", "").Replace(',', '.')).FirstOrDefault(VersionNumber.IsValid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return null;
        }
    }

    /// <returns>Null if the file isn't an EXE, can't be read, or wasn't recognized.</returns>
    public static InstallerType? Detect(string path)
    {
        if (!IsSupported(path) || IsMsi(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            var bytes = new byte[Math.Min(stream.Length, BytesToSearch)];
            stream.ReadExactly(bytes);
            return Known.FirstOrDefault(k => bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(k.Marker)) >= 0).Type;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
