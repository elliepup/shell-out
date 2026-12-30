using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace ShellOut.Core;

/// <summary>Looks up MSI products installed for all users of this PC.</summary>
internal static class InstalledProducts
{
    private const int InstalledState = 5; // INSTALLSTATE_DEFAULT

    public static bool IsInstalled(string productCode) => MsiQueryProductStateW(productCode) == InstalledState;

    /// <summary>The newest installed version of this product, including other releases of it.</summary>
    public static string? FindVersion(string productCode, string? upgradeCode)
    {
        var codes = new List<string> { productCode };
        var code = new StringBuilder(39);
        // The upgrade code is shared by every release of the same product.
        for (var i = 0; !string.IsNullOrEmpty(upgradeCode) && MsiEnumRelatedProductsW(upgradeCode!, 0, i, code) == 0; i++)
            codes.Add(code.ToString());

        return codes.Where(IsInstalled).Select(GetVersion).Where(VersionNumber.IsValid)
            .OrderByDescending(v => v!, Comparer<string>.Create(VersionNumber.Compare)).FirstOrDefault();
    }

    private static string? GetVersion(string productCode)
    {
        var length = 256;
        var version = new StringBuilder(length);
        return MsiGetProductInfoW(productCode, "VersionString", version, ref length) == 0 ? version.ToString() : null;
    }

    [DllImport("msi", CharSet = CharSet.Unicode)]
    private static extern int MsiQueryProductStateW(string productCode);

    [DllImport("msi", CharSet = CharSet.Unicode)]
    private static extern int MsiEnumRelatedProductsW(string upgradeCode, int reserved, int index, StringBuilder productCode);

    [DllImport("msi", CharSet = CharSet.Unicode)]
    private static extern int MsiGetProductInfoW(string productCode, string property, StringBuilder value, ref int length);
}
