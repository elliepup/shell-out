using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace ShellOut.Core;

/// <summary>Identifies the product inside an MSI file.</summary>
public sealed record MsiInfo(string ProductName, string ProductVersion, string ProductCode, string? UpgradeCode)
{
    /// <exception cref="Win32Exception">The file isn't a readable MSI.</exception>
    public static MsiInfo Read(string path)
    {
        // A null mode opens the file read-only.
        Check(MsiOpenDatabaseW(path, 0, out var database));
        try
        {
            return new(
                Property(database, "ProductName") ?? "",
                Property(database, "ProductVersion") ?? "",
                Property(database, "ProductCode") ?? throw new Win32Exception(1620),
                Property(database, "UpgradeCode"));
        }
        finally
        {
            MsiCloseHandle(database);
        }
    }

    private static string? Property(uint database, string name)
    {
        Check(MsiDatabaseOpenViewW(database, $"SELECT `Value` FROM `Property` WHERE `Property` = '{name}'", out var view));
        try
        {
            Check(MsiViewExecute(view, 0));
            if (MsiViewFetch(view, out var record) != 0) return null;
            try
            {
                var length = 1024;
                var value = new StringBuilder(length);
                Check(MsiRecordGetStringW(record, 1, value, ref length));
                return value.ToString();
            }
            finally
            {
                MsiCloseHandle(record);
            }
        }
        finally
        {
            MsiCloseHandle(view);
        }
    }

    private static void Check(int error)
    {
        if (error != 0) throw new Win32Exception(error);
    }

    [DllImport("msi", CharSet = CharSet.Unicode)]
    private static extern int MsiOpenDatabaseW(string path, nint mode, out uint database);

    [DllImport("msi", CharSet = CharSet.Unicode)]
    private static extern int MsiDatabaseOpenViewW(uint database, string query, out uint view);

    [DllImport("msi")]
    private static extern int MsiViewExecute(uint view, uint record);

    [DllImport("msi")]
    private static extern int MsiViewFetch(uint view, out uint record);

    [DllImport("msi", CharSet = CharSet.Unicode)]
    private static extern int MsiRecordGetStringW(uint record, uint field, StringBuilder value, ref int length);

    [DllImport("msi")]
    private static extern int MsiCloseHandle(uint handle);
}
