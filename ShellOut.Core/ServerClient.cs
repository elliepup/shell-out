using System.IO.Pipes;
using System.Net;
using System.Net.Http.Json;
using System.Security.Principal;
using System.Text.Json;

namespace ShellOut.Core;

/// <summary>Talks to a Shell Out server. Every method throws <see cref="ServerException"/> on failure.</summary>
/// <param name="computer">The PC the server is on, or blank for this one.</param>
public sealed class ServerClient(string computer = "", string pipeName = ServerApi.PipeName) : IDisposable
{
    private static readonly TimeSpan UsualTimeout = TimeSpan.FromMinutes(3);

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectCallback = async (_, cancel) =>
        {
            // Windows can take a long time to give up on a PC that's off.
            if (computer != "" && !await Deployer.IsReachableAsync(computer, cancel)) throw new ServerException(
                $"Couldn't reach {computer}. It may be off, the name may be wrong, or its firewall may block file sharing (TCP 445).");
            // Identification lets the server see who we are, but not act as us.
            var pipe = new NamedPipeClientStream(computer == "" ? "." : computer, pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(2000, cancel);
                return pipe;
            }
            catch
            {
                await pipe.DisposeAsync();
                throw;
            }
        }
    })
    {
        BaseAddress = new("http://localhost/api/"),
        Timeout = Timeout.InfiniteTimeSpan // Uploads can be slow, so each request sets its own.
    };

    public string Computer => computer;

    private string Place => computer == "" ? "this PC" : computer;

    /// <param name="runId">The deployment to include, or null for the latest.</param>
    public async Task<ServerState> GetStateAsync(long? runId, CancellationToken cancel = default)
    {
        var state = await SendAsync<ServerState>(HttpMethod.Get, runId is null ? "state" : $"state?run={runId}", null, cancel, TimeSpan.FromSeconds(15));
        return state.ApiVersion == ServerApi.Version
            ? state
            : throw new ServerException("The Shell Out server is a different version from this app. Update whichever is older.");
    }

    public Task<PackageState[]> GetPackagesAsync(CancellationToken cancel = default) =>
        SendAsync<PackageState[]>(HttpMethod.Get, "packages", null, cancel);

    public Task<Package> SavePackageAsync(Package package, CancellationToken cancel = default) =>
        SendAsync<Package>(HttpMethod.Post, "packages", package, cancel);

    public Task DeletePackageAsync(long id) => SendAsync(HttpMethod.Delete, $"packages/{id}");

    public Task<Sequence[]> GetSequencesAsync(CancellationToken cancel = default) =>
        SendAsync<Sequence[]>(HttpMethod.Get, "sequences", null, cancel);

    public Task<Sequence> SaveSequenceAsync(Sequence sequence, CancellationToken cancel = default) =>
        SendAsync<Sequence>(HttpMethod.Post, "sequences", sequence, cancel);

    public Task DeleteSequenceAsync(long id) => SendAsync(HttpMethod.Delete, $"sequences/{id}");

    /// <summary>Lists packages and sequences under another group.</summary>
    public Task SetGroupAsync(GroupRequest request) => SendAsync<JsonElement?>(HttpMethod.Post, "groups", request, default);

    public Task<ActivityPage<HistoryEntry, HistoryResult>> GetHistoryAsync(HistoryQuery? query = null, CancellationToken cancel = default) =>
        SendAsync<ActivityPage<HistoryEntry, HistoryResult>>(HttpMethod.Post, "history", query ?? new(), cancel);

    public Task<ActivityPage<Change, ChangeArea>> GetChangesAsync(ChangeQuery? query = null, CancellationToken cancel = default) =>
        SendAsync<ActivityPage<Change, ChangeArea>>(HttpMethod.Post, "changes", query ?? new(), cancel);

    public Task<ServerOptions> GetOptionsAsync(CancellationToken cancel = default) =>
        SendAsync<ServerOptions>(HttpMethod.Get, "options", null, cancel);

    public Task SaveOptionsAsync(ServerOptions options) =>
        SendAsync<JsonElement?>(HttpMethod.Post, "options", options, default);

    public Task<string> GetLogAsync(string path) =>
        SendAsync<string>(HttpMethod.Get, $"logs?path={Uri.EscapeDataString(path)}", null, default);

    public Task<RunState> StartRunAsync(RunRequest request) => SendAsync<RunState>(HttpMethod.Post, "runs", request, default);

    /// <summary>Tries the failed PCs again with the package as it is now.</summary>
    public Task RetryRunAsync(long id) => SendAsync(HttpMethod.Post, $"runs/{id}/retry");

    public Task CancelRunAsync(long id) => SendAsync(HttpMethod.Post, $"runs/{id}/cancel");

    public Task<ComputerGroup[]> GetComputerGroupsAsync(CancellationToken cancel = default) =>
        SendAsync<ComputerGroup[]>(HttpMethod.Get, "computer-groups", null, cancel);

    public Task<ComputerGroup> SaveComputerGroupAsync(ComputerGroup group) =>
        SendAsync<ComputerGroup>(HttpMethod.Post, "computer-groups", group, default);

    public Task DeleteComputerGroupAsync(long id) => SendAsync(HttpMethod.Delete, $"computer-groups/{id}");

    /// <summary>The PCs in these groups right now, along with any others.</summary>
    public Task<string[]> GetComputersAsync(ComputersRequest request) =>
        SendAsync<string[]>(HttpMethod.Post, "computers", request, default);

    /// <summary>Finds groups and organizational units in Active Directory.</summary>
    public Task<DirectoryGroup[]> SearchDirectoryAsync(string text, CancellationToken cancel = default) =>
        SendAsync<DirectoryGroup[]>(HttpMethod.Get, $"directory?search={Uri.EscapeDataString(text)}", null, cancel);

    public Task<string[]> GetDirectoryComputersAsync(DirectoryGroup group, CancellationToken cancel = default) =>
        SendAsync<string[]>(HttpMethod.Post, "directory/computers", group, cancel);

    public Task<Schedule[]> GetSchedulesAsync(CancellationToken cancel = default) =>
        SendAsync<Schedule[]>(HttpMethod.Get, "schedules", null, cancel);

    public Task<Schedule> AddScheduleAsync(ScheduleRequest request) =>
        SendAsync<Schedule>(HttpMethod.Post, "schedules", request, default);

    public Task<AccessState> GetAccessAsync(CancellationToken cancel = default) => SendAsync<AccessState>(HttpMethod.Get, "access", null, cancel);
    public Task<AccessEntry> SaveAccessAsync(AccessEntry entry) => SendAsync<AccessEntry>(HttpMethod.Post, "access", entry, default);
    public Task RemoveAccessAsync(string sid) => SendAsync(HttpMethod.Delete, $"access/{Uri.EscapeDataString(sid)}");
    public Task<Role> SaveRoleAsync(Role role) => SendAsync<Role>(HttpMethod.Post, "roles", role, default);
    public Task RemoveRoleAsync(string id) => SendAsync(HttpMethod.Delete, $"roles/{Uri.EscapeDataString(id)}");
    /// <summary>Finds people and groups by part of their name.</summary>
    public Task<AccountMatch[]> FindAccountsAsync(string text, CancellationToken cancel = default) =>
        SendAsync<AccountMatch[]>(HttpMethod.Get, $"accounts?search={Uri.EscapeDataString(text)}", null, cancel);

    /// <summary>Changes a schedule that hasn't started. It always keeps the same package or sequence.</summary>
    public Task<Schedule> EditScheduleAsync(long id, ScheduleRequest request) =>
        SendAsync<Schedule>(HttpMethod.Put, $"schedules/{id}", request, default);

    /// <summary>Also cancels the deployment if it has started.</summary>
    public Task RemoveScheduleAsync(long id) => SendAsync(HttpMethod.Delete, $"schedules/{id}");

    /// <summary>Starts a check. Its progress and result are in the server's state.</summary>
    public Task CheckForUpdatesAsync() => SendAsync(HttpMethod.Post, "updates");

    public Task<WingetPackage[]> SearchWingetAsync(string text, CancellationToken cancel = default) =>
        SendAsync<WingetPackage[]>(HttpMethod.Get, $"winget?search={Uri.EscapeDataString(text)}", null, cancel);

    public Task<WingetPackage?> MatchMsiAsync(MsiInfo msi, CancellationToken cancel = default) =>
        SendAsync<WingetPackage?>(HttpMethod.Post, "winget/match", msi, cancel);

    public Task<WebResult> TestWebRuleAsync(WebRule rule, CancellationToken cancel = default) =>
        SendAsync<WebResult>(HttpMethod.Post, "web", rule, cancel);

    /// <summary>The newest version from wherever the package gets its updates.</summary>
    public Task<AppRelease> GetLatestAsync(Package package, CancellationToken cancel = default) =>
        SendAsync<AppRelease>(HttpMethod.Post, "releases", package, cancel);

    /// <summary>Downloads an installer to the server and verifies it there.</summary>
    public Task<DownloadResult> DownloadAsync(DownloadRequest download, IProgress<double>? progress,
        CancellationToken cancel) => GuardAsync(async () =>
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "downloads")
            { Content = JsonContent.Create(download, options: ServerApi.Json) };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        await CheckAsync(response, cancel);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancel));
        while (await reader.ReadLineAsync(cancel) is { } line)
        {
            var update = JsonSerializer.Deserialize<DownloadUpdate>(line, ServerApi.Json)!;
            if (update.Error is not null) throw new ServerException(update.Error);
            if (update.Result is not null) return update.Result;
            progress?.Report(update.Fraction);
        }
        throw new ServerException("The server stopped before the download finished.");
    }, cancel);

    /// <summary>Copies an installer from this PC to the server.</summary>
    /// <returns>Its path on the server.</returns>
    public Task<string> UploadAsync(string path, IProgress<double>? progress, CancellationToken cancel) => GuardAsync(async () =>
    {
        await using var file = File.OpenRead(path);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"installers?name={Uri.EscapeDataString(Path.GetFileName(path))}")
            { Content = new StreamContent(new ProgressStream(file, progress), 1024 * 1024) };
        using var response = await _http.SendAsync(request, cancel);
        await CheckAsync(response, cancel);
        return (await response.Content.ReadFromJsonAsync<string>(ServerApi.Json, cancel))!;
    }, cancel);

    /// <summary>Copies a folder from this PC to the server, for a sequence to send to PCs.</summary>
    public async Task<CopiedFolder> UploadFolderAsync(string path, IProgress<double>? progress, CancellationToken cancel)
    {
        const int maxFiles = 20_000;
        FileInfo[] files;
        try
        {
            files = await Task.Run(() => new DirectoryInfo(path).EnumerateFiles("*", Deployer.AllFiles).Take(maxFiles + 1).ToArray(), cancel);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ServerException($"Couldn't read that folder: {ex.Message}", ex);
        }
        if (files.Length == 0) throw new ServerException("That folder is empty.");
        if (files.Length > maxFiles) throw new ServerException($"That folder has more than {maxFiles:N0} files. Choose a smaller one, or put them in a ZIP file.");

        var id = await SendAsync<string>(HttpMethod.Post, "folders", null, cancel);
        try
        {
            long total = files.Sum(f => f.Length), sent = 0;
            foreach (var file in files)
            {
                await GuardAsync(async () =>
                {
                    await using var stream = file.OpenRead();
                    var before = sent;
                    var report = new FileProgress(part => progress?.Report((before + part * stream.Length) / Math.Max(1, total)));
                    using var request = new HttpRequestMessage(HttpMethod.Post,
                        $"folders/{id}/files?path={Uri.EscapeDataString(Path.GetRelativePath(path, file.FullName))}")
                        { Content = new StreamContent(new ProgressStream(stream, report), 1024 * 1024) };
                    using var response = await _http.SendAsync(request, cancel);
                    await CheckAsync(response, cancel);
                    sent += stream.Length;
                    return true;
                }, cancel);
            }
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            return await SendAsync<CopiedFolder>(HttpMethod.Post, $"folders/{id}/finish?name={Uri.EscapeDataString(name)}", null, cancel);
        }
        catch
        {
            try
            {
                await SendAsync(HttpMethod.Delete, $"folders/{id}");
            }
            catch (ServerException)
            {
                // The server deletes it eventually.
            }
            throw;
        }
    }

    private sealed class FileProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    public void Dispose() => _http.Dispose();

    private Task SendAsync(HttpMethod method, string path) => SendAsync<JsonElement?>(method, path, null, default);

    private Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancel,
        TimeSpan? timeout = null) => GuardAsync(async () =>
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(timeout ?? UsualTimeout);
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: ServerApi.Json);
        using var response = await _http.SendAsync(request, limit.Token);
        await CheckAsync(response, limit.Token);
        return response.StatusCode == HttpStatusCode.NoContent
            ? default!
            : (await response.Content.ReadFromJsonAsync<T>(ServerApi.Json, limit.Token))!;
    }, cancel);

    private static async Task CheckAsync(HttpResponseMessage response, CancellationToken cancel)
    {
        if (response.IsSuccessStatusCode) return;
        var message = await response.Content.ReadAsStringAsync(cancel);
        throw new ServerException(message != "" ? message : $"The server refused the request ({(int)response.StatusCode}).");
    }

    /// <summary>Turns every failure except the caller's own cancellation into a message for the user.</summary>
    private async Task<T> GuardAsync<T>(Func<Task<T>> action, CancellationToken cancel)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or UnauthorizedAccessException
                                   || (ex is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            throw new ServerException(ex switch
            {
                HttpRequestException { InnerException: ServerException inner } => inner.Message,
                HttpRequestException { InnerException: TimeoutException } => $"The Shell Out server isn't running on {Place}.",
                HttpRequestException { InnerException: UnauthorizedAccessException } =>
                    $@"{Environment.UserDomainName}\{Environment.UserName} isn't allowed to use the Shell Out server on {Place}."
                    + (computer == "" ? " Someone who can choose who has access can add you, or see the README to do it as an administrator."
                        : " Its administrator can check who has access and that remote connections are on."),
                OperationCanceledException => "The Shell Out server took too long to respond.",
                HttpRequestException => $"Lost the connection to the Shell Out server: {ex.Message}",
                _ => ex.Message
            }, ex);
        }
    }

    private sealed class ProgressStream(FileStream file, IProgress<double>? progress) : Stream
    {
        private long _read;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
        {
            var count = await file.ReadAsync(buffer, cancel);
            _read += count;
            if (count > 0) progress?.Report((double)_read / file.Length);
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancel) =>
            ReadAsync(buffer.AsMemory(offset, count), cancel).AsTask();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
