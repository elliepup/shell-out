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
