using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace ShellOut.Core;

/// <summary>An installer we can deploy.</summary>
/// <param name="Options">Its silent options, or blank if it doesn't need any.</param>
/// <param name="Sha256">What the file's hash must be, in hexadecimal, or null if none was published.</param>
/// <param name="Architecture">Blank if unknown.</param>
public sealed record AppInstaller(string Url, string? Sha256, string Architecture, bool IsMsi, string Options,
    IReadOnlyList<int> SuccessCodes, string? Language)
{
    public string Description =>
        Architecture switch { "x64" => "64-bit ", "x86" => "32-bit ", "arm64" => "ARM 64-bit ", _ => "" }
        + (IsMsi ? "MSI" : "EXE")
        + (Language is null ? "" : $" ({Language})");
}

/// <summary>A version of an app, and the ways to install it for everyone on a PC.</summary>
public sealed record AppRelease(string Id, string Version, IReadOnlyList<AppInstaller> Installers)
{
    /// <summary>
    /// The installer most like the package's current one: same type first, then 32 or 64-bit.
    /// New packages prefer an MSI, because it installs silently and we can tell which version a PC has.
    /// </summary>
    public AppInstaller? FindClosest(Package package)
    {
        var name = Path.GetFileName(package.InstallerPath).ToLowerInvariant();
        var architecture = Regex.IsMatch(name, "arm64|aarch64") ? "arm64"
            : Regex.IsMatch(name, "x64|win64|amd64|x86_64|64-?bit") ? "x64"
            : Regex.IsMatch(name, "x86|win32|ia32|32-?bit") ? "x86"
            : "x64";
        var preferMsi = package.InstallerPath == "" || InstallerType.IsMsi(package.InstallerPath);
        return Installers
            .OrderByDescending(i => i.IsMsi == preferMsi)
            .ThenByDescending(i => i.Architecture == architecture)
            .ThenByDescending(i => i.Architecture is "x64" or "neutral")
            .ThenByDescending(i => i.Language is null || i.Language.StartsWith("en"))
            .FirstOrDefault();
    }

    /// <summary>The options to use when switching a package to this installer.</summary>
    public static string GetOptions(Package package, AppInstaller installer) =>
        // Keep the user's own options, unless they were for the other kind of installer.
        package.Arguments != "" && installer.IsMsi == InstallerType.IsMsi(package.InstallerPath)
            ? package.Arguments
            : installer.Options;

    /// <summary>Checks that look for the package's current version, so need to look for the new one instead.</summary>
    public static bool FollowsVersion(Check check, Package package) =>
        check.Phase != CheckPhase.Before
        && check.Test is CheckTest.EqualTo or CheckTest.VersionAtLeast
        && VersionNumber.IsValid(package.Version) && VersionNumber.IsValid(check.Expected)
        && VersionNumber.Compare(check.Expected, package.Version) == 0;

    /// <summary>Switches a package to an installer from this release.</summary>
    public Package ApplyTo(Package package, AppInstaller installer, string path, string options) => package with
    {
        InstallerPath = path,
        Version = Version,
        Arguments = options,
        SuccessCodes = [.. package.SuccessCodes.Union(installer.SuccessCodes).Except(DeployResult.UsualSuccessCodes)],
        Checks = [.. package.Checks.Select(c => FollowsVersion(c, package) ? c with { Expected = Version } : c)]
    };

    internal static AppRelease FromManifest(string id, string yaml)
    {
        var manifest = Yaml.Deserialize<Manifest>(yaml);
        var installers = new List<AppInstaller>();
        foreach (var item in manifest.Installers)
        {
            // Settings on the manifest apply to every installer that doesn't have its own.
            var type = (item.InstallerType ?? manifest.InstallerType ?? "").ToLowerInvariant();
            var scope = item.Scope ?? manifest.Scope;
            var switches = item.InstallerSwitches ?? manifest.InstallerSwitches ?? new();
            var architecture = (item.Architecture ?? "").ToLowerInvariant();
            // Leave out types we can't deploy, such as MSIX and ZIP, and installers for a single user.
            if (type is not ("msi" or "wix" or "exe" or "nullsoft" or "inno" or "burn")
                || string.Equals(scope, "user", StringComparison.OrdinalIgnoreCase)
                || architecture is not ("x64" or "x86" or "arm64" or "neutral")
                || !Uri.TryCreate(item.InstallerUrl, UriKind.Absolute, out var url)
                || url.Scheme is not ("https" or "http")
                || !Regex.IsMatch(item.InstallerSha256 ?? "", "^[0-9A-Fa-f]{64}$"))
                continue;

            var isMsi = type is "msi" or "wix";
            var silent = isMsi ? "" : switches.Silent ?? switches.SilentWithProgress ?? type switch
            {
                "nullsoft" => "/S",
                "inno" => "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                "burn" => "/quiet /norestart",
                _ => ""
            };
            installers.Add(new(url.AbsoluteUri, item.InstallerSha256!, architecture, isMsi,
                $"{silent} {switches.Custom}".Trim(),
                // Windows treats exit codes as signed, but manifests may not.
                [.. (item.InstallerSuccessCodes ?? manifest.InstallerSuccessCodes ?? []).Select(c => unchecked((int)c))],
                item.InstallerLocale));
        }
        return new(id, manifest.PackageVersion ?? "", installers);
    }

