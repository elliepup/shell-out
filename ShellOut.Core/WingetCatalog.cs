using System.IO.Compression;
using Microsoft.Data.Sqlite;

namespace ShellOut.Core;

public sealed record WingetPackage(string Id, string Name, string LatestVersion);

/// <summary>The catalog couldn't be downloaded or read.</summary>
public sealed class CatalogException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// A local copy of the public winget catalog, which lists the latest version of each app.
/// It's one small download, so it covers every package without needing winget installed.
/// </summary>
public sealed class WingetCatalog(string path, HttpMessageHandler? handler = null)
{
    internal const string BaseAddress = "https://cdn.winget.microsoft.com/cache/";
    private const long MaxSize = 200 * 1024 * 1024;

    private readonly Lock _lock = new();
    private readonly HttpClient _http = CreateClient(handler);

    internal static HttpClient CreateClient(HttpMessageHandler? handler) => new(handler ?? new HttpClientHandler
    {
        // Some networks need the user's Windows sign-in to get through their proxy.
        DefaultProxyCredentials = System.Net.CredentialCache.DefaultCredentials
    })
    {
        Timeout = TimeSpan.FromMinutes(2),
        MaxResponseContentBufferSize = MaxSize
    };

    /// <summary>Explains certificate problems, which .NET otherwise hides in an inner error.</summary>
    internal static string Describe(Exception ex) => ex.InnerException is System.Security.Authentication.AuthenticationException
        ? "Windows doesn't trust the server's security certificate. A web filter on your network may be blocking the site."
        : ex.Message;

    public static string DefaultPath => Path.Combine(Path.GetDirectoryName(Store.DefaultPath)!, "winget.db");

    /// <summary>When the catalog was last downloaded, or null if it never was.</summary>
    public DateTime? DownloadedAt => File.Exists(path) ? File.GetLastWriteTime(path) : null;

    /// <exception cref="CatalogException">The previous copy, if any, is kept.</exception>
    public async Task DownloadAsync(CancellationToken cancel = default)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            // The download is a zip file with a SQLite database inside.
            using var zip = new ZipArchive(new MemoryStream(await _http.GetByteArrayAsync(BaseAddress + "source2.msix", cancel)));
            var entry = zip.GetEntry("Public/index.db") ?? throw new InvalidDataException("The catalog's format has changed.");
            if (entry.Length > MaxSize) throw new InvalidDataException("The catalog is unexpectedly large.");
            await using (var source = entry.Open())
            await using (var target = File.Create(temporary))
                await source.CopyToAsync(target, cancel);

            // Make sure it's usable before replacing the copy we have.
            Query(temporary, "SELECT id, name, latest_version, hash FROM packages LIMIT 1", r => r.GetString(0));
            lock (_lock) File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException
                                       or UnauthorizedAccessException or SqliteException
                                   || (ex is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            throw new CatalogException($"Couldn't download the winget catalog: {Describe(ex)}", ex);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public WingetPackage? Find(string id) =>
        Read("SELECT id, name, latest_version FROM packages WHERE id = $id COLLATE NOCASE", ("$id", id)).FirstOrDefault();

    /// <summary>The hash of the app's version list, which leads to its installers.</summary>
    internal byte[] GetHash(string id) =>
        Read("SELECT hash FROM packages WHERE id = $id", r => (byte[])r[0], ("$id", id)).Single();

    /// <summary>Matches an MSI by its built-in codes. Returns null unless exactly one app matches.</summary>
    public WingetPackage? FindByMsi(MsiInfo msi)
    {
        // The product code identifies one release. The upgrade code can be shared with, say, a beta version.
        return FindByCode("productcodes2", "productcode", msi.ProductCode)
            ?? FindByCode("upgradecodes2", "upgradecode", msi.UpgradeCode ?? "");

        WingetPackage? FindByCode(string table, string column, string code)
        {
            var matches = Read($"""
                SELECT id, name, latest_version FROM packages
                WHERE rowid IN (SELECT package FROM {table} WHERE {column} = $code COLLATE NOCASE)
                """, ("$code", code));
            return matches.Count == 1 ? matches[0] : null;
        }
    }

    /// <summary>Finds apps whose name or ID contains every word, best matches first.
    /// Shorter IDs come first because variants, such as other languages, add to the main app's ID.</summary>
    public List<WingetPackage> Search(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(8).ToArray();
        if (words.Length == 0) return [];
        var conditions = words.Select((_, i) => $"instr(lower(name || ' ' || id || ' ' || ifnull(moniker, '')), $w{i}) > 0");
        (string, object)[] parameters =
            [("$text", text.Trim().ToLowerInvariant()), .. words.Select((w, i) => ($"$w{i}", (object)w.ToLowerInvariant()))];
        return Read($"""
            SELECT id, name, latest_version FROM packages WHERE {string.Join(" AND ", conditions)}
            ORDER BY CASE WHEN $text IN (lower(name), lower(id), lower(moniker)) THEN 0
                          WHEN instr(lower(name), $text) = 1 THEN 1 ELSE 2 END, length(id), id
            LIMIT 100
            """, parameters);
    }

    private List<WingetPackage> Read(string sql, params (string, object)[] parameters) =>
        Read(sql, r => new WingetPackage(r.GetString(0), r.GetString(1), r.GetString(2)), parameters);

    private List<T> Read<T>(string sql, Func<SqliteDataReader, T> read, params (string, object)[] parameters)
    {
        try
        {
            lock (_lock) return File.Exists(path) ? Query(path, sql, read, parameters) : [];
        }
        catch (SqliteException ex)
        {
            throw new CatalogException($"Couldn't read the winget catalog: {ex.Message}", ex);
        }
    }

    private static List<T> Query<T>(string path, string sql, Func<SqliteDataReader, T> read,
        params (string, object)[] parameters)
    {
        // Without pooling, the file is released right away so it can be replaced.
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        using var reader = command.ExecuteReader();
        var results = new List<T>();
        while (reader.Read()) results.Add(read(reader));
        return results;
    }
}
