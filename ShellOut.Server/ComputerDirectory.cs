using System.DirectoryServices;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using ShellOut.Core;

namespace ShellOut.Server;

/// <summary>Active Directory couldn't be reached, so it's worth trying again. The message is meant for the user.</summary>
public sealed class DirectoryException(string message, Exception inner) : Exception(message, inner);

/// <summary>Looks up groups of PCs, people, and groups of people in Active Directory.</summary>
public interface IComputerDirectory
{
    /// <summary>Finds groups and organizational units by part of their name.</summary>
    DirectoryGroup[] Search(string text);

    /// <summary>The names of the PCs in it, including ones in groups or units inside it, but not disabled ones.</summary>
    /// <exception cref="ServerException">It no longer exists.</exception>
    /// <exception cref="DirectoryException">Active Directory can't be reached.</exception>
    string[] GetComputers(DirectoryGroup group);

    /// <summary>Finds people and security groups by the start of their name or account.</summary>
    AccountMatch[] FindAccounts(string text);
}

/// <summary>Reads the domain of the PC the server runs on, as the server's account. It never changes anything.</summary>
internal sealed class ActiveDirectory : IComputerDirectory
{
    private const int NoSuchObject = unchecked((int)0x80072030);
    private const int MaxMatches = 50;
    private const string InChain = "1.2.840.113556.1.4.1941", HasFlags = "1.2.840.113556.1.4.803";

    public DirectoryGroup[] Search(string text) => text.Trim() == "" ? [] : Try(() =>
    {
        using var domain = OpenDomain();
        using var searcher = new DirectorySearcher(domain,
            $"(&(|(objectCategory=group)(objectCategory=organizationalUnit))(name=*{Escape(text.Trim())}*))",
            ["objectGUID", "name", "distinguishedName", "objectClass"]) { SizeLimit = MaxMatches };
        return Read(searcher, r =>
        {
            var path = (string)r.Properties["distinguishedName"][0]!;
            return new DirectoryGroup(new((byte[])r.Properties["objectGUID"][0]!), (string)r.Properties["name"][0]!,
                r.Properties["objectClass"].Contains("organizationalUnit"), DescribeLocation(path));
        }).OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    });

    public string[] GetComputers(DirectoryGroup group) => Try(() =>
    {
        using var entry = Open($"<GUID={group.Id}>");
        string path;
        try
        {
            path = (string)entry.Properties["distinguishedName"].Value!;
        }
        catch (COMException ex) when (ex.ErrorCode == NoSuchObject)
        {
            throw new ServerException($"{group.Name} is no longer in Active Directory, or the server's account can't see it.");
        }

        const string enabled = $"(objectCategory=computer)(!(userAccountControl:{HasFlags}:=2))";
        using var domain = group.IsUnit ? Open(path.Replace("/", @"\/")) : OpenDomain();
        var filter = enabled;
        if (!group.IsUnit)
        {
            // Everyone's primary group, usually Domain Computers, isn't listed with their other groups.
            var sid = new SecurityIdentifier((byte[])entry.Properties["objectSid"].Value!, 0).Value;
            filter += $"(|(memberOf:{InChain}:={Escape(path)})(primaryGroupID={sid[(sid.LastIndexOf('-') + 1)..]}))";
        }
        using var searcher = new DirectorySearcher(domain, $"(&{filter})", ["name"]) { PageSize = 500 };
        return Read(searcher, r => (string)r.Properties["name"][0]!).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    });

    public AccountMatch[] FindAccounts(string text) => text.Trim() == "" ? [] : Try(() =>
    {
        const string securityGroup = $"(objectCategory=group)(groupType:{HasFlags}:=2147483648)";
        const string enabledPerson = $"(objectCategory=person)(objectClass=user)(!(userAccountControl:{HasFlags}:=2))";
        using var domain = OpenDomain();
        // "anr" is Active Directory's own search by name, which covers first, last, and account names.
        using var searcher = new DirectorySearcher(domain, $"(&(anr={Escape(text.Trim())})(|(&{securityGroup})(&{enabledPerson})))",
            ["objectSid", "name", "displayName", "sAMAccountName", "distinguishedName", "objectClass"]) { SizeLimit = MaxMatches };
        return Read(searcher, r =>
        {
            var sid = new SecurityIdentifier((byte[])r.Properties["objectSid"][0]!, 0);
            var account = (string)r.Properties["sAMAccountName"][0]!;
            try
            {
                account = sid.Translate(typeof(NTAccount)).Value;
            }
            catch (SystemException)
            {
                // Still worth showing.
            }
            return new AccountMatch(sid.Value, account, (string)(r.Properties["displayName"].Count > 0 ? r.Properties["displayName"][0] : r.Properties["name"][0])!,
                r.Properties["objectClass"].Contains("group"), DescribeLocation((string)r.Properties["distinguishedName"][0]!));
        }).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    });

    private static List<T> Read<T>(DirectorySearcher searcher, Func<SearchResult, T> read)
    {
        using var results = searcher.FindAll();
        return [.. results.Cast<SearchResult>().Select(read)];
    }

    private static DirectoryEntry OpenDomain()
    {
        using var root = Open("RootDSE");
        return Open((string)root.Properties["defaultNamingContext"].Value!);
    }

    private static DirectoryEntry Open(string path) =>
        new($"LDAP://{path}", null, null, AuthenticationTypes.Secure | AuthenticationTypes.Signing | AuthenticationTypes.Sealing);

    private static T Try<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            throw new DirectoryException($"The server couldn't look that up in Active Directory: {ex.Message.Trim()}", ex);
        }
    }

    /// <summary>Makes text safe to put in a search, where some characters have a meaning.</summary>
    internal static string Escape(string text)
    {
        var safe = new StringBuilder();
        foreach (var c in text)
            if (c is '\\' or '*' or '(' or ')' or '\0') safe.Append(CultureInfo.InvariantCulture, $"\\{(int)c:x2}");
            else safe.Append(c);
        return safe.ToString();
    }

    /// <summary>Turns "OU=Lab,OU=PCs,DC=example,DC=com" into "example.com/PCs", leaving out its own name.</summary>
    internal static string DescribeLocation(string path)
    {
        // A backslash before a comma means it's part of a name.
        var parts = System.Text.RegularExpressions.Regex.Split(path, @"(?<!\\),").Skip(1)
            .Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToArray();
        var domain = string.Join('.', parts.Where(p => p[0].Equals("DC", StringComparison.OrdinalIgnoreCase)).Select(p => p[1]));
        var folders = parts.Where(p => !p[0].Equals("DC", StringComparison.OrdinalIgnoreCase)).Select(p => p[1].Replace(@"\,", ",")).Reverse();
        return string.Join('/', folders.Prepend(domain));
    }
}
