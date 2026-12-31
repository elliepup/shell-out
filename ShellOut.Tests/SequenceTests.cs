using System.Diagnostics;
using ShellOut.Core;
using ShellOut.Server;
using Xunit;

namespace ShellOut.Tests;

public sealed class SequenceTests
{
    private static readonly Package App = new(7, "App", @"C:\app.msi", "");
    private readonly List<string> _ran = [];
    private readonly Dictionary<string, Func<CancellationToken, Task<ScriptResult>>> _scripts = [];
    private DeployResult _install = new(DeploymentStatus.Succeeded, "Installed App.");
    private string _log = "";
    private readonly FakeCopier _copier = new();
    private readonly List<string> _startedIn = [];
    private TimeSpan _timeLimit = TimeSpan.FromMinutes(5);

    private static SequenceStep Script(string text, bool always = false) =>
        new() { Kind = StepKind.Script, Name = text, Script = text, AlwaysRun = always };

    private static readonly SequenceStep Install = new() { Kind = StepKind.Package, PackageId = 7 };

    private async Task<DeployResult> RunAsync(SequenceStep[] steps, CancellationToken cancel = default)
    {
        var run = new SequenceRun(new(1, "S", steps), new Dictionary<long, Package> { [7] = App }, "PC-1",
            (_, _, _) =>
            {
                _ran.Add("install");
                return Task.FromResult(_install);
            },
            (request, _, token) =>
            {
                if (request.Script.Contains("ShellOut-Restart-"))
                {
                    var kind = request.Script.Contains("restarts-in") ? "restart" : request.Script.Contains("has-restarted") ? "check" : "call off";
                    _ran.Add(kind);
                    return _restart(kind);
                }
                _ran.Add(request.Script);
                _startedIn.Add(request.StartIn);
                return _scripts.TryGetValue(request.Script, out var script) ? script(token) : Task.FromResult(new ScriptResult(0));
            },
            _timeLimit, new Ignore(), _copier, _ => AppContext.BaseDirectory, new(TimeSpan.Zero, TimeSpan.FromMilliseconds(20)));
        var result = await run.RunAsync(_ => { }, cancel);
        _log = run.Log;
        return result;
    }

    private sealed class Ignore : IProgress<DeployProgress>
    {
        public void Report(DeployProgress value) { }
    }

    [Fact]
    public async Task AFailureSkipsTheRestExceptStepsThatAlwaysRun()
    {
        _install = new(DeploymentStatus.Failed, "Error 1603.", 1603);
        var result = await RunAsync([Script("stop"), Install, Script("shortcut"), Script("start", always: true)]);
        Assert.Equal(["stop", "install", "start"], _ran);
        Assert.Equal((DeploymentStatus.Failed, 1603), (result.Status, result.ExitCode));
        Assert.Equal("Stopped at step 2 of 4, Install App. Error 1603. Step 4, start, still ran.", result.Message);
        Assert.Contains("Skipped.", _log);
    }

    [Fact]
    public async Task ReportsScriptErrors()
    {
        _scripts["bad"] = _ => Task.FromResult(new ScriptResult(1, "Line 2: No such service.", "some output"));
        _scripts["code"] = _ => Task.FromResult(new ScriptResult(5));
        _scripts["slow"] = _ => Task.FromResult(new ScriptResult(-1, TimedOut: true));
        _scripts["broken"] = _ => throw new InvalidOperationException("Oops.");
        Assert.EndsWith("bad. Line 2: No such service.", (await RunAsync([Script("bad")])).Message);
        Assert.Contains("some output", _log);
        Assert.EndsWith("ended with exit code 5.", (await RunAsync([Script("code")])).Message);
        Assert.EndsWith("longer than 5 minutes.", (await RunAsync([Script("slow")])).Message);
        Assert.EndsWith("Oops.", (await RunAsync([Script("broken")])).Message);
        Assert.EndsWith("Step 2, bad, also failed: Line 2: No such service.", (await RunAsync([Script("code"), Script("bad", true)])).Message);
    }

