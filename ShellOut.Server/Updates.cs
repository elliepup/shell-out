using System.Collections.Concurrent;
using ShellOut.Core;

namespace ShellOut.Server;

/// <summary>Checks winget and web pages for new versions, every few hours and on request.</summary>
public sealed class Updates(Store store, WingetCatalog catalog, InstallerDownloader downloader, ILogger<Updates> logger)
    : BackgroundService
{
    private readonly ConcurrentDictionary<long, string> _webErrors = [];
    private long _revision = DateTime.UtcNow.Ticks;
    private int _isChecking;

    /// <summary>Changes whenever a package, its update status, a sequence, or the server's options might have.</summary>
    public long Revision => Interlocked.Read(ref _revision);
    public bool IsChecking => _isChecking != 0;
    public string? Error { get; private set; }

    public PackageState[] GetPackages() => [.. store.GetPackages().Select(package =>
    {
        string? latest = null;
        try
        {
            if (package.WingetId != "") latest = catalog.Find(package.WingetId)?.LatestVersion;
        }
        catch (CatalogException ex)
        {
            Error = ex.Message;
        }
        return new PackageState(package, UpdateStatus.Of(package, latest), _webErrors.GetValueOrDefault(package.Id));
    })];

    /// <summary>Call after saving or deleting a package.</summary>
    public void PackageChanged(long id)
    {
        _webErrors.TryRemove(id, out _); // The page's rule may have been fixed.
        Interlocked.Increment(ref _revision);
    }

    /// <summary>Call after saving a sequence or the server's options, so every app shows them.</summary>
    public void Changed() => Interlocked.Increment(ref _revision);

    /// <summary>Does nothing if a check is already running.</summary>
    public async Task CheckAsync(CancellationToken cancel)
    {
        if (Interlocked.Exchange(ref _isChecking, 1) == 1) return;
        try
        {
            string? error = null;
            var pages = Task.WhenAll(store.GetPackages().Where(p => p.Web is not null).Select(p => CheckPageAsync(p, cancel)));
            try
            {
                await catalog.DownloadAsync(cancel);
            }
            catch (CatalogException ex)
            {
                error = ex.Message;
            }
            await pages;
            Error = error;
        }
        finally
        {
            Interlocked.Increment(ref _revision);
            _isChecking = 0;
        }
    }

    private async Task CheckPageAsync(Package package, CancellationToken cancel)
    {
        try
        {
            store.SetWebVersion(package.Id, (await downloader.Web.CheckAsync(package.Web!, cancel)).Version);
            _webErrors.TryRemove(package.Id, out _);
        }
        catch (CatalogException ex)
        {
            _webErrors[package.Id] = ex.Message;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        do
        {
            try
            {
                var hours = store.GetOptions().UpdateCheckHours;
                if (hours > 0 && (catalog.DownloadedAt is not { } last || DateTime.Now - last >= TimeSpan.FromHours(hours)))
                    await CheckAsync(stopping);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The update check failed"); // Try again next time.
            }
        } while (await timer.WaitForNextTickAsync(stopping));
    }
}