    /// <returns>The address and hash of the manifest for this version.</returns>
    internal static (string Path, string Sha256) FindManifest(string yaml, string version)
    {
        var versions = Yaml.Deserialize<VersionList>(yaml).Versions;
        var match = versions.FirstOrDefault(v => v.Version == version) ?? versions.FirstOrDefault();
        return match is { Path: { } path, Sha256: { } hash }
            ? (path, hash)
            : throw new InvalidDataException("It has no versions.");
    }

    private static readonly IDeserializer Yaml = new DeserializerBuilder().IgnoreUnmatchedProperties().Build();

    private class InstallerSettings
    {
        public string? InstallerType { get; set; }
        public string? Scope { get; set; }
        public string? InstallerLocale { get; set; }
        public Switches? InstallerSwitches { get; set; }
        public List<long>? InstallerSuccessCodes { get; set; }
    }

    private sealed class Manifest : InstallerSettings
    {
        public string? PackageVersion { get; set; }
        public List<InstallerItem> Installers { get; set; } = [];
    }

    private sealed class InstallerItem : InstallerSettings
    {
        public string? Architecture { get; set; }
        public string? InstallerUrl { get; set; }
        public string? InstallerSha256 { get; set; }
    }

    private sealed class Switches
    {
        public string? Silent { get; set; }
        public string? SilentWithProgress { get; set; }
        public string? Custom { get; set; }
    }

    private sealed class VersionList
    {
        [YamlMember(Alias = "vD")] public List<VersionItem> Versions { get; set; } = [];
    }

    private sealed class VersionItem
    {
        [YamlMember(Alias = "v")] public string? Version { get; set; }
        [YamlMember(Alias = "rP")] public string? Path { get; set; }
        [YamlMember(Alias = "s256H")] public string? Sha256 { get; set; }
    }
}

