using ShellOut.Core;
using Xunit;

namespace ShellOut.Tests;

public sealed class CheckTests
{
    private const string WindowsKey = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    [Theory]
    [InlineData("25.01", "25.1.0", 0)]
    [InlineData("3.0.21", "3.0.9", 1)]
    [InlineData("v1.2", "1.10", -1)]
    [InlineData("10.0.26100.1 (WinBuild)", "10.0.26100.1", 0)]
    public void ComparesVersions(string left, string right, int expected) =>
        Assert.Equal(expected, Math.Sign(VersionNumber.Compare(left, right)));

    [Theory]
    [InlineData(CheckTest.Exists, "", true)]
    [InlineData(CheckTest.DoesNotExist, "", false)]
    [InlineData(CheckTest.VersionAtLeast, "10.0", true)]
    [InlineData(CheckTest.VersionAtLeast, "99", false)]
    [InlineData(CheckTest.VersionBelow, "99", true)]
    [InlineData(CheckTest.EqualTo, "1.0", false)]
    public void ChecksFiles(CheckTest test, string expected, bool met) =>
        AssertMet(met, new() { Path = @"%SystemRoot%\System32\kernel32.dll", Test = test, Expected = expected });

    [Theory]
    [InlineData("", CheckTest.Exists, "", true)]
    [InlineData("CurrentMajorVersionNumber", CheckTest.EqualTo, "10", true)]
    [InlineData("CurrentMajorVersionNumber", CheckTest.EqualTo, "0xA", true)]
    [InlineData("CurrentMajorVersionNumber", CheckTest.EqualTo, "9", false)]
    [InlineData("CurrentBuild", CheckTest.VersionAtLeast, "10240", true)]
    [InlineData("NoSuchValue", CheckTest.Exists, "", false)]
    [InlineData("NoSuchValue", CheckTest.DoesNotExist, "", true)]
    public void ChecksRegistry(string value, CheckTest test, string expected, bool met) =>
        AssertMet(met, new() { Kind = CheckKind.Registry, Path = WindowsKey, ValueName = value, Test = test, Expected = expected });

    [Fact]
    public void MissingFileFailsComparison() =>
        AssertMet(false, new() { Path = @"C:\no\such.exe", Test = CheckTest.VersionBelow, Expected = "5" });

    [Fact]
    public void OnlyRunsChecksForThePhase() => Assert.Empty(CheckEvaluator.GetFailures(
        [new() { Path = @"C:\no\such.exe", Phase = CheckPhase.After }], CheckPhase.Before));

    [Theory]
    [InlineData(CheckKind.File, "app.exe", CheckTest.Exists, "")]
    [InlineData(CheckKind.File, @"C:\app.exe", CheckTest.VersionAtLeast, "new")]
    [InlineData(CheckKind.Registry, @"HKCU\Software\App", CheckTest.Exists, "")]
    [InlineData(CheckKind.Registry, @"SOFTWARE\App", CheckTest.Exists, "")]
    public void RejectsUnusableChecks(CheckKind kind, string path, CheckTest test, string expected) =>
        Assert.NotNull(new Check { Kind = kind, Path = path, Test = test, Expected = expected }.GetProblem());

    [Theory]
    [InlineData(null, false, null)]
    [InlineData("2.0", false, null)]
    [InlineData("3.0", false, DeploymentStatus.AlreadyInstalled)]
    [InlineData("4.0", false, DeploymentStatus.AlreadyInstalled)]
    [InlineData("3.0", true, null)]
    public void SkipsCurrentVersions(string? installed, bool force, DeploymentStatus? expected) =>
        Assert.Equal(expected, DeployResult.FromChecks(new() { InstalledVersion = installed }, "3.0.0", force)?.Status);

    [Fact]
    public void UnmetChecksDecideTheResult()
    {
        Assert.Equal(DeploymentStatus.Skipped, DeployResult.FromChecks(new() { FailedChecks = ["a exists"] }, null, true)?.Status);
        Assert.Equal(DeploymentStatus.Failed, DeployResult.FromInstaller(
            new("PC", "a.msi"), new() { FailedChecks = ["a exists"] }, null).Status);
    }

    [Fact]
    public void InstalledChecksSkipUnlessForced()
    {
        // An EXE has no version of its own to compare.
        var output = new JobOutput { InstalledChecksMet = true, FailedChecks = ["a exists"] };
        Assert.Equal(DeploymentStatus.AlreadyInstalled, DeployResult.FromChecks(output, null, force: false)?.Status);
        Assert.Equal(DeploymentStatus.Skipped, DeployResult.FromChecks(output, null, force: true)?.Status);
    }

    [Theory]
    [InlineData(0, DeploymentStatus.Succeeded)]
    [InlineData(5, DeploymentStatus.Succeeded)]
    [InlineData(3010, DeploymentStatus.RebootRequired)]
    [InlineData(1, DeploymentStatus.Failed)]
    public void UnderstandsExeExitCodes(int code, DeploymentStatus expected) =>
        Assert.Equal(expected, DeployResult.FromInstaller(new("PC", "a.exe") { SuccessCodes = [5] },
            new() { ExitCode = code, ChangedApps = ["App 1.0"] }, null).Status);

