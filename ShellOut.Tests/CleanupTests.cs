using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using ShellOut.Core;
using ShellOut.Server;
using Xunit;

namespace ShellOut.Tests;

public sealed class CleanupTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("shellout-cleanup-");
    private readonly Clock _clock = new() { Now = DateTimeOffset.UtcNow };
    private readonly DataFolder _data;
    private readonly Store _store;
    private readonly Runs _runs;
    private readonly Cleanup _cleanup;

    public CleanupTests()
    {
        _data = new(_folder.FullName);
        _store = new(_data.Database);
        _runs = new(_store, new BatchDeployer(_store));
        _cleanup = new(_data, _store, _runs, _clock, NullLogger<Cleanup>.Instance);
    }

    public void Dispose()
    {
        _cleanup.Dispose();
        SqliteConnection.ClearAllPools();
        _folder.Delete(recursive: true);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private string Add(params string[] path)
    {
        var file = Path.Combine([_data.Packages, .. path]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "x");
        return file;
    }

    private void RunAfter(double days)
    {
        _clock.Now = _clock.Now.AddDays(days);
        _cleanup.Run();
    }

    [Fact]
    public void DeletesInstallersOnceNothingHasUsedThemForAWhile()
    {
        var old = Add("App.Id", "1.0", "app.msi");
        var current = Add("App.Id", "2.0", "app.msi");
        var other = Add("Uploaded", "abc", "tool.exe");
        var partial = Add("App.Id", "3.0", "app.msi.0123.tmp");
        // None of these are where Shell Out saves installers, or are installers.
        string[] notOurs = [Add("mine.msi"), Add("Mine", "mine.msi"), Add("Mine", "a", "b", "mine.msi"), Add("Mine", "a", "notes.txt")];
        // Paths can be written in several ways.
        var package = _store.SavePackage(new(0, "App", old, ""));
        _store.SavePackage(new(0, "Same", $@"\\server\C$\ProgramData\ShellOut\Packages\APP.ID\2.0\app.msi", ""));

        RunAfter(0);
        RunAfter(100); // The time only starts when it stops being used.
        Assert.True(File.Exists(old));
        Assert.False(File.Exists(other) || Directory.Exists(Path.GetDirectoryName(other)));
        Assert.False(File.Exists(partial));
        var change = Assert.Single(_store.GetChangesPage(new()).Items);
        Assert.StartsWith("Deleted 2 installers that no package had used for 30 days: ", change.Description);

        _store.SavePackage(package with { InstallerPath = current });
        RunAfter(0);
        RunAfter(29);
        Assert.True(File.Exists(old));
        RunAfter(2);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(current));
        Assert.All(notOurs, f => Assert.True(File.Exists(f), f));
        Assert.Empty(_store.GetUnusedInstallers());
    }

    [Fact]
    public void DeletesFoldersThatNoSequenceUses()
    {
        string AddFolder(string id)
        {
            Directory.CreateDirectory(Path.Combine(_data.GetFolder(id), "sub"));
            File.WriteAllText(Path.Combine(_data.GetFolder(id), "sub", "x.txt"), "x");
            return id;
        }
        var (used, unused, unfinished, mine) = (AddFolder(new('a', 32)), AddFolder(new('b', 32)), AddFolder(new string('c', 32) + ".new"), AddFolder("Mine"));
        _store.SaveSequence(new(0, "S", [new() { Kind = StepKind.Copy, FolderId = used }]));
        RunAfter(0);
        RunAfter(29);
        Assert.Equal(4, Directory.GetDirectories(_data.Folders).Length);
        RunAfter(2);
        Assert.Equal([used, mine], Directory.GetDirectories(_data.Folders).Select(Path.GetFileName).Order());
        Assert.Equal("Deleted 2 copied folders that no sequence had used for 30 days", _store.GetChangesPage(new()).Items[0].Description);
    }

    [Fact]
    public void StartsOverWhenAnInstallerIsUsedAgain()
    {
        var file = Add("App.Id", "1.0", "app.msi");
        RunAfter(0);
        _clock.Now = _clock.Now.AddDays(29);
        _cleanup.Keep(file); // Someone is about to save it.
        RunAfter(2);
        Assert.True(File.Exists(file));

        RunAfter(29);
        File.SetLastWriteTimeUtc(file, _clock.Now.UtcDateTime); // Downloaded again.
        RunAfter(2);
        Assert.True(File.Exists(file));

        _store.SaveOptions(new(InstallerDays: 0));
        RunAfter(1000);
        Assert.True(File.Exists(file));
        _store.SaveOptions(new(InstallerDays: 7));
        RunAfter(0);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void DeletesOldHistoryAndLogsOnlyIfAsked()
    {
        Directory.CreateDirectory(_data.Logs);
        string Log(string name, int age)
        {
            var file = Path.Combine(_data.Logs, name);
            File.WriteAllText(file, "x");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-age));
            return file;
        }
        var (used, stray, recent) = (Log("used.log", 0), Log("stray.log", 0), Log("recent.log", -80));
        var running = _store.StartDeployment(new Package(1, "Running", "a.msi", ""), "PC-1");
        _store.FinishDeployment(_store.StartDeployment(new Package(1, "Done", "a.msi", ""), "PC-1"), new(DeploymentStatus.Succeeded, "ok", 0, used));

        RunAfter(100);
        Assert.Equal(2, _store.GetHistory().Count);
        Assert.True(File.Exists(stray));

        var revision = _runs.Revision;
        _store.SaveOptions(new(HistoryDays: 90));
        RunAfter(0);
        Assert.Equal("Running", Assert.Single(_store.GetHistory()).Name);
        Assert.False(File.Exists(used) || File.Exists(stray));
        Assert.True(File.Exists(recent));
        Assert.NotEqual(revision, _runs.Revision);
        _store.FinishDeployment(running, new(DeploymentStatus.Succeeded, "ok"));
    }

    [Fact]
    public async Task RemovesLeftoversThatNothingUses()
    {
        string Make(string name, int age = 10)
        {
            var folder = _folder.CreateSubdirectory(name);
            Directory.CreateDirectory(Path.Combine(folder.FullName, "sub"));
            File.WriteAllText(Path.Combine(folder.FullName, "sub", "job.json"), "x");
            Directory.SetCreationTimeUtc(folder.FullName, DateTime.UtcNow.AddDays(-age));
            return folder.FullName;
        }
        string Job(char c) => $"ShellOut-{new string(c, 32)}";
        var (old, recent, busy, open, running) = (Make(Job('a')), Make(Job('b'), 2), Make(Job('c')), Make(Job('d')), Make(Job('e')));
        string[] notOurs = [Make("ShellOut"), Make("ShellOut-backup"), Make(Job('f') + "0"), Make("System32")];
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), Path.Combine(running, "setup.exe"));
        using var installer = Process.Start(new ProcessStartInfo(Path.Combine(running, "setup.exe"), "-n 30 127.0.0.1")
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _folder.FullName })!;
        var removed = new List<string>();
        try
        {
            using (File.OpenRead(Path.Combine(open, "sub", "job.json")))
                Deployer.RemoveLeftovers(_folder.FullName, DateTime.UtcNow.AddDays(-7), job => job != Job('c'), removed.Add);
            Assert.Equal([Job('a')], removed);
            Assert.False(Directory.Exists(old));
            Assert.All([recent, busy, open, running, .. notOurs], f => Assert.True(File.Exists(Path.Combine(f, "sub", "job.json")), f));
        }
        finally
        {
            installer.Kill();
            await installer.WaitForExitAsync();
        }
    }
}
