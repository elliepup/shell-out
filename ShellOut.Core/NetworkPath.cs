using System.Runtime.InteropServices;
using System.Text;

namespace ShellOut.Core;

public static class NetworkPath
{
    /// <summary>
    /// Turns a path on a mapped drive (Z:\app.msi) into its network path (\\server\share\app.msi),
    /// because drive letters belong to one user and don't work from another account.
    /// </summary>
    public static string ToUnc(string path)
    {
        if (path.Length < 3 || path[1] != ':' || !char.IsAsciiLetter(path[0])) return path;
        var length = 1024;
        var remote = new StringBuilder(length);
        return WNetGetConnectionW(path[..2], remote, ref length) == 0
            ? remote.ToString().TrimEnd('\\') + path[2..]
            : path; // A local drive.
    }

    [DllImport("mpr", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnectionW(string localName, StringBuilder remoteName, ref int length);
}