    [Theory]
    [InlineData("a.exe", false, false, DeploymentStatus.Unconfirmed)]
    [InlineData("a.exe", true, false, DeploymentStatus.Succeeded)]
    [InlineData("a.exe", false, true, DeploymentStatus.Succeeded)]
    [InlineData("a.msi", false, false, DeploymentStatus.Succeeded)]
    public void ExeSuccessNeedsProof(string installer, bool appChanged, bool hasCheck, DeploymentStatus expected)
    {
        var request = new DeployRequest("PC", installer)
        {
            Checks = hasCheck ? [new() { Path = @"C:\a.exe", Phase = CheckPhase.After }] : []
        };
        var output = new JobOutput { ChangedApps = appChanged ? ["App 1.0"] : [] };
        Assert.Equal(expected, DeployResult.FromInstaller(request, output, null).Status);
    }

    [Fact]
    public void NamesTheAppsThatChanged()
    {
        var before = new Dictionary<string, string> { ["same"] = "Same 1.0", ["vlc"] = "VLC 3.0.20", ["gone"] = "Gone 1.0" };
        var after = new Dictionary<string, string> { ["same"] = "Same 1.0", ["vlc"] = "VLC 3.0.21", ["new"] = "New 2.0" };
        var changes = InstalledApps.GetChanges(before, after);
        Assert.Equal(["New 2.0", "VLC 3.0.21"], changes);
        Assert.Equal("Installed New 2.0, VLC 3.0.21.",
            DeployResult.FromInstaller(new("PC", "a.exe"), new() { ChangedApps = changes }, null).Message);
    }

    [Theory]
    [InlineData("VLC media player", "3.0.21", "VLC media player 3.0.21")]
    [InlineData("7-Zip 25.01 (x64)", "25.01", "7-Zip 25.01 (x64)")]
    [InlineData("App", null, "App")]
    public void DescribesApps(string name, string? version, string expected) =>
        Assert.Equal(expected, InstalledApps.Describe(name, version));

    [Fact]
    public void ReadsThisPcsApps() => Assert.NotEmpty(InstalledApps.Read());

    [Theory]
    [InlineData("app.exe", "xx Nullsoft.NSIS.exehead xx", "/S")]
    [InlineData("app.exe", "xx .wixburn xx", "/quiet /norestart")]
    [InlineData("app.exe", "xx JR.Inno.Setup xx", "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART")]
    [InlineData("app.exe", "something else", null)]
    [InlineData("app.msi", "xx .wixburn xx", null)]
    public void SuggestsSilentOptions(string name, string content, string? expected)
    {
        var folder = Directory.CreateTempSubdirectory("shellout-test-");
        try
        {
            var path = Path.Combine(folder.FullName, name);
            File.WriteAllText(path, content);
            Assert.Equal(expected, InstallerType.Detect(path)?.SilentOptions);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void ReadsMsiAndReportsItNotInstalled()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shellout-test-{Guid.NewGuid():N}.msi");
        try
        {
            CreateMsi(path);
            GC.Collect();
            GC.WaitForPendingFinalizers(); // Releases the COM objects holding the file.
            var msi = MsiInfo.Read(path);
            Assert.Equal(("Test App", "3.0.21"), (msi.ProductName, msi.ProductVersion));
            // Several deployments read the same file at once.
            Parallel.For(0, 32, _ => Assert.Equal(msi, MsiInfo.Read(path)));
            Assert.False(InstalledProducts.IsInstalled(msi.ProductCode));
            Assert.Null(InstalledProducts.FindVersion(msi.ProductCode, msi.UpgradeCode));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void CreateMsi(string path)
    {
        dynamic installer = Activator.CreateInstance(Type.GetTypeFromProgID("WindowsInstaller.Installer")!)!;
        dynamic database = installer.OpenDatabase(path, 3); // Create.
        void Run(string sql)
        {
            dynamic view = database.OpenView(sql);
            view.Execute();
            view.Close();
        }
        Run("CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` LONGCHAR NOT NULL PRIMARY KEY `Property`)");
        foreach (var (name, value) in new[]
                 {
                     ("ProductName", "Test App"), ("ProductVersion", "3.0.21"),
                     ("ProductCode", $"{{{Guid.NewGuid().ToString().ToUpperInvariant()}}}"),
                     ("UpgradeCode", $"{{{Guid.NewGuid().ToString().ToUpperInvariant()}}}")
                 })
            Run($"INSERT INTO `Property` (`Property`, `Value`) VALUES ('{name}', '{value}')");
        database.Commit();
    }

    private static void AssertMet(bool met, Check check)
    {
        Assert.Null(check.GetProblem());
        var failures = CheckEvaluator.GetFailures([check], check.Phase);
        if (met) Assert.Empty(failures);
        else Assert.Single(failures);
    }
}