    [Fact]
    public async Task OnlyTriesAgainLaterIfNothingRan()
    {
        _scripts["off"] = _ => throw new DeployException("PC-1 didn't respond.") { IsOffline = true };
        var result = await RunAsync([Script("off"), Script("start", always: true)]);
        Assert.True(result.IsOffline);
        Assert.Equal(["off"], _ran);

        result = await RunAsync([Script("stop"), Script("off")]);
        Assert.False(result.IsOffline);
        Assert.Equal(DeploymentStatus.Failed, result.Status);
    }

    [Fact]
    public async Task CancellingStillPutsThingsBack()
    {
        using var cancel = new CancellationTokenSource();
        _scripts["long"] = async token =>
        {
            cancel.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return new(0);
        };
        _scripts["start"] = async token =>
        {
            await Task.Delay(50, token);
            return new(0);
        };
        var result = await RunAsync([Script("long"), Script("never"), Script("start", always: true)], cancel.Token);
        Assert.Equal(["long", "start"], _ran);
        Assert.Equal(DeploymentStatus.Cancelled, result.Status);
        Assert.EndsWith("Step 3, start, still ran.", result.Message);

        // Nothing was touched, so there's nothing to put back.
        _ran.Clear();
        result = await RunAsync([Script("a"), Script("start", always: true)], cancel.Token);
        Assert.Empty(_ran);
        Assert.StartsWith("Cancelled before step 1 of 2", result.Message);
    }

    private sealed class FakeCopier : IFolderCopier
    {
        public List<CopyRequest> Copied { get; } = [];
        public List<string> Removed { get; } = [];
        public Exception? Problem { get; set; }

        public Task CopyAsync(CopyRequest request, IProgress<DeployProgress> progress, CancellationToken cancel)
        {
            Copied.Add(request);
            return Problem is null ? Task.CompletedTask : Task.FromException(Problem);
        }

        public Task<bool> RemoveAsync(string computer, string temporaryName)
        {
            Removed.Add(temporaryName);
            return Task.FromResult(true);
        }
    }

    private static readonly SequenceStep Copy = new() { Kind = StepKind.Copy, FolderId = new string('a', 32), FolderName = "Office", FolderFiles = 2, FolderSize = 3_000_000 };

    [Fact]
    public async Task ScriptsStartInTheLastTemporaryFolder()
    {
        var result = await RunAsync([Script("before"), Copy, Script("one"), Restart, Script("two"),
            Copy with { Destination = @"C:\Tools" }, Script("three"), Script("four") with { StartIn = @"C:\Tools" }, Copy, Script("five")]);
        Assert.Equal(DeploymentStatus.Succeeded, result.Status);
        var names = _copier.Copied.Select(c => c.TemporaryName).ToArray();
        var (first, last) = ($@"%SystemRoot%\{names[0]}", $@"%SystemRoot%\{names[2]}");
        Assert.Equal(["", first, first, first, @"C:\Tools", last], _startedIn);
        Assert.Equal(["", @"C:\Tools", ""], _copier.Copied.Select(c => c.Destination));
        Assert.Equal([names[0], names[2]], _copier.Removed); // The one that's meant to stay does.
        Assert.Contains("Copied 2 files, 3 MB to", _log);
    }