/// <summary>
/// Gets installers from winget, checking each file against the hash published for it,
/// or from an app's own web page.
/// </summary>
public sealed class InstallerDownloader(WingetCatalog catalog, HttpMessageHandler? handler = null)
{
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);
    private readonly HttpClient _http = WingetCatalog.CreateClient(handler);

    /// <summary>
    /// Kept in the user's own profile because installers run as SYSTEM on other PCs,
    /// so other users of this PC must not be able to replace them.
    /// </summary>
    public static string DefaultFolder => Path.Combine(Path.GetDirectoryName(Store.DefaultPath)!, "Packages");

    public WebChecker Web { get; } = new(handler);

    /// <summary>Uses whichever source the package is set up to check.</summary>
    /// <exception cref="CatalogException"/>
    public async Task<AppRelease> GetLatestAsync(Package package, CancellationToken cancel = default)
    {
        if (package.Web is null) return await GetLatestAsync(package.WingetId, cancel);
        var result = await Web.CheckAsync(package.Web, cancel);
        var path = new Uri(result.DownloadUrl).AbsolutePath;
        // Some download addresses don't say what kind of file they are.
        var isMsi = InstallerType.IsMsi(InstallerType.IsSupported(path) ? path : package.InstallerPath);
        return new($"{package.Name} ({package.Id})", result.Version,
            [new(result.DownloadUrl, null, "", isMsi, "", [], null)]);
    }

    /// <exception cref="CatalogException"/>
    public async Task<AppRelease> GetLatestAsync(string id, CancellationToken cancel = default)
    {
        try
        {
            var package = catalog.Find(id) ?? throw new InvalidDataException("It isn't in the catalog.");
            // Each file is verified by the one before it: catalog, version list, manifest, then installer.
            var hash = Convert.ToHexString(catalog.GetHash(package.Id));
            var versions = Decompress(await GetVerifiedAsync(
                $"packages/{package.Id}/{hash[..8].ToLowerInvariant()}/versionData.mszyml", hash, cancel));
            var (path, manifestHash) = AppRelease.FindManifest(versions, package.LatestVersion);
            var manifest = Encoding.UTF8.GetString(await GetVerifiedAsync(path, manifestHash, cancel));
            var release = AppRelease.FromManifest(package.Id, manifest);
            return release.Installers.Count > 0
                ? release
                : throw new InvalidDataException("It has no MSI or EXE that installs for all users.");
        }
        catch (Exception ex) when (IsExpected(ex, cancel) || ex is YamlException)
        {
            throw new CatalogException($"Couldn't get {id} from winget: {WingetCatalog.Describe(ex)}", ex);
        }
    }

    /// <returns>The path of the verified installer.</returns>
    /// <exception cref="CatalogException">Nothing was saved.</exception>
    public async Task<string> DownloadAsync(AppRelease release, AppInstaller installer, string folder,
        IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        var target = Path.Combine(folder, MakeSafe(release.Id), MakeSafe(release.Version), GetFileName(release, installer));
        var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            stall.CancelAfter(StallTimeout);
            using var response = await _http.GetAsync(installer.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            response.EnsureSuccessStatusCode();

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = await response.Content.ReadAsStreamAsync(stall.Token))
            await using (var output = File.Create(temporary))
            {
                var buffer = new byte[256 * 1024];
                long received = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, stall.Token)) > 0)
                {
                    stall.CancelAfter(StallTimeout);
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), stall.Token);
                    received += read;
                    if (response.Content.Headers.ContentLength is > 0 and var total)
                        progress?.Report((double)received / total);
                }
            }

            // Without a hash, at least make sure we weren't given, say, a sign-in page.
            if (installer.Sha256 is null && !InstallerType.LooksLike(temporary, installer.IsMsi))
                throw new InvalidDataException($"The link didn't lead to an {(installer.IsMsi ? "MSI" : "EXE")} file.");
            if (installer.Sha256 is not null && !Convert.ToHexString(hash.GetHashAndReset())
                    .Equals(installer.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "The file doesn't match the hash winget published, so it was deleted. The publisher may have " +
                    "released a newer version that winget doesn't have yet. Try again later.");
            File.Move(temporary, target, overwrite: true);
            return target;
        }
        catch (Exception ex) when (IsExpected(ex, cancel))
        {
            var reason = ex is OperationCanceledException ? "The server stopped responding." : WingetCatalog.Describe(ex);
            throw new CatalogException($"Couldn't download the installer: {reason}", ex);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool IsExpected(Exception ex, CancellationToken cancel) =>
        ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException
        || (ex is OperationCanceledException && !cancel.IsCancellationRequested);

    private async Task<byte[]> GetVerifiedAsync(string path, string sha256, CancellationToken cancel)
    {
        var bytes = await _http.GetByteArrayAsync(WingetCatalog.BaseAddress + path, cancel);
        return Convert.ToHexString(SHA256.HashData(bytes)).Equals(sha256, StringComparison.OrdinalIgnoreCase)
            ? bytes
            : throw new InvalidDataException("Its details don't match the catalog. Check for updates, then try again.");
    }

    private static string GetFileName(AppRelease release, AppInstaller installer)
    {
        var extension = installer.IsMsi ? ".msi" : ".exe";
        var name = MakeSafe(Uri.UnescapeDataString(new Uri(installer.Url).Segments[^1]));
        // Some links don't end in a file name.
        return name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            ? name
            : $"{MakeSafe(release.Id)}-{installer.Architecture}{extension}";
    }

    /// <summary>Makes text from the internet safe to use as one file or folder name.</summary>
    private static string MakeSafe(string name)
    {
        var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim(' ', '.');
        if (safe.Length > 100) safe = safe[^100..].TrimStart(' ', '.');
        return safe == "" ? "_" : safe;
    }

    /// <summary>Winget compresses version lists with Windows' own MSZIP format.</summary>
    private static string Decompress(byte[] data)
    {
        const int mszip = 2, maxSize = 64 * 1024 * 1024;
        if (!CreateDecompressor(mszip, 0, out var decompressor)) throw new InvalidDataException("Couldn't decompress it.");
        try
        {
            Decompress(decompressor, data, data.Length, null, 0, out var size);
            if (size is <= 0 or > maxSize) throw new InvalidDataException("Its version list isn't valid.");
            var output = new byte[size];
            return Decompress(decompressor, data, data.Length, output, size, out size)
                ? Encoding.UTF8.GetString(output, 0, (int)size)
                : throw new InvalidDataException("Its version list isn't valid.");
        }
        finally
        {
            CloseDecompressor(decompressor);
        }
    }

    [DllImport("cabinet", SetLastError = true)]
    private static extern bool CreateDecompressor(int algorithm, nint allocator, out nint decompressor);

    [DllImport("cabinet", SetLastError = true)]
    private static extern bool Decompress(nint decompressor, byte[] data, nint dataSize, byte[]? output, nint outputSize,
        out nint resultSize);

    [DllImport("cabinet")]
    private static extern bool CloseDecompressor(nint decompressor);
}
