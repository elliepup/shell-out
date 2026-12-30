using System.IO.Compression;
using System.Net;
using Microsoft.Data.Sqlite;
using ShellOut.Core;
using Xunit;

namespace ShellOut.Tests;

public sealed class UpdateTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("shellout-test-");
    private string CatalogPath => Path.Combine(_folder.FullName, "winget.db");

    public void Dispose() => _folder.Delete(recursive: true);

    [Theory]
    [InlineData("", "3.0.23", "3.0.24", UpdateState.NotLinked)]
    [InlineData("VideoLAN.VLC", "3.0.23", null, UpdateState.NotFound)]
    [InlineData("VideoLAN.VLC", "", "3.0.24", UpdateState.VersionUnknown)]
    [InlineData("VideoLAN.VLC", "3.0.23", "master", UpdateState.VersionUnknown)]
    [InlineData("VideoLAN.VLC", "3.0.23", "3.0.24", UpdateState.Available)]
    [InlineData("VideoLAN.VLC", "3.0.24.0", "3.0.24", UpdateState.UpToDate)]
    [InlineData("VideoLAN.VLC", "3.1", "3.0.24", UpdateState.UpToDate)]
    public void ComparesWithLatest(string id, string version, string? latest, UpdateState expected) =>
        Assert.Equal(expected, UpdateStatus.Of(new(0, "VLC", "a.exe", "") { Version = version, WingetId = id },
            latest).State);

    [Theory]
    [InlineData("", UpdateState.NotFound)]
    [InlineData("3.0.24", UpdateState.Available)]
    [InlineData("3.0.23", UpdateState.UpToDate)]
    public void ComparesWithWebPage(string webVersion, UpdateState expected) =>
        Assert.Equal(expected, UpdateStatus.Of(new(0, "VLC", "a.exe", "")
        {
            Version = "3.0.23", Web = new("https://example.com", "Version", "x64"), WebVersion = webVersion
        }, null).State);

    [Fact]
    public async Task DownloadsAndSearchesTheCatalog()
    {
        var catalog = new WingetCatalog(CatalogPath, new FakeServer(BuildCatalog()));
        Assert.Null(catalog.DownloadedAt);
        Assert.Null(catalog.Find("VideoLAN.VLC"));

        await catalog.DownloadAsync();
        await catalog.DownloadAsync(); // Replaces the first copy.

        Assert.NotNull(catalog.DownloadedAt);
        Assert.Equal(new("VideoLAN.VLC", "VLC media player", "3.0.24"), catalog.Find("videolan.vlc"));
        Assert.Equal(["VideoLAN.VLC", "Other.VlcRemote"], catalog.Search("VLC").Select(p => p.Id));
        Assert.Equal(["VideoLAN.VLC"], catalog.Search("player vlc").Select(p => p.Id));
        Assert.Empty(catalog.Search("100%_'"));
        Assert.Equal("VideoLAN.VLC", catalog.FindByMsi(new("", "", "{NONE}", "{ABC}"))?.Id);
        Assert.Equal("VideoLAN.VLC", catalog.FindByMsi(new("", "", "{VLC}", "{SHARED}"))?.Id);
        Assert.Null(catalog.FindByMsi(new("", "", "{NONE}", "{SHARED}"))); // Matches two apps.
        Assert.Single(_folder.GetFiles());
    }

    [Fact]
    public async Task KeepsTheOldCatalogIfADownloadFails()
    {
        await new WingetCatalog(CatalogPath, new FakeServer(BuildCatalog())).DownloadAsync();
        foreach (var response in new[] { null, "not a zip"u8.ToArray() })
        {
            var catalog = new WingetCatalog(CatalogPath, new FakeServer(response));
            await Assert.ThrowsAsync<CatalogException>(() => catalog.DownloadAsync());
            Assert.NotNull(catalog.Find("VideoLAN.VLC"));
        }
        Assert.Single(_folder.GetFiles());
    }

    private byte[] BuildCatalog(byte[]? vlcHash = null)
    {
        var path = Path.Combine(_folder.FullName, "source.db");
        using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE packages (rowid INTEGER PRIMARY KEY, id TEXT, name TEXT, moniker TEXT, latest_version TEXT, hash BLOB);
                CREATE TABLE productcodes2 (productcode TEXT, package INT64);
                CREATE TABLE upgradecodes2 (upgradecode TEXT, package INT64);
                INSERT INTO packages VALUES (1, 'Other.VlcRemote', 'Remote for VLC', NULL, '1.0', x''),
                    (2, 'VideoLAN.VLC', 'VLC media player', 'vlc', '3.0.24', $hash), (3, '7zip.7zip', '7-Zip', '7zip', '26.07', x'');
                INSERT INTO upgradecodes2 VALUES ('{abc}', 2), ('{shared}', 1), ('{shared}', 2);
                INSERT INTO productcodes2 VALUES ('{vlc}', 2);
                """;
            command.Parameters.AddWithValue("$hash", vlcHash ?? []);
            command.ExecuteNonQuery();
        }
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
            zip.CreateEntryFromFile(path, "Public/index.db");
        File.Delete(path);
        return output.ToArray();
    }

    /// <param name="content">Null for a server error.</param>
    private sealed class FakeServer(byte[]? content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(content is null
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
    }
}