    [Fact]
    public async Task RemovesTemporaryFoldersWhateverHappens()
    {
        _scripts["bad"] = _ => Task.FromResult(new ScriptResult(1, "Oops."));
        await RunAsync([Copy, Script("bad")]);
        Assert.Single(_copier.Removed);

        _copier.Problem = new DeployException("Disk full.");
        Assert.EndsWith("Copy Office. Disk full.", (await RunAsync([Copy, Script("never")])).Message);
        Assert.Equal(2, _copier.Removed.Count); // Part of it may be there.
        Assert.DoesNotContain("never", _ran);

        _copier.Problem = new DeployException("Off.") { IsOffline = true };
        Assert.True((await RunAsync([Copy])).IsOffline);
        Assert.Equal(2, _copier.Removed.Count);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(@"C:\Tools", true)]
    [InlineData(@"D:\Tools\My App\", true)]
    [InlineData(@"C:\", false)]
    [InlineData("Tools", false)]
    [InlineData(@"\\server\share", false)]
    [InlineData(@"C:\Tools\..\Windows", false)]
    [InlineData(@"C:\Tools\.", false)]
    [InlineData(@"C:\Tools\\x", false)]
    [InlineData("C:/Tools", false)]
    [InlineData(@"C:\a:b", false)]
    public void ChecksWhereToCopyTo(string destination, bool isValid) =>
        Assert.Equal(isValid, (Copy with { Destination = destination }).GetProblem() is null);

    [Theory]
    [InlineData(@"C:\", true)]
    [InlineData(@"%ProgramFiles%\App", true)]
    [InlineData(@"%ProgramFiles(x86)%\App", true)]
    [InlineData("%TEMP%", true)]
    [InlineData("App", false)]
    [InlineData(@"\\server\share", false)]
    public void ChecksWhereToStart(string folder, bool isValid) =>
        Assert.Equal(isValid, (Script("x") with { StartIn = folder }).GetProblem() is null);

    private Func<string, Task<ScriptResult>> _restart = kind =>
        Task.FromResult(new ScriptResult(0, Output: kind == "restart" ? "restarts-in=0" : "has-restarted"));

    private static readonly SequenceStep Restart = new() { Kind = StepKind.Restart };

    [Fact]
    public async Task ContinuesOnceThePcIsBack()
    {
        _install = new(DeploymentStatus.RebootRequired, "Installed App.", 3010);
        var checks = 0;
        _restart = kind => kind == "restart" ? Task.FromResult(new ScriptResult(0, Output: "restarts-in=0")) : ++checks switch
        {
            1 => Task.FromResult(new ScriptResult(0, Output: "not-yet")),
            2 => throw new DeployException("PC-1 didn't respond.") { IsOffline = true },
            _ => Task.FromResult(new ScriptResult(0, Output: "has-restarted"))
        };
        var result = await RunAsync([Install, Restart, Script("next")]);
        Assert.Equal(["install", "restart", "check", "check", "check", "next"], _ran);
        // It no longer needs one.
        Assert.Equal((DeploymentStatus.Succeeded, "All 3 steps finished."), (result.Status, result.Message));
    }

    [Fact]
    public async Task CanRestartOnlyIfNeeded()
    {
        var ifNeeded = Restart with { OnlyIfNeeded = true };
        _install = new(DeploymentStatus.AlreadyInstalled, "Already installed.");
        Assert.Equal(DeploymentStatus.Succeeded, (await RunAsync([Install, ifNeeded, Script("next")])).Status);
        Assert.Equal(["install", "next"], _ran);

        _ran.Clear();
        _install = new(DeploymentStatus.RebootRequired, "Installed App.", 3010);
        await RunAsync([Install, ifNeeded, ifNeeded, Script("next")]);
        Assert.Equal(["install", "restart", "check", "next"], _ran);
    }

    [Theory]
    [InlineData("not-yet", "PC-1 didn't restart within 0 minutes. Someone may have cancelled it.")]
    [InlineData("", "PC-1 didn't come back within 0 minutes of restarting. No answer.")]
    public async Task FailsIfThePcDoesNotComeBack(string answer, string expected)
    {
        _timeLimit = TimeSpan.FromMilliseconds(100);
        _restart = kind => kind == "restart" ? Task.FromResult(new ScriptResult(0, Output: "restarts-in=0"))
            : answer == "" ? throw new DeployException("No answer.") { IsOffline = true } : Task.FromResult(new ScriptResult(0, Output: answer));
        var result = await RunAsync([Restart, Script("next")]);
        Assert.Equal(DeploymentStatus.Failed, result.Status);
        Assert.False(result.IsOffline);
        Assert.EndsWith(expected, result.Message);
        Assert.DoesNotContain("next", _ran);
    }

    [Fact]
    public async Task SaysWhyItCannotRestart()
    {
        _restart = _ => Task.FromResult(new ScriptResult(0, Output: "this-is-the-server"));
        Assert.EndsWith("a sequence can't restart it.", (await RunAsync([Restart])).Message);
        _restart = _ => Task.FromResult(new ScriptResult(5, Output: "Access is denied.(5)"));
        Assert.EndsWith("Windows didn't accept the restart. Access is denied.(5)", (await RunAsync([Restart])).Message);
        _restart = _ => throw new DeployException("PC-1 didn't respond.") { IsOffline = true };
        Assert.True((await RunAsync([Restart])).IsOffline);
    }

    [Fact]
    public async Task CancellingDuringTheWarningCallsOffTheRestart()
    {
        using var cancel = new CancellationTokenSource();
        _restart = kind =>
        {
            if (kind == "restart") cancel.CancelAfter(50);
            return Task.FromResult(new ScriptResult(0, Output: "restarts-in=300"));
        };
        var result = await RunAsync([Restart, Script("next")], cancel.Token);
        Assert.Equal(["restart", "call off"], _ran);
        Assert.Equal(DeploymentStatus.Cancelled, result.Status);
        Assert.EndsWith("Cancelled before the restart.", result.Message);
    }

    [Fact]
    public async Task CancellingStopsEvenRestartsThatAlwaysRun()
    {
        var always = Restart with { AlwaysRun = true };
        _install = new(DeploymentStatus.Failed, "Error 1603.", 1603);
        await RunAsync([Script("stop"), Install, always]);
        Assert.Equal(["stop", "install", "restart", "check"], _ran);

        _ran.Clear();
        using var cancel = new CancellationTokenSource();
        _scripts["stop"] = _ =>
        {
            cancel.Cancel();
            throw new OperationCanceledException();
        };
        var result = await RunAsync([Script("first"), Script("stop"), always, Script("start", always: true)], cancel.Token);
        Assert.Equal(["first", "stop", "start"], _ran);
        Assert.Equal(DeploymentStatus.Cancelled, result.Status);
    }

    [Theory]
    [InlineData(DeploymentStatus.AlreadyInstalled, DeploymentStatus.Succeeded)]
    [InlineData(DeploymentStatus.Skipped, DeploymentStatus.Succeeded)]
    [InlineData(DeploymentStatus.RebootRequired, DeploymentStatus.RebootRequired)]
    [InlineData(DeploymentStatus.Unconfirmed, DeploymentStatus.Unconfirmed)]
    [InlineData(DeploymentStatus.Unknown, DeploymentStatus.Unknown)]
    public async Task CarriesTheInstallResultOver(DeploymentStatus install, DeploymentStatus expected)
    {
        _install = new(install, "Details.");
        Assert.Equal(expected, (await RunAsync([Install, Script("next")])).Status);
        Assert.Equal(expected != DeploymentStatus.Unknown, _ran.Contains("next"));
    }

    [Theory]
    [InlineData("a|b|c", "a|c", "- b")]
    [InlineData("a|c", "a|b|c", "+ b")]
    [InlineData("a|b|c|d", "a|x|c|y", "- b|+ x|- d|+ y")]
    [InlineData("a", "a", "")]
    public void ComparesLines(string before, string after, string expected) =>
        Assert.Equal(expected, string.Join("|", SequenceChanges.CompareLines(before.Split('|'), after.Split('|'))));
}

/// <summary>Runs real scripts with the real runner, on this PC and as the current user.</summary>
public sealed class ScriptRunnerTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("shellout-script-");

    public void Dispose() => _folder.Delete(recursive: true);

    /// <param name="whileRunning">Given the folder the script runs in.</param>
    private async Task<(JobOutput Output, string Log)> RunAsync(string script, int seconds = 60, Func<string, Task>? whileRunning = null, string startIn = "")
    {
        var folder = _folder.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName;
        await Deployer.CopyRunnerAsync(folder, default);
        await Deployer.WriteScriptJobAsync(folder, "test", new("PC-1", script, TimeSpan.FromSeconds(seconds)) { StartIn = startIn }, default);
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(folder, "ShellOut.Runner.exe"), "--console script")
            { UseShellExecute = false, CreateNoWindow = true })!;
        if (whileRunning is not null) await whileRunning(folder);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        var output = JobJson.Read<JobOutput>(File.ReadAllText(Path.Combine(folder, "script-output.json")));
        Assert.Null(output.Error);
        return (output, File.ReadAllText(Path.Combine(folder, "script.log")));
    }

    [Fact]
    public async Task ReportsSuccessAndOutput()
    {
        var (output, log) = await RunAsync("""
            param($Name = 'Zoë')
            Write-Output "Hello $Name ✓"
            Write-Host 'from host'
            cmd /c "echo problem 1>&2"
            [Environment]::Is64BitProcess
            Get-Item C:\nothing-here -ErrorAction SilentlyContinue
            """);
        Assert.Equal((0, null), (output.ExitCode, output.ScriptError));
        foreach (var expected in new[] { "Hello Zoë ✓", "from host", "problem", "True" }) Assert.Contains(expected, log);
    }

    [Theory]
    [InlineData("Write-Output one\nStop-Service NoSuchService\nWrite-Output two", 1, "Line 2: ")]
    [InlineData("throw 'Not today'", 1, "Line 1: Not today")]
    [InlineData("if (", 1, "Line 1: ")]
    [InlineData("Read-Host 'Name'", 1, "Line 1: ")]
    [InlineData("exit 5", 5, null)]
    [InlineData("cmd /c exit 3\nexit $LASTEXITCODE", 3, null)]
    public async Task ReportsFailures(string script, int exitCode, string? error)
    {
        var (output, log) = await RunAsync(script);
        Assert.Equal(exitCode, output.ExitCode);
        if (error is null) Assert.Null(output.ScriptError);
        else Assert.StartsWith(error, output.ScriptError);
        Assert.DoesNotContain("two", log);
    }

    /// <summary>With the parts that would really restart this PC replaced.</summary>
    [Fact]
    public async Task RestartScriptsWork()
    {
        var key = $"SOFTWARE\\ShellOut-Test-{Guid.NewGuid():N}";
        try
        {
            var (output, log) = await RunAsync(MakeSafe(PcRestart.GetStartScript(key, 5, Environment.MachineName)));
            Assert.Equal((0, "this-is-the-server"), (output.ExitCode, log.Trim()));
            (_, log) = await RunAsync(MakeSafe(PcRestart.GetCheckScript(key)));
            Assert.Equal("has-restarted", log.Trim());

            (output, log) = await RunAsync(MakeSafe(PcRestart.GetStartScript(key, 5, "OTHER-PC")));
            Assert.Equal((0, null), (output.ExitCode, output.ScriptError));
            Assert.Matches(@"/r /t (15|300) /d p:4:1 /c This PC needs[^|]*restarts-in=\1", string.Join(" ", log.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
            (_, log) = await RunAsync(MakeSafe(PcRestart.GetCheckScript(key)));
            Assert.Equal("not-yet", log.Trim());
            using (var made = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key, writable: true)!)
                // Windows only refuses this for keys that a restart removes.
                Assert.Throws<IOException>(() => made.CreateSubKey("permanent"));

            (output, log) = await RunAsync(MakeSafe(PcRestart.GetCallOffScript(key)));
            Assert.Equal((0, "/a"), (output.ExitCode, log.Trim()));
            Assert.Null(Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }

        static string MakeSafe(string script)
        {
            script = script.Replace("shutdown.exe", "Write-Shutdown").Replace("::LocalMachine", "::CurrentUser").Replace("HKLM:", "HKCU:");
            Assert.DoesNotContain("shutdown.exe", script);
            return "function Write-Shutdown { Write-Output \"$args\"; $global:LASTEXITCODE = 0 }\n" + script;
        }
    }

    [Fact]
    public async Task StopsScriptsThatTakeTooLongOrAreCancelled()
    {
        // The second one also has to end what it started.
        var late = RunAsync("Write-Output started\nStart-Sleep 50", seconds: 2);
        var cancelled = RunAsync("Set-Content ready 1\nping -n 50 127.0.0.1", whileRunning: async folder =>
        {
            for (var i = 0; i < 400 && !File.Exists(Path.Combine(folder, "ready")); i++) await Task.Delay(50);
            await Task.Delay(300);
            File.WriteAllText(Path.Combine(folder, "stop"), "");
        });
        var elapsed = Stopwatch.StartNew();
        var (output, log) = await late;
        Assert.True(output.TimedOut);
        Assert.False(output.WasStopped);
        Assert.Contains("started", log);
        (output, _) = await cancelled;
        Assert.True(output.WasStopped);
        Assert.False(output.TimedOut);
        Assert.InRange(elapsed.Elapsed.TotalSeconds, 0, 30);
    }

    [Fact]
    public async Task StartsInAnotherFolder()
    {
        var folder = _folder.CreateSubdirectory("My files");
        File.WriteAllText(Path.Combine(folder.FullName, "tool.cmd"), "@echo it ran with %1");
        var (output, log) = await RunAsync("(Get-Location).Path\n.\\tool.cmd now", startIn: folder.FullName);
        Assert.Equal((0, null), (output.ExitCode, output.ScriptError));
        Assert.Contains(folder.FullName, log);
        Assert.Contains("it ran with now", log);
        Assert.Contains(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            (await RunAsync("(Get-Location).Path", startIn: @"%SystemRoot%\System32")).Log, StringComparison.OrdinalIgnoreCase);

        // The example for installers.
        File.WriteAllText(Path.Combine(folder.FullName, "setup.cmd"), "@ping -n 2 127.0.0.1 >nul\n@echo %1> done.txt\n@exit 7");
        (output, _) = await RunAsync("$setup = Start-Process '.\\setup.cmd' '/quiet' -Wait -PassThru\nexit $setup.ExitCode", startIn: folder.FullName);
        Assert.Equal((7, "/quiet"), (output.ExitCode, File.ReadAllText(Path.Combine(folder.FullName, "done.txt")).Trim()));

        (output, _) = await RunAsync("Write-Output never", startIn: @"C:\not-here-at-all");
        Assert.Equal((1, @"The folder to start in isn't on this PC: C:\not-here-at-all"), (output.ExitCode, output.ScriptError));
    }

    [Fact]
    public async Task DoesNotWaitForWhatAScriptLeavesRunning()
    {
        var elapsed = Stopwatch.StartNew();
        var (output, log) = await RunAsync("""
            $p = New-Object Diagnostics.ProcessStartInfo ping, '-n 25 127.0.0.1'
            $p.UseShellExecute = $false
            $started = [Diagnostics.Process]::Start($p)
            Write-Output "started $($started.Id)."
            """);
        Assert.Equal(0, output.ExitCode);
        var id = int.Parse(log[(log.IndexOf("started ") + 8)..log.IndexOf('.', log.IndexOf("started "))]);
        using var left = Process.GetProcessById(id);
        Assert.InRange(elapsed.Elapsed.TotalSeconds, 0, 20);
        // It works in our folder, which can't be deleted until it ends.
        left.Kill();
        await left.WaitForExitAsync();
    }
}
