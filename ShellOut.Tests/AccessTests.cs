using System.IO.Pipes;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using ShellOut.Core;
using ShellOut.Server;
using Xunit;

namespace ShellOut.Tests;

/// <summary>What each role can do. The tests connect as themselves, and the server is told that they're someone else.</summary>
public sealed class AccessTests : IAsyncLifetime
{
    // These exist on every PC, so Windows can name them.
    private const string Ann = "S-1-5-32-547", HelpDesk = "S-1-5-32-551", Others = "S-1-5-32-552";
    private static readonly Caller Owner = new(@"CORP\owner", ["S-1-5-21-1-2-3-500"], true, false);

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("shellout-access-");
    private readonly string _pipe = $"ShellOut-test-{Guid.NewGuid():N}";
    private readonly DataFolder _data;
    private readonly FakeDirectory _directory = new();
    private readonly List<ServerClient> _clients = [];
    private Caller _next = Owner;
    private WebApplication _server = null!;
    private ServerClient _owner = null!;

    public AccessTests() => _data = new(Path.Combine(_folder.FullName, "server"));

    public async Task InitializeAsync()
    {
        _server = ServerHost.Build(_data, _pipe, (_, _, _) => Task.FromResult(new DeployResult(DeploymentStatus.Succeeded, "ok")), new NoWeb(),
            runScript: (_, _, _) => Task.FromResult(new ScriptResult(0)), directory: _directory, identify: _ => _next);
        await _server.StartAsync();
        _owner = await ConnectAsync(Owner);
    }

    public async Task DisposeAsync()
    {
        foreach (var client in _clients) client.Dispose();
        await _server.StopAsync();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        _folder.DeleteWhenUnlocked();
    }

    private sealed class NoWeb : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>The server only asks who someone is once for each connection, and a client keeps using the same one.</summary>
    private async Task<ServerClient> ConnectAsync(Caller caller)
    {
        _next = caller;
        var client = new ServerClient("", _pipe);
        _clients.Add(client);
        try
        {
            await client.GetStateAsync(null);
        }
        catch (ServerException)
        {
            // Some of them don't have access.
        }
        return client;
    }

    private Task<ServerClient> ConnectAsync(params string[] sids) => ConnectAsync(new Caller(@"CORP\ann", sids, false, false));

    private Task GiveAsync(string sid, string role) => _owner.SaveAccessAsync(new(sid, "", false, role));

    private static async Task<bool> IsRefusedAsync(Func<Task> action)
    {
        try
        {
            await action();
            return false;
        }
        catch (ServerException ex)
        {
            return ex.Message.StartsWith("Your role");
        }
    }

    [Fact]
    public void EveryEndpointSaysWhoCanUseIt()
    {
        var endpoints = _server.Services.GetRequiredService<EndpointDataSource>().Endpoints;
        Assert.InRange(endpoints.Count, 40, 100);
        Assert.All(endpoints, e => Assert.NotNull(e.Metadata.GetMetadata<NeededPermission>()));
        // Anything that isn't a plain read needs a permission, apart from the searches and one that checks for itself.
        Assert.Equal(["HTTP: POST /api/changes", "HTTP: POST /api/groups", "HTTP: POST /api/history"], endpoints
            .Where(e => e.Metadata.GetMetadata<NeededPermission>()!.Permission is null && !e.DisplayName!.StartsWith("HTTP: GET")).Select(e => e.DisplayName!).Order());
    }

