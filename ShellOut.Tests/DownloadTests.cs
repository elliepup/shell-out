using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using ShellOut.Core;
using Xunit;

namespace ShellOut.Tests;

public sealed class DownloadTests : IDisposable
{
    private const string Base = "https://cdn.winget.microsoft.com/cache/";
    private static readonly byte[] Installer = "pretend installer"u8.ToArray();
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("shellout-test-");
    private readonly Dictionary<string, byte[]> _files = [];

    private static readonly string Manifest = $"""
        PackageVersion: 3.0.24
        InstallerSwitches:
          Silent: /quietly
          Custom: /extra
        InstallerSuccessCodes: [5, 4294967295]
        Installers:
        - Architecture: x86
          InstallerType: nullsoft
          InstallerUrl: https://example.com/app-x86.exe
          InstallerSha256: {Hash(Installer)}
        - Architecture: x64
          InstallerType: wix
          InstallerUrl: https://example.com/files/app%20x64.msi?a=b
          InstallerSha256: {Hash(Installer)}
        - Architecture: x64
          InstallerType: inno
          InstallerSwitches: {"{"}{"}"}
          InstallerUrl: https://example.com/download
          InstallerSha256: {Hash(Installer)}
        - Architecture: x64
          InstallerType: exe
          Scope: user
          InstallerUrl: https://example.com/user.exe
          InstallerSha256: {Hash(Installer)}
        - Architecture: x64
          InstallerType: msix
          InstallerUrl: https://example.com/app.msix
          InstallerSha256: {Hash(Installer)}
        """;

    public void Dispose() => _folder.Delete(recursive: true);

    [Fact]
    public void ReadsOnlyInstallersWeCanDeploy()
    {
        var release = AppRelease.FromManifest("App", Manifest);
        Assert.Equal("3.0.24", release.Version);
        Assert.Equal(["32-bit EXE", "64-bit MSI", "64-bit EXE"], release.Installers.Select(i => i.Description));
        Assert.Equal(["/quietly /extra", "/extra", "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART"],
            release.Installers.Select(i => i.Options));
        Assert.Equal([5, -1], release.Installers[0].SuccessCodes);
    }

    [Theory]
    [InlineData(@"\\files\vlc-win64.msi", "64-bit MSI")]
    [InlineData(@"C:\vlc-win32.exe", "32-bit EXE")]
    [InlineData(@"C:\setup.exe", "64-bit EXE")]
    [InlineData("", "64-bit MSI")] // A new package.
    [InlineData(@"C:\app-x86.msi", "64-bit MSI")] // The same type matters more.
    public void PicksTheClosestInstaller(string current, string expected) =>
        Assert.Equal(expected, AppRelease.FromManifest("App", Manifest)
            .FindClosest(new(1, "App", current, ""))?.Description);

    [Fact]
    public void UpdatesThePackage()
    {
        var release = AppRelease.FromManifest("App", Manifest);
        Check Version(CheckPhase phase, string version) =>
            new() { Path = @"C:\a.exe", Phase = phase, Test = CheckTest.VersionAtLeast, Expected = version };
        var package = new Package(7, "App", @"C:\old.exe", "/mine")
        {
            Version = "3.0.23",
            WingetId = "App",
            SuccessCodes = [9],
            Checks = [Version(CheckPhase.After, "3.0.23.0"), Version(CheckPhase.Installed, "3.0.23"),
                Version(CheckPhase.Before, "3.0.23"), Version(CheckPhase.After, "2")]
        };

        Assert.Equal("/mine", AppRelease.GetOptions(package, release.Installers[0]));
        Assert.Equal("/extra", AppRelease.GetOptions(package, release.Installers[1])); // Was an EXE, now an MSI.

        var updated = release.ApplyTo(package, release.Installers[0], @"C:\new.exe", "/mine");
        Assert.Equal((7, "App", @"C:\new.exe", "/mine", "3.0.24"),
            (updated.Id, updated.Name, updated.InstallerPath, updated.Arguments, updated.Version));
        Assert.Equal([9, 5, -1], updated.SuccessCodes);
        Assert.Equal(["3.0.24", "3.0.24", "3.0.23", "2"], updated.Checks.Select(c => c.Expected));
    }

    [Fact]
    public async Task DownloadsAVerifiedInstaller()
    {
        var downloader = CreateDownloader();
        var release = await downloader.GetLatestAsync("app.id");
        var path = await downloader.DownloadAsync(release, release.Installers[1], _folder.FullName);
        Assert.Equal(Path.Combine(_folder.FullName, "App.Id", "3.0.24", "app x64.msi"), path);
        Assert.Equal(Installer, File.ReadAllBytes(path));

        var unnamed = await downloader.DownloadAsync(release, release.Installers[2], _folder.FullName);
        Assert.Equal("App.Id-x64.exe", Path.GetFileName(unnamed));
    }

