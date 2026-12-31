using ShellOut.Core;
using ShellOut.Server;

namespace ShellOut.Tests;

/// <summary>Stands in for Active Directory, with one group in it.</summary>
internal sealed class FakeDirectory : IComputerDirectory
{
    public static readonly DirectoryGroup Lab = new(new("6f1c3f0e-0f5b-4c55-9a53-6f0c4f1f9a01"), "Lab PCs", false, "example.com/PCs");

    public string[] Computers { get; set; } = [];
    public bool IsDown { get; set; }

    public DirectoryGroup[] Search(string text)
    {
        Check();
        return Lab.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ? [Lab] : [];
    }

    public string[] GetComputers(DirectoryGroup group)
    {
        Check();
        return Computers;
    }

    public static readonly AccountMatch HelpDesk = new("S-1-5-32-551", @"BUILTIN\Backup Operators", "Help Desk", true, "example.com/Groups");

    public AccountMatch[] FindAccounts(string text)
    {
        Check();
        return HelpDesk.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ? [HelpDesk] : [];
    }

    private void Check()
    {
        if (IsDown) throw new DirectoryException("The server couldn't look that up in Active Directory: down", new InvalidOperationException());
    }
}