    [Fact]
    public async Task EachPermissionAllowsItsOwnThings()
    {
        var installer = Path.Combine(_folder.FullName, "app.msi");
        File.WriteAllBytes(installer, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]);
        var package = await _owner.SavePackageAsync(new(0, "App", installer, "") { Version = "1.0" });
        var sequence = await _owner.SaveSequenceAsync(new(0, "Steps", [new() { Script = "x" }]));
        var tomorrow = DateTimeOffset.Now.AddDays(1);
        (Permission Needed, Func<ServerClient, Task> Action)[] actions =
        [
            (Permission.Deploy, c => c.StartRunAsync(new(package.Id, ["PC-1"], false))),
            (Permission.Deploy, c => c.CancelRunAsync(1)),
            (Permission.Deploy, c => c.RetryRunAsync(1)),
            (Permission.Schedule, c => c.AddScheduleAsync(new(package.Id, ["PC-1"], false, tomorrow, 0))),
            (Permission.Schedule, c => c.RemoveScheduleAsync(99)),
            (Permission.Groups, c => c.SaveComputerGroupAsync(new(0, Guid.NewGuid().ToString(), ["PC-1"]))),
            (Permission.Groups, c => c.DeleteComputerGroupAsync(99)),
            (Permission.Packages, c => c.SavePackageAsync(package with { Arguments = "x" })),
            (Permission.Packages, c => c.DeletePackageAsync(99)),
            (Permission.Packages, c => c.UploadAsync(installer, null, default)),
            (Permission.Packages, c => c.CheckForUpdatesAsync()),
            (Permission.Packages, c => c.SetGroupAsync(new([new(ItemKind.Package, package.Id)], "G"))),
            (Permission.Sequences, c => c.SaveSequenceAsync(sequence)),
            (Permission.Sequences, c => c.DeleteSequenceAsync(99)),
            (Permission.Sequences, c => c.SetGroupAsync(new([new(ItemKind.Sequence, sequence.Id)], "G"))),
            (Permission.Settings, c => c.SaveOptionsAsync(new(MaxParallel: Random.Shared.Next(1, 90)))),
            (Permission.Access, c => c.GetAccessAsync()),
            (Permission.Access, c => c.FindAccountsAsync("help")),
            (Permission.Access, c => c.SaveRoleAsync(new("", Guid.NewGuid().ToString(), []))),
            (Permission.Access, c => c.RemoveRoleAsync("x")),
            (Permission.Access, c => c.SaveAccessAsync(new(Others, "", true, "Viewer"))),
            (Permission.Access, c => c.RemoveAccessAsync("x"))
        ];
        foreach (var permission in Enum.GetValues<Permission>())
        {
            Assert.Contains(actions, a => a.Needed == permission);
            var role = await _owner.SaveRoleAsync(new("", $"Only {permission}", [permission]));
            await GiveAsync(Ann, role.Id);
            var client = await ConnectAsync(Ann);
            foreach (var (needed, action) in actions)
                Assert.Equal(needed != permission, await IsRefusedAsync(() => action(client)));
            // Everyone can look.
            await client.GetPackagesAsync();
            await client.GetHistoryAsync();
            Assert.Equal([permission], (await client.GetStateAsync(null)).Permissions);
        }
    }

    [Fact]
    public async Task ChangesApplyRightAway()
    {
        var ann = await ConnectAsync(Ann, HelpDesk);
        Assert.Contains("doesn't have access", (await Assert.ThrowsAsync<ServerException>(() => ann.GetStateAsync(null))).Message);
        await GiveAsync(HelpDesk, "Viewer");
        Assert.Empty((await ann.GetStateAsync(null)).Permissions);
        await GiveAsync(HelpDesk, "Operator");
        Assert.Equal(Role.Operator.Permissions, (await ann.GetStateAsync(null)).Permissions);

        // Someone in several groups gets everything those roles allow.
        var role = await _owner.SaveRoleAsync(new("", "Packager", [Permission.Packages, Permission.Deploy]));
        await GiveAsync(Ann, role.Id);
        var state = await ann.GetStateAsync(null);
        Assert.Equal([Permission.Deploy, Permission.Schedule, Permission.Groups, Permission.Packages], state.Permissions);
        Assert.Equal(["Operator", "Packager"], state.Roles.Order());
        await _owner.SaveRoleAsync(role with { Permissions = [Permission.Settings] });
        Assert.DoesNotContain(Permission.Packages, (await ann.GetStateAsync(null)).Permissions);

        await _owner.RemoveAccessAsync(HelpDesk);
        await _owner.RemoveAccessAsync(Ann);
        await Assert.ThrowsAsync<ServerException>(() => ann.GetPackagesAsync());

        var changes = (await _owner.GetChangesAsync(new(Area: ChangeArea.Access))).Items.Select(c => $"{c.Subject}: {c.Description}").ToArray();
        Assert.Equal("Removed their access", changes[0][(changes[0].LastIndexOf(": ") + 2)..]);
        Assert.Contains("Packager role: Now allowed: Change server settings and cleanup; No longer allowed: Deploy, retry, and cancel; "
            + "No longer allowed: Add and edit packages, and approve updates", changes);
        Assert.Contains(changes, c => c.EndsWith(": Role: Viewer \u2192 Operator"));

        // The command line changes the file directly.
        ServerSettings.Read(_data).Allow(new(Ann), "Viewer").Save(_data);
        File.SetLastWriteTimeUtc(_data.Settings, DateTime.UtcNow.AddSeconds(5));
        Assert.Equal(["Viewer"], (await ann.GetStateAsync(null)).Roles);
    }

    [Fact]
    public async Task NobodyLocksThemselvesOut()
    {
        await GiveAsync(Ann, "Admin");
        var ann = await ConnectAsync(Ann);
        await Assert.ThrowsAsync<ServerException>(() => ann.SaveAccessAsync(new(Ann, "", false, "Operator")));
        await Assert.ThrowsAsync<ServerException>(() => ann.RemoveAccessAsync(Ann));
        Assert.Equal(["Admin"], (await ann.GetStateAsync(null)).Roles);
        await GiveAsync(Ann, "Operator"); // Someone else can.
        Assert.True(await IsRefusedAsync(() => ann.GetAccessAsync()));
        // Administrators of the server always can, even with nobody listed.
        await _owner.RemoveAccessAsync(Ann);
        Assert.Empty((await _owner.GetAccessAsync()).Entries);
    }

    [Fact]
    public async Task ChecksRolesAndNames()
    {
        await Assert.ThrowsAsync<ServerException>(() => _owner.SaveRoleAsync(new("", " ", [])));
        await Assert.ThrowsAsync<ServerException>(() => _owner.SaveRoleAsync(new("", "admin", [])));
        await Assert.ThrowsAsync<ServerException>(() => _owner.SaveRoleAsync(new("Operator", "Mine", [])));
        await Assert.ThrowsAsync<ServerException>(() => _owner.SaveRoleAsync(new("made-up", "Mine", [])));
        await Assert.ThrowsAsync<ServerException>(() => _owner.SaveRoleAsync(new("", "Mine", [(Permission)99])));
        await Assert.ThrowsAsync<ServerException>(() => GiveAsync(Ann, "made-up"));
        await Assert.ThrowsAsync<ServerException>(() => GiveAsync("nobody", "Viewer"));
        await Assert.ThrowsAsync<ServerException>(() => GiveAsync("S-1-5-21-1-2-3-1234", "Viewer"));
        foreach (var everyone in new[] { "S-1-1-0", "S-1-5-11", "S-1-5-32-545" })
            Assert.Contains("nearly everyone", (await Assert.ThrowsAsync<ServerException>(() => GiveAsync(everyone, "Viewer"))).Message);

        var role = await _owner.SaveRoleAsync(new("", "Mine", [Permission.Deploy]));
        // The server names it, whatever the app says.
        var entry = await _owner.SaveAccessAsync(new(Ann, "Someone else", false, role.Id));
        Assert.Equal(new SecurityIdentifier(Ann).Translate(typeof(NTAccount)).Value, entry.Name);
        Assert.Contains("has this role", (await Assert.ThrowsAsync<ServerException>(() => _owner.RemoveRoleAsync(role.Id))).Message);
        await _owner.RemoveAccessAsync(Ann);
        await _owner.RemoveRoleAsync(role.Id);
        Assert.Equal(["Admin", "Operator", "Viewer"], (await _owner.GetAccessAsync()).Roles.Select(r => r.Id));
    }

    [Fact]
    public async Task FindsPeopleAndGroups()
    {
        Assert.Equal([FakeDirectory.HelpDesk], await _owner.FindAccountsAsync("help"));
        var me = WindowsIdentity.GetCurrent();
        _directory.IsDown = true; // A full account name works even so.
        Assert.Equal((me.User!.Value, me.Name), (await _owner.FindAccountsAsync(me.Name))[0] is var found ? (found.Sid, found.Account) : default);
        await Assert.ThrowsAsync<ServerException>(() => _owner.FindAccountsAsync("no such person"));
    }

    [Fact]
    public async Task LetsNewPeopleConnectWithoutARestart()
    {
        Assert.DoesNotContain(HelpDesk, ReadPipe());
        await GiveAsync(HelpDesk, "Viewer");
        Assert.Contains(HelpDesk, ReadPipe());
        // Every connection makes the server open the pipe again, which mustn't bring the old list back.
        for (var i = 0; i < 5; i++) await ConnectAsync(Owner);
        Assert.Contains(HelpDesk, ReadPipe());
        await _owner.RemoveAccessAsync(HelpDesk);
        Assert.DoesNotContain(HelpDesk, ReadPipe());
        Assert.Contains("S-1-5-32-544", ReadPipe());

        string[] ReadPipe()
        {
            using var pipe = new NamedPipeClientStream(".", _pipe, PipeAccessRights.ReadWrite, PipeOptions.None, TokenImpersonationLevel.Anonymous, HandleInheritability.None);
            pipe.Connect(5000);
            return [.. pipe.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>()
                .Where(r => r.AccessControlType == AccessControlType.Allow).Select(r => r.IdentityReference.Value)];
        }
    }
}