    [Fact]
    public async Task RejectsAnInstallerThatWasChanged()
    {
        var downloader = CreateDownloader();
        var release = await downloader.GetLatestAsync("App.Id");
        _files["https://example.com/app-x86.exe"] = "something else"u8.ToArray();
        await Assert.ThrowsAsync<CatalogException>(() =>
            downloader.DownloadAsync(release, release.Installers[0], _folder.FullName));
        Assert.Empty(Directory.GetFiles(Path.Combine(_folder.FullName, "App.Id"), "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("manifest")]
    [InlineData("versionData")]
    public async Task RejectsDetailsThatWereChanged(string file)
    {
        var downloader = CreateDownloader();
        var url = _files.Keys.Single(k => k.Contains(file));
        _files[url] = [.. _files[url], (byte)'\n'];
        await Assert.ThrowsAsync<CatalogException>(() => downloader.GetLatestAsync("App.Id"));
    }

    [Theory]
    [InlineData("https://example.com/..%5C..%5Cevil.msi")]
    [InlineData("https://example.com/..%2F..%2Fevil.msi")]
    public async Task StaysInsideItsFolder(string url)
    {
        _files[url] = Installer;
        var installer = new AppInstaller(url, Hash(Installer), "x64", true, "", [], null);
        var path = await CreateDownloader().DownloadAsync(new("..", @"..\..", [installer]), installer, _folder.FullName);
        Assert.StartsWith(_folder.FullName + @"\", Path.GetFullPath(path));
    }

    [Fact]
    public async Task DownloadsFromAWebPage()
    {
        _files["https://example.com/app"] = """Version 4.0 <a href="/get/app.exe">Download</a>"""u8.ToArray();
        _files["https://example.com/get/app.exe"] = "MZ pretend"u8.ToArray();
        var package = new Package(7, "App", @"C:\old.exe", "/S") { Web = new("https://example.com/app", "Version", "app.exe") };
        var downloader = CreateDownloader();
        var release = await downloader.GetLatestAsync(package);
        var path = await downloader.DownloadAsync(release, release.Installers[0], _folder.FullName);
        Assert.Equal(Path.Combine(_folder.FullName, "App (7)", "4.0", "app.exe"), path);

        // A web page instead of an installer.
        _files["https://example.com/get/app.exe"] = "<html>Sign in</html>"u8.ToArray();
        await Assert.ThrowsAsync<CatalogException>(() =>
            downloader.DownloadAsync(release, release.Installers[0], _folder.FullName));
        Assert.Equal("MZ pretend"u8.ToArray(), File.ReadAllBytes(path)); // The good copy is still there.
    }

    [Fact]
    public void ExplainsCertificateProblems() => Assert.Contains("certificate", WingetCatalog.Describe(
        new HttpRequestException("See inner exception.", new System.Security.Authentication.AuthenticationException())));

    [Theory]
    [InlineData("")] // A new package.
    [InlineData(@"C:\no\such.exe")]
    [InlineData(@"C:\no\such.msi")]
    public void HandlesMissingInstallers(string path)
    {
        Assert.Null(InstallerType.ReadVersion(path));
        Assert.Null(InstallerType.Detect(path));
        Assert.Null(InstallerSignature.GetSigner(path));
    }

    [Fact]
    public void ReadsSignatures()
    {
        Assert.Null(InstallerSignature.GetSigner(typeof(DownloadTests).Assembly.Location));
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        Assert.NotNull(InstallerSignature.GetSigner(dotnet));
    }

    private InstallerDownloader CreateDownloader()
    {
        var manifest = Encoding.UTF8.GetBytes(Manifest);
        var versions = Compress(Encoding.UTF8.GetBytes(
            $"sV: 1.0\nvD:\n- v: 3.0.24\n  rP: manifests/a/App/3.0.24/1234\n  s256H: {Hash(manifest)}\n"));
        _files[Base + "manifests/a/App/3.0.24/1234"] = manifest;
        _files[$"{Base}packages/App.Id/{Hash(versions)[..8].ToLowerInvariant()}/versionData.mszyml"] = versions;
        foreach (var installer in AppRelease.FromManifest("App.Id", Manifest).Installers)
            _files[installer.Url] = Installer;

        var path = Path.Combine(_folder.FullName, "winget.db");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE packages (id TEXT, name TEXT, latest_version TEXT, hash BLOB);
                INSERT INTO packages VALUES ('App.Id', 'App', '3.0.24', $hash);
                """;
            command.Parameters.AddWithValue("$hash", SHA256.HashData(versions));
            command.ExecuteNonQuery();
        }
        return new(new WingetCatalog(path), new FakeServer(_files));
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private static byte[] Compress(byte[] data)
    {
        Assert.True(CreateCompressor(2, 0, out var compressor));
        var output = new byte[data.Length + 1024];
        Assert.True(Compress(compressor, data, data.Length, output, output.Length, out var size));
        CloseCompressor(compressor);
        return output[..(int)size];
    }

    [DllImport("cabinet")]
    private static extern bool CreateCompressor(int algorithm, nint allocator, out nint compressor);

    [DllImport("cabinet")]
    private static extern bool Compress(nint compressor, byte[] data, nint size, byte[] output, nint outputSize, out nint result);

    [DllImport("cabinet")]
    private static extern bool CloseCompressor(nint compressor);

    private sealed class FakeServer(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(files.TryGetValue(request.RequestUri!.AbsoluteUri, out var content)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content), RequestMessage = request }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
