using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using ShellOut.Core;
using ShellOut.Server;
using Xunit;

namespace ShellOut.Tests;

/// <summary>Runs a real server with fake deployments, and talks to it over a real pipe.</summary>
public sealed class ServerTests : IAsyncLifetime
{
    private static readonly byte[] MsiBytes = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 1, 2, 3];
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("shellout-server-");
    private readonly string _pipe = $"ShellOut-test-{Guid.NewGuid():N}";
    private readonly FakeWeb _web = new();
    private readonly ServerClient _client;
    private readonly DataFolder _data;
    private DeployFunction _deploy = (_, _, _) => Task.FromResult(new DeployResult(DeploymentStatus.Succeeded, "ok"));
    private ScriptFunction _runScript = (_, _, _) => Task.FromResult(new ScriptResult(0));
    private readonly FakeDirectory _directory = new();
    private WebApplication? _server;

    public ServerTests()
    {
        _client = new("", _pipe);
        _data = new(Path.Combine(_folder.FullName, "server"));
    }

    public Task InitializeAsync() => StartAsync();

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await StopAsync();
        SqliteConnection.ClearAllPools();
        _folder.DeleteWhenUnlocked();
    }

    private async Task StartAsync()
    {
        _server = ServerHost.Build(_data, _pipe, (request, progress, cancel) => _deploy(request, progress, cancel), _web,
            runScript: (request, progress, cancel) => _runScript(request, progress, cancel), directory: _directory);
        await _server.StartAsync();
    }

    private async Task StopAsync()
    {
        if (_server is null) return;
        await _server.StopAsync();
        await _server.DisposeAsync();
        _server = null;
    }

    private async Task<Package> AddPackageAsync(string name = "App")
    {
        var local = Path.Combine(_folder.FullName, "app.msi");
        File.WriteAllBytes(local, MsiBytes);
        var path = await _client.UploadAsync(local, null, default);
        return await _client.SavePackageAsync(new(0, name, path, "") { Version = "1.0" });
    }

    private async Task<RunState> WaitAsync(long id, Func<RunState, bool> condition)
    {
        for (var i = 0; i < 1000; i++)
        {
            if ((await _client.GetStateAsync(id)).Run is { } run && condition(run)) return run;
            await Task.Delay(25);
        }
        throw new TimeoutException();
    }

    [Fact]
    public async Task KeepsItsOwnCopyOfUploadedInstallers()
    {
        var before = await _client.GetStateAsync(null);
        var package = await AddPackageAsync();
        File.Delete(Path.Combine(_folder.FullName, "app.msi"));

        Assert.StartsWith(_data.Packages, package.InstallerPath);
        Assert.Equal(MsiBytes, File.ReadAllBytes(package.InstallerPath));
        Assert.Equal(package.Id, Assert.Single(await _client.GetPackagesAsync()).Package.Id);
        Assert.NotEqual(before.PackagesRevision, (await _client.GetStateAsync(null)).PackagesRevision);

        await _client.DeletePackageAsync(package.Id);
        Assert.Empty(await _client.GetPackagesAsync());
    }

    [Fact]
    public async Task PackageDetailsSurviveTheTrip()
    {
        var package = await AddPackageAsync();
        var check = new Check { Kind = CheckKind.Registry, Path = @"HKLM\SOFTWARE\App", Test = CheckTest.EqualTo, Expected = "1" };
        await _client.SavePackageAsync(package with
        {
            Checks = [check], SuccessCodes = [5, -1], Web = new("https://example.com", "Version", "x64")
        });
        var loaded = Assert.Single(await _client.GetPackagesAsync()).Package;
        Assert.Equal([check], loaded.Checks);
        Assert.Equal([5, -1], loaded.SuccessCodes);
        Assert.Equal(new WebRule("https://example.com", "Version", "x64"), loaded.Web);
    }

    [Theory]
    [InlineData("", @"C:\Windows\notepad.exe", "name")]
    [InlineData("App", @"C:\no\such.msi", "Choose it again")]
    [InlineData("App", @"C:\Windows\win.ini", "MSI or EXE")]
    public async Task RejectsBadPackages(string name, string path, string expected) =>
        Assert.Contains(expected, (await Assert.ThrowsAsync<ServerException>(
            () => _client.SavePackageAsync(new(0, name, path, "")))).Message);

    [Fact]
    public async Task RejectsUploadsThatAreNotInstallers()
    {
        var local = Path.Combine(_folder.FullName, "page.msi");
        File.WriteAllText(local, "<html>Sign in</html>");
        await Assert.ThrowsAsync<ServerException>(() => _client.UploadAsync(local, null, default));
        Assert.Empty(Directory.GetFiles(_data.Packages, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DeploysAndRetriesFailures()
    {
        var package = await AddPackageAsync();
        var tries = 0;
        _deploy = (request, progress, _) =>
        {
            progress.Report(new(DeployStage.Connect));
            Assert.Equal(_data.Logs, request.LogFolder);
            return request.Computer == "OFF" && Interlocked.Increment(ref tries) == 1
                ? throw new DeployException("didn't respond")
                : Task.FromResult(new DeployResult(DeploymentStatus.Succeeded, "ok"));
        };
        var id = (await _client.StartRunAsync(new(package.Id, ["ON", "OFF", "on"], false))).Id;
        var run = await WaitAsync(id, r => r.IsFinished);
        Assert.Equal([new("ON", "ok"), new("OFF", "didn't respond")],
            run.Targets.Select(t => KeyValuePair.Create(t.Computer, t.Result!.Message)));

        await _client.RetryRunAsync(id);
        run = await WaitAsync(id, r => r.IsFinished);
        Assert.All(run.Targets, t => Assert.Equal(DeploymentStatus.Succeeded, t.Result!.Status));

        var history = (await _client.GetHistoryAsync()).Items;
        Assert.Equal(["OFF", "OFF", "ON"], history.Select(h => h.Computer).Order());
        Assert.All(history, h => Assert.Equal(WindowsIdentity.GetCurrent().Name, h.StartedBy));
    }

    [Fact]
    public async Task KeepsRunningWithoutTheApp()
    {
        var package = await AddPackageAsync();
        var finish = new TaskCompletionSource();
        _deploy = async (_, progress, _) =>
        {
            progress.Report(new(DeployStage.Install));
            await finish.Task;
            return new(DeploymentStatus.Succeeded, "ok");
        };
        using (var first = new ServerClient("", _pipe)) await first.StartRunAsync(new(package.Id, ["PC-1"], false));

        // Another app, opened later, sees the same deployment.
        var run = (await _client.GetStateAsync(null)).Run!;
        run = await WaitAsync(run.Id, r => r.Targets[0].InstallSeconds > 0);
        Assert.False(run.IsFinished);
        await Assert.ThrowsAsync<ServerException>(() => _client.RetryRunAsync(run.Id));
        finish.SetResult();
        await WaitAsync(run.Id, r => r.IsFinished);
    }

    [Fact]
    public async Task CancelsDeployments()
    {
        var package = await AddPackageAsync();
        _deploy = async (_, _, cancel) =>
        {
            await Task.Delay(Timeout.Infinite, cancel);
            throw new InvalidOperationException();
        };
        var id = (await _client.StartRunAsync(new(package.Id, ["PC-1"], false))).Id;
        await _client.CancelRunAsync(id);
        var run = await WaitAsync(id, r => r.IsFinished);
        Assert.Equal(DeploymentStatus.Cancelled, run.Targets[0].Result!.Status);
    }

    [Fact]
    public async Task StoppingCleansUpAndRestartingRecovers()
    {
        var package = await AddPackageAsync();
        var cleanedUp = false;
        var started = new TaskCompletionSource();
        _deploy = async (_, _, cancel) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, cancel); }
            finally
            {
                await Task.Delay(200, CancellationToken.None);
                cleanedUp = true;
            }
            throw new InvalidOperationException();
        };
        var id = (await _client.StartRunAsync(new(package.Id, ["PC-1"], false))).Id;
        await started.Task;
        await StopAsync();
        Assert.True(cleanedUp);
        Assert.Contains("isn't running", (await Assert.ThrowsAsync<ServerException>(() => _client.GetStateAsync(null))).Message);

        // As if the PC had lost power during another one.
        new Store(_data.Database).StartDeployment(package, "PC-2");
        await StartAsync();
        Assert.Null((await _client.GetStateAsync(id)).Run);
        var history = (await _client.GetHistoryAsync()).Items;
        Assert.Equal([("PC-2", DeploymentStatus.Unknown), ("PC-1", DeploymentStatus.Cancelled)],
            history.Select(h => (h.Computer, h.Result.Status)));
    }

    [Fact]
    public async Task OnlyReadsItsOwnLogs()
    {
        Directory.CreateDirectory(_data.Logs);
        var log = Path.Combine(_data.Logs, "a.log");
        File.WriteAllText(log, "Return value 3 ✓", System.Text.Encoding.Unicode); // Like Windows Installer's.
        Assert.Equal("Return value 3 ✓", await _client.GetLogAsync(log));
        foreach (var path in new[] { @"C:\Windows\win.ini", Path.Combine(_data.Logs, "..", "shellout.db"), _data.Logs + "2\\a.log" })
            await Assert.ThrowsAsync<ServerException>(() => _client.GetLogAsync(path));
    }

    [Fact]
    public async Task ChecksAndDownloadsUpdatesFromWebPages()
    {
        _web.Files["https://example.com/app"] = """Version 2.0 <a href="/get/app.msi">Download</a>"""u8.ToArray();
        _web.Files["https://example.com/get/app.msi"] = MsiBytes;
        var rule = new WebRule("https://example.com/app", "Version", "app.msi");
        Assert.Equal("2.0", (await _client.TestWebRuleAsync(rule)).Version);
        var package = await _client.SavePackageAsync(await AddPackageAsync() with { Web = rule });

        await _client.CheckForUpdatesAsync();
        for (var i = 0; i < 1000 && (await _client.GetPackagesAsync())[0].Update.State != UpdateState.Available; i++) await Task.Delay(25);
        Assert.Equal(new UpdateStatus(UpdateState.Available, "2.0"), (await _client.GetPackagesAsync())[0].Update);

        var release = await _client.GetLatestAsync(package);
        var result = await _client.DownloadAsync(new(release, release.Installers[0], package.InstallerPath), null, default);
        Assert.StartsWith(_data.Packages, result.Path);
        Assert.Equal(MsiBytes, File.ReadAllBytes(result.Path));

        _web.Files.Remove("https://example.com/get/app.msi");
        Assert.Contains("404", (await Assert.ThrowsAsync<ServerException>(() =>
            _client.DownloadAsync(new(release, release.Installers[0], ""), null, default))).Message);
    }

    [Fact]
    public void MovesExistingDataWithoutChangingIt()
    {
        var old = new DataFolder(Path.Combine(_folder.FullName, "old"));
        var installer = Path.Combine(_folder.FullName, "mine.msi");
        File.WriteAllBytes(installer, MsiBytes);
        Directory.CreateDirectory(old.Logs);
        var log = Path.Combine(old.Logs, "x.log");
        File.WriteAllText(log, "log");
        var store = new Store(old.Database);
        var package = store.SavePackage(new(0, "Mine", installer, ""));
        store.SavePackage(new(0, "Shared", @"\\server\share\b.msi", ""));
        store.SavePackage(new(0, "Gone", @"C:\no\such.msi", ""));
        store.FinishDeployment(store.StartDeployment(package, "PC-1"), new(DeploymentStatus.Failed, "no", 1603, log));

        var target = new DataFolder(Path.Combine(_folder.FullName, "new"));
        var messages = target.ImportFrom(old);
        Assert.Contains(messages, m => m.Contains("Copied 3"));
        Assert.Contains(messages, m => m.Contains("Gone"));

        var moved = new Store(target.Database);
        var paths = moved.GetPackages().ToDictionary(p => p.Name, p => p.InstallerPath);
        Assert.StartsWith(target.Packages, paths["Mine"]);
        Assert.Equal(MsiBytes, File.ReadAllBytes(paths["Mine"]));
        Assert.Equal(@"\\server\share\b.msi", paths["Shared"]);
        var newLog = Assert.Single(moved.GetHistory()).Result.LogPath!;
        Assert.Equal((target.Logs, "log"), (Path.GetDirectoryName(newLog), File.ReadAllText(newLog)));

        Assert.Equal(installer, store.GetPackages().Single(p => p.Name == "Mine").InstallerPath);
        Assert.Equal(log, store.GetHistory()[0].Result.LogPath);
        moved.DeletePackage(package.Id);
        Assert.Contains("Kept", Assert.Single(target.ImportFrom(old)));
        Assert.Equal(2, moved.GetPackages().Count);
    }

    [Fact]
    public void KnowsTheServiceIdentity() => // From: sc showsid ShellOutServer
        Assert.Equal("S-1-5-80-2939106889-3877286267-17034705-1349801414-1431389817",
            ServiceSetup.GetServiceSid(ServiceSetup.ServiceName).Value);

    [Fact]
    public void OnlyTrustedAccountsGetAccess()
    {
        var folder = ServiceSetup.CreateFolderSecurity();
        Assert.True(folder.AreAccessRulesProtected);
        Assert.Equal(["S-1-5-18", "S-1-5-32-544", ServiceSetup.GetServiceSid(ServiceSetup.ServiceName).Value],
            folder.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Select(r => r.IdentityReference.Value).Order(StringComparer.Ordinal));

        var pipe = AccessList.CreateSecurity(new()).GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<System.IO.Pipes.PipeAccessRule>();
        Assert.Contains(pipe, r => r.IdentityReference.Value == "S-1-5-2" && r.AccessControlType == AccessControlType.Deny);
        Assert.Equal(new[] { WindowsIdentity.GetCurrent().User!.Value, "S-1-5-32-544" }.Order(),
            pipe.Where(r => r.AccessControlType == AccessControlType.Allow).Select(r => r.IdentityReference.Value).Order());
    }

    [Fact]
    public async Task SavesAndRecordsOptions()
    {
        Assert.Equal(new(), await _client.GetOptionsAsync());
        var before = await _client.GetStateAsync(null);
        var options = new ServerOptions(MaxParallel: 1, TimeoutMinutes: 60, UpdateCheckHours: 0);
        await _client.SaveOptionsAsync(options);
        await _client.SaveOptionsAsync(options); // Nothing changed, so nothing to record.
        await Assert.ThrowsAsync<ServerException>(() => _client.SaveOptionsAsync(options with { MaxParallel = 0 }));
        await Assert.ThrowsAsync<ServerException>(() => _client.SaveOptionsAsync(options with { TimeoutMinutes = 1 }));
        await Assert.ThrowsAsync<ServerException>(() => _client.SaveOptionsAsync(options with { UpdateCheckHours = -1 }));

        Assert.NotEqual(before.PackagesRevision, (await _client.GetStateAsync(null)).PackagesRevision);
        var change = Assert.Single((await _client.GetChangesAsync()).Items);
        Assert.Equal("PCs at a time: 8 \u2192 1; Time limit: 30 minutes \u2192 60 minutes; Hours between update checks: 6 \u2192 0",
            change.Description);
        await Assert.ThrowsAsync<ServerException>(() => _client.SaveOptionsAsync(options with { HistoryDays = 5 }));
        options = options with { InstallerDays = 0, HistoryDays = 90, LeftoverDays = 1 };
        await _client.SaveOptionsAsync(options);
        Assert.Equal("Keep unused files: 30 days \u2192 forever; Keep history: forever \u2192 90 days; Remove leftover folders from PCs after: 7 days \u2192 1 day",
            (await _client.GetChangesAsync()).Items[0].Description);

        // Used right away.
        int running = 0, peak = 0;
        _deploy = async (request, _, _) =>
        {
            Assert.Equal((60, 1), (request.Timeout.TotalMinutes, request.LeftoverDays));
            peak = Math.Max(peak, Interlocked.Increment(ref running));
            await Task.Delay(20);
            Interlocked.Decrement(ref running);
            return new(DeploymentStatus.Succeeded, "ok");
        };
        var run = await _client.StartRunAsync(new((await AddPackageAsync()).Id, ["PC-1", "PC-2", "PC-3"], false));
        run = await WaitAsync(run.Id, r => r.IsFinished);
        Assert.All(run.Targets, t => Assert.Equal(DeploymentStatus.Succeeded, t.Result!.Status));
        Assert.Equal(1, peak);

        await StopAsync();
        _web.Requests = 0;
        await StartAsync();
        Assert.Equal(options, await _client.GetOptionsAsync());
        await Task.Delay(300);
        Assert.Equal(0, _web.Requests); // Updates are only checked when asked.
        await _client.CheckForUpdatesAsync();
        for (var i = 0; i < 1000 && _web.Requests == 0; i++) await Task.Delay(20);
        Assert.NotEqual(0, _web.Requests);
    }

    private static SequenceStep Script(string text, bool always = false) => new() { Kind = StepKind.Script, Script = text, AlwaysRun = always };

    [Fact]
    public async Task RunsSequences()
    {
        var package = await AddPackageAsync();
        var sequence = await _client.SaveSequenceAsync(new(0, " Update App ",
            [Script("stop"), new() { Kind = StepKind.Package, PackageId = package.Id }, new() { Kind = StepKind.Wait, WaitSeconds = 1 },
             Script("start", always: true)]));
        Assert.Equal("Update App", sequence.Name);
        Assert.Equal(sequence.Steps, Assert.Single(await _client.GetSequencesAsync()).Steps);

        var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _runScript = (request, _, _) =>
        {
            ran.Enqueue(request.Script);
            return Task.FromResult(new ScriptResult(0, Output: $"output of {request.Script}"));
        };
        _deploy = (request, _, _) =>
        {
            ran.Enqueue(Path.GetFileName(request.InstallerPath));
            return Task.FromResult(new DeployResult(DeploymentStatus.Succeeded, "Installed App."));
        };
        var run = await _client.StartRunAsync(new(sequence.Id, ["PC-1"], false, ItemKind.Sequence));
        var waiting = await WaitAsync(run.Id, r => r.Targets[0].Progress?.Stage == DeployStage.Wait);
        Assert.Equal("3 of 4 \u00b7 Wait 1 second", waiting.Targets[0].Progress!.Step);
        run = await WaitAsync(run.Id, r => r.IsFinished);
        var result = run.Targets[0].Result!;
        Assert.Equal((DeploymentStatus.Succeeded, "All 4 steps finished."), (result.Status, result.Message));
        Assert.Equal(["stop", "app.msi", "start"], ran);

        var entry = Assert.Single((await _client.GetHistoryAsync()).Items);
        Assert.Equal((ItemKind.Sequence, "Update App"), (entry.Kind, entry.Name));
        var log = await _client.GetLogAsync(entry.Result.LogPath!);
        Assert.Contains("output of stop", log);
        Assert.Contains("Step 2 of 4, Install App", log);
    }

    [Fact]
    public async Task ChecksAndRecordsSequences()
    {
        var package = await AddPackageAsync();
        await Assert.ThrowsAsync<ServerException>(() => _client.SaveSequenceAsync(new(0, "", [Script("a")])));
        await Assert.ThrowsAsync<ServerException>(() => _client.SaveSequenceAsync(new(0, "S", [])));
        await Assert.ThrowsAsync<ServerException>(() => _client.SaveSequenceAsync(new(0, "S", [Script(" ")])));
        await Assert.ThrowsAsync<ServerException>(() =>
            _client.SaveSequenceAsync(new(0, "S", [new() { Kind = StepKind.Package, PackageId = 999 }])));
        await Assert.ThrowsAsync<ServerException>(() =>
            _client.SaveSequenceAsync(new(0, "S", [new() { Kind = StepKind.Wait, WaitSeconds = 0 }])));

        var install = new SequenceStep { Kind = StepKind.Package, PackageId = package.Id };
        var script = Script("one\ntwo\nthree") with { Name = "Prepare" };
        var sequence = await _client.SaveSequenceAsync(new(0, "S", [script, install]));
        await _client.SaveSequenceAsync(sequence); // Nothing changed.
        sequence = await _client.SaveSequenceAsync(sequence with { Steps = [install, script with { Script = "one\n2\nthree\nfour" }] });

        // It's in use, so it can't be removed.
        Assert.Contains("The sequence S", (await Assert.ThrowsAsync<ServerException>(() => _client.DeletePackageAsync(package.Id))).Message);
        var schedule = await _client.AddScheduleAsync(new(sequence.Id, ["PC-1"], false, DateTimeOffset.Now.AddDays(1), 0, ItemKind.Sequence));
        Assert.Equal((ItemKind.Sequence, "S"), (schedule.Kind, schedule.Name));
        await Assert.ThrowsAsync<ServerException>(() => _client.DeleteSequenceAsync(sequence.Id));
        await _client.RemoveScheduleAsync(schedule.Id);
        await _client.DeleteSequenceAsync(sequence.Id);
        await _client.DeletePackageAsync(package.Id);

        var changes = (await _client.GetChangesAsync()).Items.Where(c => c.Subject == "S").Select(c => c.Description).Reverse().ToArray();
        Assert.Equal(5, changes.Length);
        Assert.Equal("Added, with 2 steps\n\nPrepare\n+ one\n+ two\n+ three\n\nInstall App", changes[0]);
        Assert.Equal("Changed step \"Prepare\"; Changed the order\n\nPrepare\n- two\n+ 2\n+ four\n\nNew order: Install App, Prepare", changes[1]);
        Assert.StartsWith("Removed\n\nInstall App\n\nPrepare\n- one", changes[4]);
    }

    [Fact]
    public async Task ShowsHowFarASequenceGotWhenTheServerStopped()
    {
        await StopAsync();
        var store = new Store(_data.Database);
        store.SetDeploymentProgress(store.StartDeployment(new Sequence(1, "S", []), "PC-1"), "Step 2 of 3, Install App");
        await StartAsync();
        var entry = Assert.Single((await _client.GetHistoryAsync()).Items);
        Assert.Equal(DeploymentStatus.Unknown, entry.Result.Status);
        Assert.EndsWith("later steps didn't run: Step 2 of 3, Install App", entry.Result.Message);
    }

    [Fact]
    public async Task GroupsPackagesAndSequences()
    {
        var one = await AddPackageAsync("One");
        var two = await AddPackageAsync("Two");
        var sequence = await _client.SaveSequenceAsync(new(0, "S", [Script("a")]) { Group = " Browsers " });
        Assert.Equal("Browsers", sequence.Group);
        // Joins the existing group, however it's typed.
        Assert.Equal("Browsers", (await _client.SavePackageAsync(one with { Group = "browsers" })).Group);
        await _client.SetGroupAsync(new([new(ItemKind.Package, two.Id), new(ItemKind.Package, 999)], "BROWSERS"));
        Assert.All(await _client.GetPackagesAsync(), p => Assert.Equal("Browsers", p.Package.Group));

        // Renaming moves everything, even if only the capital letters change.
        ItemReference[] all = [new(ItemKind.Package, one.Id), new(ItemKind.Package, two.Id), new(ItemKind.Sequence, sequence.Id)];
        await _client.SetGroupAsync(new(all, "browsers"));
        Assert.All(await _client.GetPackagesAsync(), p => Assert.Equal("browsers", p.Package.Group));
        Assert.Equal("browsers", Assert.Single(await _client.GetSequencesAsync()).Group);
        await _client.SetGroupAsync(new(all, ""));
        Assert.Equal("", Assert.Single(await _client.GetSequencesAsync()).Group);
        await Assert.ThrowsAsync<ServerException>(() => _client.SetGroupAsync(new(all, new string('x', 61))));

        var changes = (await _client.GetChangesAsync(new(Area: ChangeArea.Sequence))).Items.Select(c => c.Description).ToArray();
        Assert.Equal(["Group: browsers \u2192 (blank)", "Group: Browsers \u2192 browsers"], changes[..2]);
    }

    [Fact]
    public async Task SavesComputerGroups()
    {
        var revision = (await _client.GetStateAsync(null)).PackagesRevision;
        var desk = await _client.SaveComputerGroupAsync(new(0, " Desk ", ["PC-1, PC-2", "pc-1"]));
        Assert.Equal(("Desk", 2), (desk.Name, desk.Computers.Length));
        Assert.NotEqual(revision, (await _client.GetStateAsync(null)).PackagesRevision);
        _directory.Computers = ["LAB-1"];
        // What the app says is in it doesn't count.
        var lab = await _client.SaveComputerGroupAsync(new(0, "Lab", ["EVIL"]) { Directory = FakeDirectory.Lab });
        Assert.Equal(["LAB-1"], lab.Computers);
        Assert.Equal([("Desk", null), ("Lab", FakeDirectory.Lab)], (await _client.GetComputerGroupsAsync()).Select(g => (g.Name, g.Directory)));

        _directory.Computers = ["LAB-1", "PC-2"];
        Assert.Equal(["PC-9", "PC-1", "PC-2", "LAB-1"], await _client.GetComputersAsync(new([desk.Id, lab.Id], ["PC-9"])));
        Assert.Equal(2, (await _client.GetComputerGroupsAsync())[1].Computers.Length); // Remembered.
        _directory.IsDown = true;
        Assert.Contains("Active Directory", (await Assert.ThrowsAsync<ServerException>(() => _client.GetComputersAsync(new([lab.Id], [])))).Message);
        await Assert.ThrowsAsync<ServerException>(() => _client.GetComputersAsync(new([999], ["PC-1"])));

        foreach (var bad in new ComputerGroup[] { new(0, "", ["PC-1"]), new(0, "Empty", []), new(0, "DESK", ["PC-1"]), new(999, "Gone", ["PC-1"]) })
            await Assert.ThrowsAsync<ServerException>(() => _client.SaveComputerGroupAsync(bad));

        await _client.SaveComputerGroupAsync(desk with { Computers = ["PC-2", "PC-3"] });
        await _client.DeleteComputerGroupAsync(desk.Id);
        await _client.DeleteComputerGroupAsync(desk.Id);
        Assert.Equal(["Removed. It had PC-2, PC-3", "Added PC-3; Took out PC-1",
                "Added, with Lab PCs from Active Directory (example.com/PCs)", "Added, with PC-1, PC-2"],
            (await _client.GetChangesAsync(new(Area: ChangeArea.ComputerGroup))).Items.Select(c => c.Description));
    }

    [Fact]
    public void SearchTextCannotChangeADirectorySearch() =>
        Assert.Equal(@"\2a\29\28objectClass=\5cx", ActiveDirectory.Escape(@"*)(objectClass=\x"));

    [Theory]
    [InlineData("OU=Lab,OU=PCs,DC=example,DC=com", "example.com/PCs")]
    [InlineData(@"CN=A\, B,CN=Users\, All,DC=example,DC=com", "example.com/Users, All")]
    public void DescribesWhereDirectoryGroupsAre(string path, string expected) =>
        Assert.Equal(expected, ActiveDirectory.DescribeLocation(path));

    [Fact]
    public async Task FiltersChanges()
    {
        var package = await AddPackageAsync("7-Zip");
        await AddPackageAsync("VLC");
        await _client.SaveSequenceAsync(new(0, "Update", [Script("Stop-Service Audio")]));
        await _client.SaveOptionsAsync(new(MaxParallel: 2));
        await _client.AddScheduleAsync(new(package.Id, ["PC-1"], false, DateTimeOffset.Now.AddDays(1), 0));

        var page = await _client.GetChangesAsync();
        Assert.Equal(5, page.Total);
        Assert.Equal([2, 1, 1, 1, 0, 0], Enum.GetValues<ChangeArea>().Select(a => page.Counts.GetValueOrDefault(a)));
        Assert.Equal([WindowsIdentity.GetCurrent().Name], page.People);
        // The other categories are still counted, so the app can show them.
        page = await _client.GetChangesAsync(new(Area: ChangeArea.Schedule));
        Assert.Equal((5, "7-Zip"), (page.Total, Assert.Single(page.Items).Subject));
        Assert.Equal("Update", Assert.Single((await _client.GetChangesAsync(new("stop-service"))).Items).Subject);
        Assert.Empty((await _client.GetChangesAsync(new(Person: "someone else"))).Items);
        Assert.Empty((await _client.GetChangesAsync(new(Since: DateTimeOffset.Now.AddHours(1)))).Items);
    }

    [Fact]
    public async Task RecordsWhoChangedWhat()
    {
        var package = await AddPackageAsync();
        await _client.SavePackageAsync(package); // Nothing changed, so nothing to record.
        await _client.SavePackageAsync(package with
        {
            Arguments = "/evil", Checks = [new() { Path = @"C:\a.exe" }], Web = new("https://example.com", "Version", "x64")
        });
        var schedule = await _client.AddScheduleAsync(new(package.Id, ["PC-1"], false, DateTimeOffset.Now.AddDays(1), 0));
        await _client.RemoveScheduleAsync(schedule.Id);
        await _client.RemoveScheduleAsync(schedule.Id);
        await _client.DeletePackageAsync(package.Id);
        await Assert.ThrowsAsync<ServerException>(() => _client.SavePackageAsync(package));

        var changes = (await _client.GetChangesAsync()).Items;
        Assert.All(changes, c => Assert.Equal((WindowsIdentity.GetCurrent().Name, "App"), (c.Account, c.Subject)));
        Assert.Collection(changes.Select(c => c.Description).Reverse(),
            c => Assert.StartsWith("Added", c),
            c =>
            {
                Assert.Contains("Options: (blank) \u2192 /evil", c);
                Assert.Contains(@"C:\a.exe exists", c);
                Assert.Contains("example.com", c);
                Assert.DoesNotContain("Installer:", c);
            },
            c => Assert.Contains("PC-1", c),
            c => Assert.StartsWith("Removed the schedule", c),
            c => Assert.Equal("Removed", c));
    }

    [Fact]
    public void OrdinaryUsersCannotReadDeploymentFiles()
    {
        // The same kind of parent as the Windows folder: everyone can read what's inside.
        var parent = Directory.CreateDirectory(Path.Combine(_folder.FullName, "windows"));
        var open = parent.GetAccessControl();
        open.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        parent.SetAccessControl(open);

        var folder = Deployer.CreateFolderSecurity().CreateDirectory(Path.Combine(parent.FullName, "job"));
        Assert.Equal(["S-1-5-18", "S-1-5-32-544"], folder.GetAccessControl()
            .GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(r => r.IdentityReference.Value).Order(StringComparer.Ordinal));
        // We made it, so we can let ourselves back in to clean up.
        var mine = new DirectorySecurity();
        mine.AddAccessRule(new(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
        folder.SetAccessControl(mine);
    }

    [Fact]
    public void RemoteAccessKeepsTheSameAccounts()
    {
        var group = new SecurityIdentifier("S-1-5-21-1-2-3-1234");
        var rules = AccessList.CreateSecurity(new([group.Value], AllowRemote: true)).GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<System.IO.Pipes.PipeAccessRule>().ToArray();
        Assert.All(rules, r => Assert.Equal(AccessControlType.Allow, r.AccessControlType));
        Assert.Equal(new[] { group.Value, WindowsIdentity.GetCurrent().User!.Value, "S-1-5-32-544" }.Order(),
            rules.Select(r => r.IdentityReference.Value).Order());
    }

    [Theory]
    [InlineData(false, "S-1-5-2")] // Kerberos from another PC.
    [InlineData(false, "S-1-5-4", "S-1-5-64-10")] // Signed in at this PC while the domain was unavailable.
    [InlineData(true, "S-1-5-2", "S-1-5-64-10")]
    public void RefusesNtlmFromOtherPcs(bool isWeak, params string[] groups) =>
        Assert.Equal(isWeak, PipeClient.IsWeakSignIn(groups));

    [Fact]
    public async Task ConnectsByNameOverWindowsNetworking()
    {
        await StopAsync();
        new ServerSettings(AllowRemote: true).Save(_data);
        _server = ServerHost.Build(_data, _pipe, _deploy, _web);
        await _server.StartAsync();
        using var client = new ServerClient(Environment.MachineName, _pipe);
        Assert.Equal(WindowsIdentity.GetCurrent().Name, (await client.GetStateAsync(null)).Account);

        using var wrong = new ServerClient("no-such-pc.invalid", _pipe);
        Assert.Contains("Couldn't reach", (await Assert.ThrowsAsync<ServerException>(() => wrong.GetStateAsync(null))).Message);
    }

    [Fact]
    public void KeepsSettingsFromBeforeRemoteAccess()
    {
        Directory.CreateDirectory(_data.Root);
        File.WriteAllText(_data.Settings, """{"allowedAccounts":["S-1-5-32-544"]}""");
        var settings = ServerSettings.Read(_data);
        Assert.False(settings.AllowRemote);
        (settings with { AllowRemote = true }).Allow(new("S-1-5-18")).Save(_data);
        settings = ServerSettings.Read(_data);
        Assert.True(settings.AllowRemote);
        // Everyone who had access before there were roles can still do everything.
        Assert.Equal([("S-1-5-32-544", "Admin"), ("S-1-5-18", "Admin")], settings.Entries.Select(e => (e.Sid, e.RoleId)));
        settings = settings.Allow(new("S-1-5-18"), "Viewer");
        Assert.Equal([("S-1-5-32-544", "Admin"), ("S-1-5-18", "Viewer")], settings.Entries.Select(e => (e.Sid, e.RoleId)));
    }

    [Fact]
    public void FindsInstallersFromAnotherPc()
    {
        // On the new server, C:\ in the old database means the old PC's drive.
        Assert.Equal([@"\\PC\D$\apps\a.msi"], new DataFolder(@"\\PC\C$\ProgramData\ShellOut").GetLocations(@"D:\apps\a.msi"));
        Assert.Equal([@"E:\Backup\Packages\1\a.msi", @"C:\ProgramData\ShellOut\Packages\1\a.msi"],
            new DataFolder(@"E:\Backup").GetLocations(@"C:\ProgramData\ShellOut\Packages\1\a.msi"));
    }

    private sealed class FakeWeb : HttpMessageHandler
    {
        public int Requests;
        public Dictionary<string, byte[]> Files { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(Files.TryGetValue(request.RequestUri!.AbsoluteUri, out var content)
                ? new HttpResponseMessage { Content = new ByteArrayContent(content), RequestMessage = request }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        }
    }
}
