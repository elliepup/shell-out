using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.EventLog;
using ShellOut.Core;

namespace ShellOut.Server;

/// <summary>
/// The server itself. Apps connect over a named pipe, which Windows only opens for accounts we allow.
/// From other PCs, the pipe goes over Windows file sharing, which handles signing in and protects the connection.
/// Anyone allowed can run software as SYSTEM on every PC the server's account can manage.
/// </summary>
public static class ServerHost
{
    /// <param name="allowed">Accounts that can connect, besides administrators and the one running the server.</param>
    /// <param name="deploy">Replaces the real deployment in tests.</param>
    /// <param name="web">Replaces the internet in tests.</param>
    /// <param name="isReachable">Replaces the test of whether a PC is on.</param>
    /// <param name="time">Replaces the clock in tests.</param>
    /// <param name="runScript">Replaces really running scripts in tests.</param>
    /// <param name="directory">Replaces Active Directory in tests.</param>
    /// <param name="allowRemote">Lets the same accounts connect from other PCs.</param>
    public static WebApplication Build(DataFolder data, string pipeName,
        DeployFunction? deploy = null, HttpMessageHandler? web = null,
        ReachableFunction? isReachable = null, TimeProvider? time = null,
        ScriptFunction? runScript = null, IComputerDirectory? directory = null, IFolderCopier? copier = null,
        Func<NamedPipeServerStream, Caller>? identify = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Host.UseWindowsService(options => options.ServiceName = ServiceSetup.ServiceName);
        builder.Services.Configure<EventLogSettings>(settings => settings.SourceName = ServiceSetup.ServiceName);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.WebHost.UseNamedPipes(options =>
        {
            options.CurrentUserOnly = false;
            options.PipeSecurity = AccessList.CreateSecurity(ServerSettings.Read(data));
        });
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ListenNamedPipe(pipeName);
            // Installers can be large, and come from slow places.
            options.Limits.MaxRequestBodySize = null;
            options.Limits.MinRequestBodyDataRate = null;
        });
        builder.Services.ConfigureHttpJsonOptions(options => ServerApi.Configure(options.SerializerOptions));

        var store = new Store(data.Database);
        store.MarkInterrupted();
        var catalog = new WingetCatalog(data.Catalog, web);
        var downloader = new InstallerDownloader(catalog, web);
        var deployer = new BatchDeployer(store, deploy, data.Logs, runScript, data, copier);
        directory ??= new ActiveDirectory();
        var groups = new ComputerGroups(store, directory);
        builder.Services.AddSingleton(new Runs(store, deployer));
        builder.Services.AddHostedService(services => services.GetRequiredService<Runs>());
        // Added after Runs, so it stops first and doesn't start anything new while deployments are being cancelled.
        builder.Services.AddSingleton(services => new Scheduler(store, services.GetRequiredService<Runs>(), groups,
            isReachable ?? Deployer.IsReachableAsync, time ?? TimeProvider.System, services.GetRequiredService<ILogger<Scheduler>>()));
        builder.Services.AddHostedService(services => services.GetRequiredService<Scheduler>());
        builder.Services.AddSingleton(services =>
            new Updates(store, catalog, downloader, services.GetRequiredService<ILogger<Updates>>()));
        builder.Services.AddHostedService(services => services.GetRequiredService<Updates>());

        builder.Services.AddSingleton(services => new Cleanup(data, store, services.GetRequiredService<Runs>(), time ?? TimeProvider.System,
            services.GetRequiredService<ILogger<Cleanup>>()));
        builder.Services.AddHostedService(services => services.GetRequiredService<Cleanup>());

        builder.Services.AddSingleton(services => new AccessList(data, pipeName, services.GetRequiredService<ILogger<AccessList>>()));

        var app = builder.Build();
        app.Use(ReportErrorsAsync);
        app.Use((context, next) => CheckCallerAsync(context, next, identify ?? PipeClient.Identify));
        Map(app, data, store, catalog, downloader, deployer, groups, directory);
        return app;
    }

    private static void Map(WebApplication app, DataFolder data, Store store, WingetCatalog catalog, InstallerDownloader downloader,
        BatchDeployer deployer, ComputerGroups groups, IComputerDirectory directory)
    {
        var api = app.MapGroup("/api");
        var runs = app.Services.GetRequiredService<Runs>();
        var updates = app.Services.GetRequiredService<Updates>();
        var scheduler = app.Services.GetRequiredService<Scheduler>();
        var cleanup = app.Services.GetRequiredService<Cleanup>();
        var folders = new SavedFolders(data);
        var stopping = app.Lifetime.ApplicationStopping;
        var account = WindowsIdentity.GetCurrent().Name;
        var savingOptions = new Lock();
        // Keeps a package from being removed while a sequence that uses it is being saved.
        var savingItems = new Lock();

        api.MapGet("/state", (long? run, HttpContext context) => new ServerState(ServerApi.Version, account, updates.Revision, runs.Revision,
            scheduler.Revision, catalog.DownloadedAt, updates.IsChecking, updates.Error, runs.Get(run))
        {
            Permissions = GetGrant(context).Permissions, Roles = GetGrant(context).Roles
        }).NeedsAnyRole();

        api.MapGet("/packages", updates.GetPackages).NeedsAnyRole();
        api.MapPost("/packages", (Package package, HttpContext context) =>
        {
            cleanup.Keep(package.InstallerPath);
            package = Validate(package, catalog, account);
            lock (savingItems)
            {
                package = package with { Group = CleanGroup(package.Group, new ItemReference(ItemKind.Package, package.Id)) };
                var before = package.Id == 0 ? null : store.GetPackages().Find(p => p.Id == package.Id)
                    ?? throw new ServerException("Someone removed that package.");
                package = store.SavePackage(package);
                if (PackageChanges.Describe(before, package) is { Length: > 0 } change)
                    store.AddChange(GetUser(context), ChangeArea.Package, before?.Name ?? package.Name, change);
            }
            updates.PackageChanged(package.Id);
            scheduler.Rename(ItemKind.Package, package.Id, package.Name);
            return package;
        }).Needs(Permission.Packages);
        api.MapDelete("/packages/{id:long}", (long id, HttpContext context) =>
        {
            lock (savingItems)
            {
                CheckNotScheduled(ItemKind.Package, id);
                if (store.GetSequences().Find(s => s.Steps.Any(t => t.Kind == StepKind.Package && t.PackageId == id)) is { } user)
                    throw new ServerException($"The sequence {user.Name} installs this package. Take it out of there first.");
                if (store.GetPackages().Find(p => p.Id == id) is not { } package) return Results.NoContent();
                store.DeletePackage(id);
                store.AddChange(GetUser(context), ChangeArea.Package, package.Name, "Removed");
            }
            updates.PackageChanged(id);
            return Results.NoContent();
        }).Needs(Permission.Packages);

        api.MapGet("/sequences", () => store.GetSequences()).NeedsAnyRole();
        api.MapPost("/sequences", (Sequence sequence, HttpContext context) =>
        {
            sequence = sequence with { Name = (sequence.Name ?? "").Trim(), Steps = sequence.Steps ?? [] };
            if (sequence.GetProblem() is { } problem) throw new ServerException(problem);
            foreach (var step in sequence.Steps.Where(s => s.Kind == StepKind.Copy))
            {
                cleanup.KeepFolder(step.FolderId);
                if (!folders.Has(step.FolderId)) throw new ServerException($"The server no longer has the folder {step.FolderName}. Choose it again.");
            }
            lock (savingItems)
            {
                var packages = store.GetPackages().ToDictionary(p => p.Id, p => p.Name);
                if (sequence.Steps.Any(s => s.Kind == StepKind.Package && !packages.ContainsKey(s.PackageId)))
                    throw new ServerException("One of the packages in this sequence was removed. Choose another one.");
                var before = sequence.Id == 0 ? null : store.GetSequences().Find(s => s.Id == sequence.Id)
                    ?? throw new ServerException("Someone removed that sequence.");
                sequence = store.SaveSequence(sequence with { Group = CleanGroup(sequence.Group, new ItemReference(ItemKind.Sequence, sequence.Id)) });
                if (SequenceChanges.Describe(before, sequence, id => packages.GetValueOrDefault(id)) is { Length: > 0 } change)
                    store.AddChange(GetUser(context), ChangeArea.Sequence, before?.Name ?? sequence.Name, change);
            }
            updates.Changed();
            scheduler.Rename(ItemKind.Sequence, sequence.Id, sequence.Name);
            return sequence;
        }).Needs(Permission.Sequences);
        api.MapDelete("/sequences/{id:long}", (long id, HttpContext context) =>
        {
            CheckNotScheduled(ItemKind.Sequence, id);
            if (store.GetSequences().Find(s => s.Id == id) is not { } sequence) return Results.NoContent();
            store.DeleteSequence(id);
            // Kept in full, because scripts can't be found anywhere else afterwards.
            var packages = store.GetPackages().ToDictionary(p => p.Id, p => p.Name);
            store.AddChange(GetUser(context), ChangeArea.Sequence, sequence.Name, SequenceChanges.DescribeRemoved(sequence, i => packages.GetValueOrDefault(i)));
            updates.Changed();
            return Results.NoContent();
        }).Needs(Permission.Sequences);

        api.MapPost("/groups", (GroupRequest request, HttpContext context) =>
        {
            foreach (var kind in (request.Items ?? []).Select(i => i.Kind).Distinct())
                Demand(context, kind == ItemKind.Package ? Permission.Packages : Permission.Sequences);
            lock (savingItems)
            {
                var group = CleanGroup(request.Group, request.Items ?? []);
                foreach (var item in request.Items ?? [])
                {
                    // Anything someone removed in the meantime is skipped.
                    if (item.Kind == ItemKind.Package && store.GetPackages().Find(p => p.Id == item.Id) is { } package)
                        Record(ChangeArea.Package, package.Name, PackageChanges.Describe(package, store.SavePackage(package with { Group = group })));
                    else if (item.Kind == ItemKind.Sequence && store.GetSequences().Find(s => s.Id == item.Id) is { } sequence)
                        Record(ChangeArea.Sequence, sequence.Name,
                            SequenceChanges.Describe(sequence, store.SaveSequence(sequence with { Group = group }), _ => null));
                }
            }
            updates.Changed();
            return Results.NoContent();

            void Record(ChangeArea area, string name, string change)
            {
                if (change != "") store.AddChange(GetUser(context), area, name, change);
            }
        }).NeedsAnyRole();

        api.MapGet("/computer-groups", groups.GetAll).NeedsAnyRole();
        api.MapPost("/computer-groups", (ComputerGroup group, HttpContext context) =>
        {
            group = groups.Save(group, GetUser(context));
            updates.Changed();
            return group;
        }).Needs(Permission.Groups);
        api.MapDelete("/computer-groups/{id:long}", (long id, HttpContext context) =>
        {
            groups.Delete(id, GetUser(context));
            updates.Changed();
            return Results.NoContent();
        }).Needs(Permission.Groups);
        api.MapPost("/computers", (ComputersRequest request) =>
        {
            var computers = groups.Resolve(request.GroupIds, request.Computers, out var hasChanged);
            if (hasChanged) updates.Changed();
            return computers;
        }).Needs(Permission.Deploy);
        api.MapGet("/directory", (string? search) => directory.Search(search ?? "")).Needs(Permission.Groups);
        api.MapPost("/directory/computers", (DirectoryGroup group) => directory.GetComputers(group)).Needs(Permission.Groups);

        api.MapPost("/installers", async (string name, HttpRequest request, CancellationToken cancel) =>
            Results.Json(await SaveUploadAsync(data, name, request.Body, cancel), ServerApi.Json)).Needs(Permission.Packages);

        api.MapPost("/folders", () => Results.Json(folders.Create(), ServerApi.Json)).Needs(Permission.Sequences);
        api.MapPost("/folders/{id}/files", async (string id, string path, HttpRequest request, CancellationToken cancel) =>
        {
            await folders.AddFileAsync(id, path, request.Body, cancel);
            return Results.NoContent();
        }).Needs(Permission.Sequences);
        api.MapPost("/folders/{id}/finish", (string id, string name) => folders.Finish(id, name)).Needs(Permission.Sequences);
        api.MapDelete("/folders/{id}", (string id) =>
        {
            folders.Discard(id);
            return Results.NoContent();
        }).Needs(Permission.Sequences);

        api.MapPost("/history", (HistoryQuery query) => store.GetHistoryPage(query)).NeedsAnyRole();
        api.MapPost("/changes", (ChangeQuery query) => store.GetChangesPage(query)).NeedsAnyRole();
        api.MapGet("/options", () => store.GetOptions()).NeedsAnyRole();
        api.MapPost("/options", (ServerOptions options, HttpContext context) =>
        {
            if (options.GetProblem() is { } problem) throw new ServerException(problem);
            lock (savingOptions)
            {
                var before = store.GetOptions();
                if (options.DescribeChangesFrom(before) is not { Length: > 0 } change) return Results.NoContent();
                store.SaveOptions(options);
                deployer.Options = options;
                store.AddChange(GetUser(context), ChangeArea.Settings, "Server settings", change);
                if ((options.InstallerDays, options.HistoryDays) != (before.InstallerDays, before.HistoryDays)) _ = Task.Run(cleanup.Run);
            }
            updates.Changed();
            return Results.NoContent();
        }).Needs(Permission.Settings);
        api.MapGet("/logs", async (string path, CancellationToken cancel) =>
        {
            var full = Path.GetFullPath(path);
            // Don't let this read anything else the server's account can.
            if (!full.StartsWith(Path.GetFullPath(data.Logs) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(full))
                throw new ServerException("The server no longer has that log.");
            return Results.Json(await File.ReadAllTextAsync(full, cancel), ServerApi.Json);
        }).NeedsAnyRole();

        api.MapPost("/runs", (RunRequest request, HttpContext context) => runs.Start(request, GetUser(context))).Needs(Permission.Deploy);
        api.MapPost("/runs/{id:long}/retry", (long id, HttpContext context) =>
        {
            runs.Retry(id, GetUser(context));
            return Results.NoContent();
        }).Needs(Permission.Deploy);
        api.MapPost("/runs/{id:long}/cancel", (long id) =>
        {
            runs.Cancel(id);
            return Results.NoContent();
        }).Needs(Permission.Deploy);

        api.MapGet("/schedules", () => store.GetSchedules()).NeedsAnyRole();
        api.MapPost("/schedules", (ScheduleRequest request, HttpContext context) => scheduler.Add(request, GetUser(context))).Needs(Permission.Schedule);
        api.MapPut("/schedules/{id:long}", (long id, ScheduleRequest request, HttpContext context) =>
            scheduler.Edit(id, request, GetUser(context))).Needs(Permission.Schedule);
        api.MapDelete("/schedules/{id:long}", (long id, HttpContext context) =>
        {
            scheduler.Remove(id, GetUser(context));
            return Results.NoContent();
        }).Needs(Permission.Schedule);

        api.MapPost("/updates", () =>
        {
            _ = Task.Run(() => updates.CheckAsync(stopping));
            return Results.NoContent();
        }).Needs(Permission.Packages);
        api.MapGet("/winget", async (string? search, CancellationToken cancel) =>
        {
            if (catalog.DownloadedAt is null) await catalog.DownloadAsync(cancel);
            return catalog.Search(search ?? "");
        }).Needs(Permission.Packages);
        api.MapPost("/winget/match", (MsiInfo msi) => Results.Json(catalog.FindByMsi(msi), ServerApi.Json)).Needs(Permission.Packages);
        api.MapPost("/web", (WebRule rule, CancellationToken cancel) => downloader.Web.CheckAsync(rule, cancel)).Needs(Permission.Packages);
        api.MapPost("/releases", (Package package, CancellationToken cancel) => downloader.GetLatestAsync(package, cancel)).Needs(Permission.Packages);
        api.MapPost("/downloads", (DownloadRequest request, HttpContext context) =>
            DownloadAsync(downloader, data, request, context)).Needs(Permission.Packages);

        var access = app.Services.GetRequiredService<AccessList>();
        api.MapGet("/access", () => access.State).Needs(Permission.Access);
        api.MapPost("/access", (AccessEntry entry, HttpContext context) =>
        {
            (entry, var change) = access.Save(entry, GetCaller(context));
            RecordAccess(context, entry.Name, change);
            return entry;
        }).Needs(Permission.Access);
        api.MapDelete("/access/{sid}", (string sid, HttpContext context) =>
        {
            if (access.Remove(sid, GetCaller(context)) is { } entry) RecordAccess(context, entry.Name, "Removed their access");
            return Results.NoContent();
        }).Needs(Permission.Access);
        api.MapPost("/roles", (Role role, HttpContext context) =>
        {
            (role, var change) = access.SaveRole(role, GetCaller(context));
            RecordAccess(context, $"{role.Name} role", change);
            return role;
        }).Needs(Permission.Access);
        api.MapDelete("/roles/{id}", (string id, HttpContext context) =>
        {
            if (access.RemoveRole(id, GetCaller(context)) is { } role) RecordAccess(context, $"{role.Name} role", "Removed");
            return Results.NoContent();
        }).Needs(Permission.Access);
        api.MapGet("/accounts", (string? search) => FindAccounts(search ?? "", directory)).Needs(Permission.Access);

        void RecordAccess(HttpContext context, string subject, string change)
        {
            if (change == "") return;
            store.AddChange(GetUser(context), ChangeArea.Access, subject, change);
            updates.Changed();
        }

        // Uses the spelling an existing group has, so "browsers" doesn't end up next to "Browsers".
        // Ignores the items being moved, so correcting a group's capital letters works.
        string CleanGroup(string? name, params ItemReference[] moving)
        {
            name = (name ?? "").Trim();
            if (name.Length > 60) throw new ServerException("Use a shorter group name.");
            return store.GetPackages().Select(p => (Item: new ItemReference(ItemKind.Package, p.Id), p.Group))
                .Concat(store.GetSequences().Select(s => (Item: new ItemReference(ItemKind.Sequence, s.Id), s.Group)))
                .Where(x => !moving.Contains(x.Item)).Select(x => x.Group)
                .FirstOrDefault(g => g.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;
        }

        void CheckNotScheduled(ItemKind kind, long id)
        {
            if (store.GetSchedules().Any(s => s.Kind == kind && s.ItemId == id && s.State != ScheduleState.Ended))
                throw new ServerException($"This {kind.ToString().ToLowerInvariant()} has a scheduled deployment. "
                    + "Remove that first, on the Scheduled page.");
        }
    }

    /// <summary>Also takes a full account name, such as PC\ann, for when Active Directory doesn't have it.</summary>
    private static AccountMatch[] FindAccounts(string text, IComputerDirectory directory)
    {
        AccountMatch? exact = null;
        try
        {
            var sid = (SecurityIdentifier)new NTAccount(text.Trim()).Translate(typeof(SecurityIdentifier));
            var name = sid.Translate(typeof(NTAccount)).Value;
            exact = new(sid.Value, name, name[(name.IndexOf('\\') + 1)..], false, "");
        }
        catch (SystemException)
        {
            // Usually only part of a name.
        }
        try
        {
            var found = directory.FindAccounts(text);
            return exact is null || found.Any(f => f.Sid == exact.Sid) ? found : [exact, .. found];
        }
        catch (DirectoryException) when (exact is not null)
        {
            return [exact];
        }
    }

    private static Package Validate(Package package, WingetCatalog catalog, string account)
    {
        if (package.Name.Trim() == "") throw new ServerException("Enter a name.");
        if (!InstallerType.IsSupported(package.InstallerPath)) throw new ServerException("Choose an MSI or EXE file.");
        if (!Path.IsPathFullyQualified(package.InstallerPath) || !File.Exists(package.InstallerPath))
            throw new ServerException(package.InstallerPath.StartsWith(@"\\")
                ? $"The server can't read that installer. Give {account} access to the share, or copy the file to this PC and choose it there."
                : "The server can't find that installer. Choose it again.");
        if (package.Version == "")
            package = package with { Version = InstallerType.ReadVersion(package.InstallerPath) ?? "" };
        if (package.WingetId == "" || catalog.DownloadedAt is null) return package;
        // Also corrects the ID's capitalization.
        return catalog.Find(package.WingetId) is { } match
            ? package with { WingetId = match.Id }
            : throw new ServerException("Winget doesn't have an app with that ID. Use Find to look it up.");
    }

    private static async Task<string> SaveUploadAsync(DataFolder data, string name, Stream body, CancellationToken cancel)
    {
        if (name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !InstallerType.IsSupported(name))
            throw new ServerException("Choose an MSI or EXE file.");
        var folder = Directory.CreateDirectory(Path.Combine(data.Packages, "Uploaded", Guid.NewGuid().ToString("N")));
        var path = Path.Combine(folder.FullName, name);
        try
        {
            await using (var file = File.Create(path)) await body.CopyToAsync(file, cancel);
            return InstallerType.LooksLike(path, InstallerType.IsMsi(name))
                ? path
                : throw new ServerException("That file isn't a valid installer.");
        }
        catch
        {
            folder.Delete(recursive: true);
            throw;
        }
    }

    /// <summary>Sends progress as it goes, one line of JSON at a time. Closing the connection cancels the download.</summary>
    private static async Task DownloadAsync(InstallerDownloader downloader, DataFolder data, DownloadRequest request, HttpContext context)
    {
        var cancel = context.RequestAborted;
        var progress = new LatestValue();
        var download = downloader.DownloadAsync(request.Release, request.Installer, data.Packages, progress, cancel);
        while (await Task.WhenAny(download, Task.Delay(200, cancel)) != download)
        {
            cancel.ThrowIfCancellationRequested();
            await SendAsync(new(progress.Value));
        }
        DownloadUpdate last;
        try
        {
            var path = await download;
            // Checking signatures reads the whole file, and the current one may be on a slow share.
            last = new(1, await Task.Run(() => new DownloadResult(path, InstallerSignature.GetSigner(path),
                InstallerSignature.GetSigner(request.CurrentInstaller), InstallerType.ReadVersion(path)), cancel));
        }
        catch (CatalogException ex)
        {
            last = new(0, Error: ex.Message);
        }
        await SendAsync(last);

        async Task SendAsync(DownloadUpdate update)
        {
            await context.Response.WriteAsync(JsonSerializer.Serialize(update, ServerApi.Json) + "\n", cancel);
            await context.Response.Body.FlushAsync(cancel);
        }
    }

    private sealed class LatestValue : IProgress<double>
    {
        public double Value { get; private set; }
        public void Report(double value) => Value = value;
    }

    private static async Task ReportErrorsAsync(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The app stopped waiting.
        }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            var isExpected = ex is ServerException or CatalogException or DirectoryException or ForbiddenException;
            if (!isExpected)
                context.RequestServices.GetRequiredService<ILogger<Runs>>().LogError(ex, "{Path} failed", context.Request.Path);
            context.Response.StatusCode = ex is ForbiddenException ? StatusCodes.Status403Forbidden : isExpected ? StatusCodes.Status400BadRequest : StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsync(isExpected ? ex.Message : $"The server had a problem: {ex.Message}");
        }
    }

    private static async Task CheckCallerAsync(HttpContext context, RequestDelegate next, Func<NamedPipeServerStream, Caller> identify)
    {
        var caller = Identify(context, identify);
        if (caller.IsWeakSignIn)
        {
            await RefuseAsync("The server only accepts Kerberos sign-ins, but Windows used NTLM. "
                + "Connect using the server's name instead of its IP address, from an account in the same domain.");
            return;
        }
        // Looked up every time, so a change applies right away.
        if (context.RequestServices.GetRequiredService<AccessList>().GetGrant(caller) is not { } grant)
        {
            await RefuseAsync($"{caller.Name} doesn't have access to this server. Someone who can choose who has access can add you.");
            return;
        }
        context.Items[typeof(Grant)] = grant;
        if (context.GetEndpoint() is { } endpoint)
        {
            // Refuses anything that doesn't say what it needs, so forgetting to is safe.
            var needed = endpoint.Metadata.GetMetadata<NeededPermission>() ?? throw new InvalidOperationException("This doesn't say who can use it.");
            if (needed.Permission is { } permission) Demand(context, permission);
        }
        await next(context);

        Task RefuseAsync(string message)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return context.Response.WriteAsync(message);
        }
    }

    private static void Demand(HttpContext context, Permission permission)
    {
        var grant = GetGrant(context);
        if (!grant.Permissions.Contains(permission))
            throw new ForbiddenException($"Your role ({string.Join(", ", grant.Roles)}) doesn't allow this: {Role.Describe(permission).ToLowerInvariant()}.");
    }

    private static Grant GetGrant(HttpContext context) => (Grant)context.Items[typeof(Grant)]!;

    private static string GetUser(HttpContext context) => GetCaller(context).Name;

    private static Caller GetCaller(HttpContext context) =>
        (Caller)context.Features.GetRequiredFeature<IConnectionItemsFeature>().Items[typeof(Caller)]!;

    private sealed class ForbiddenException(string message) : Exception(message);

    /// <summary>Who is at the other end of the pipe, which can't change while it's connected.</summary>
    private static Caller Identify(HttpContext context, Func<NamedPipeServerStream, Caller> identify)
    {
        var items = context.Features.GetRequiredFeature<IConnectionItemsFeature>().Items;
        if (items.TryGetValue(typeof(Caller), out var known) && known is Caller caller) return caller;
        caller = identify(context.Features.GetRequiredFeature<IConnectionNamedPipeFeature>().NamedPipe);
        items[typeof(Caller)] = caller;
        return caller;
    }
}

/// <param name="Permission">Null if any role is enough.</param>
internal sealed record NeededPermission(Permission? Permission);

internal static class PermissionExtensions
{
    public static void Needs(this RouteHandlerBuilder endpoint, Permission permission) => endpoint.WithMetadata(new NeededPermission(permission));
    public static void NeedsAnyRole(this RouteHandlerBuilder endpoint) => endpoint.WithMetadata(new NeededPermission(null));
}
