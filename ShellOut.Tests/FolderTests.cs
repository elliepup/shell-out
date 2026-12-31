using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using ShellOut.Core;
using ShellOut.Server;
using Xunit;

namespace ShellOut.Tests;

/// <summary>Copying folders to the server and on to PCs.</summary>
public sealed class FolderTests : IAsyncLifetime
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("shellout-folder-");
    private readonly string _pipe = $"ShellOut-test-{Guid.NewGuid():N}";
    private readonly ServerClient _client;
    private readonly DataFolder _data;
    private WebApplication _server = null!;

    public FolderTests()
    {
        _client = new("", _pipe);
        _data = new(Path.Combine(_folder.FullName, "server"));
    }

    public async Task InitializeAsync()
    {
        _server = ServerHost.Build(_data, _pipe, [], web: new NoWeb(), directory: new FakeDirectory());
        await _server.StartAsync();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _server.StopAsync();
        await _server.DisposeAsync();
        SqliteConnection.ClearAllPools();
        _folder.Delete(recursive: true);
    }

    private sealed class NoWeb : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private string MakeSource()
    {
        var source = Path.Combine(_folder.FullName, "Office files");
        Directory.CreateDirectory(Path.Combine(source, "x64", "deep"));
        File.WriteAllText(Path.Combine(source, "setup.exe"), "setup");
        File.WriteAllText(Path.Combine(source, "x64", "deep", "Zoë & 100% #1.txt"), "data");
        File.WriteAllText(Path.Combine(source, "empty.txt"), "");
        File.WriteAllText(Path.Combine(source, "hidden.ini"), "hidden");
        File.SetAttributes(Path.Combine(source, "hidden.ini"), FileAttributes.Hidden | FileAttributes.System);
        return source;
    }

    private static string[] Read(string folder) => [.. Directory.GetFiles(folder, "*", Deployer.AllFiles)
        .Select(f => $"{Path.GetRelativePath(folder, f)}={File.ReadAllText(f)}").Order(StringComparer.Ordinal)];

    [Fact]
    public async Task KeepsItsOwnCopyOfAFolder()
    {
        var source = MakeSource();
        var expected = Read(source);
        Assert.Equal(4, expected.Length);
        var fractions = new List<double>();
        var folder = await _client.UploadFolderAsync(source, new Collect(fractions), default);
        Assert.Equal(("Office files", 4, 15L), (folder.Name, folder.Files, folder.Size));
        Assert.Equal(1, fractions[^1]);
        Assert.Equal(expected, Read(_data.GetFolder(folder.Id)));

        var step = new SequenceStep { Kind = StepKind.Copy, FolderId = folder.Id, FolderName = folder.Name, FolderFiles = folder.Files, FolderSize = folder.Size };
        await _client.SaveSequenceAsync(new(0, "Office", [step, new() { Script = @".\setup.exe", StartIn = @"C:\Tools" }]));
        var saved = Assert.Single(await _client.GetSequencesAsync());
        Assert.Equal(step, saved.Steps[0]);
        var change = (await _client.GetChangesAsync()).Items[0].Description;
        Assert.Contains("Copy Office files\n4 files, 1 KB, to a temporary folder", change);
        Assert.Contains(@"Starts in C:\Tools", change);

        await Assert.ThrowsAsync<ServerException>(() => _client.SaveSequenceAsync(new(0, "Bad", [step with { FolderId = new('0', 32) }])));
        await Assert.ThrowsAsync<ServerException>(() => _client.SaveSequenceAsync(new(0, "Bad", [step with { FolderId = "..\\Packages" }])));

        // Moving to another server takes it along.
        SqliteConnection.ClearAllPools();
        var other = new DataFolder(Path.Combine(_folder.FullName, "other"));
        other.ImportFrom(_data);
        Assert.Equal(expected, Read(other.GetFolder(folder.Id)));
    }

    [Fact]
    public async Task RejectsBadFolders()
    {
        var empty = _folder.CreateSubdirectory("empty").FullName;
        Assert.Contains("empty", (await Assert.ThrowsAsync<ServerException>(() => _client.UploadFolderAsync(empty, null, default))).Message);
        await Assert.ThrowsAsync<ServerException>(() => _client.UploadFolderAsync(Path.Combine(empty, "none"), null, default));

        var folders = new SavedFolders(_data);
        var id = folders.Create();
        foreach (var bad in new[] { @"..\x.txt", @"a\..\..\x.txt", @"C:\x.txt", @"\x.txt", "a/x.txt", "x.txt:stream", "x.txt.", @"a\ \x", "nul", "COM1.txt", "" })
            await Assert.ThrowsAsync<ServerException>(() => folders.AddFileAsync(id, bad, new MemoryStream([1]), default));
        await Assert.ThrowsAsync<ServerException>(() => folders.AddFileAsync("..", "x.txt", new MemoryStream([1]), default));
        Assert.Throws<ServerException>(() => folders.Finish(id, "x")); // Nothing in it.
        await folders.AddFileAsync(id, "x.txt", new MemoryStream([1]), default);
        folders.Finish(id, "x");
        // It can't change anymore.
        await Assert.ThrowsAsync<ServerException>(() => folders.AddFileAsync(id, "y.txt", new MemoryStream([1]), default));
        Assert.Throws<ServerException>(() => folders.Discard(id));
        Assert.True(folders.Has(id));
    }

    [Fact]
    public async Task CancellingAnUploadLeavesNothing()
    {
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _client.UploadFolderAsync(MakeSource(), new Act(cancel.Cancel), cancel.Token));
        Assert.Empty(Directory.GetDirectories(_data.Folders));
    }

    [Fact]
    public async Task CopiesOverWhatIsThere()
    {
        var source = MakeSource();
        var target = _folder.CreateSubdirectory("target").FullName;
        File.WriteAllText(Path.Combine(target, "mine.txt"), "mine");
        File.WriteAllText(Path.Combine(target, "setup.exe"), "an older and longer one");
        File.SetAttributes(Path.Combine(target, "setup.exe"), FileAttributes.ReadOnly);
        await Deployer.CopyFilesAsync(source, target, new Collect([]), default);
        Assert.Equal(Read(source).Append("mine.txt=mine").Order(StringComparer.Ordinal), Read(target));
    }

    [Fact]
    public async Task DoesNotFollowLinks()
    {
        var (outside, target) = (_folder.CreateSubdirectory("outside").FullName, _folder.CreateSubdirectory("target").FullName);
        // Unlike other links, anyone can make these.
        using var make = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(target, "x64")}\" \"{outside}\"")
            { CreateNoWindow = true, UseShellExecute = false })!;
        await make.WaitForExitAsync();
        Assert.Equal(0, make.ExitCode);
        await Assert.ThrowsAsync<IOException>(() => Deployer.CopyFilesAsync(MakeSource(), target, new Collect([]), default));
        Assert.Throws<IOException>(() => Deployer.CreateDestination(target, @"x64\more"));
        Assert.Empty(Directory.GetFileSystemEntries(outside));
        Directory.Delete(Path.Combine(target, "x64"));
    }

    [Fact]
    public void OnlyAdministratorsCanChangeFoldersItMakes()
    {
        var existing = _folder.CreateSubdirectory("Tools");
        var before = existing.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        Deployer.CreateDestination(_folder.FullName, @"Tools\App");
        Assert.Equal(before, existing.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        var rules = new DirectoryInfo(Path.Combine(existing.FullName, "App")).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().ToDictionary(r => r.IdentityReference.Value, r => r.FileSystemRights & ~FileSystemRights.Synchronize);
        Assert.Equal(FileSystemRights.ReadAndExecute, rules["S-1-5-32-545"]);
        Assert.Equal(["S-1-5-18", "S-1-5-32-544"], rules.Where(r => r.Value != FileSystemRights.ReadAndExecute).Select(r => r.Key).Order());
        // So the test can delete it.
        var security = new DirectorySecurity();
        security.AddAccessRule(new(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
        new DirectoryInfo(Path.Combine(existing.FullName, "App")).SetAccessControl(security);
    }

    private sealed class Collect(List<double> values) : IProgress<double>
    {
        public void Report(double value) => values.Add(value);
    }

    private sealed class Act(Action action) : IProgress<double>
    {
        public void Report(double value) => action();
    }
}
