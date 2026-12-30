using ShellOut.Core;
using Xunit;

namespace ShellOut.Tests;

public sealed class WebPageTests
{
    private static readonly Uri Address = new("https://example.com/apps/download.html");

    private const string Page = """
        <html><head><title>App 9.9.9</title><script>var x = "Version: 8.8.8";</script></head>
        <body><h2>Latest&nbsp;release</h2><b>Version:</b>
        <p class="v">2.161.851.0</p> <p>Build 35</p>
        <a href="../files/app-x86.msi">32-bit</a> <a href='/files/app%20x64.msi?a=1&amp;b=2'>64-bit</a>
        <a href="notes.html">Notes</a>
        <script>{"url":"https:\/\/cdn.example.com\/app-arm64.exe","fileVersion":"7.1"}</script></body></html>
        """;

    [Theory]
    [InlineData("Version:", "2.161.851.0")] // What people see wins over scripts.
    [InlineData("latest release", "2.161.851.0")]
    [InlineData("Build", "35")]
    [InlineData("\"fileVersion\":", "7.1")] // Only in the source.
    public void FindsVersions(string textBefore, string expected) =>
        Assert.Equal(expected, WebPage.Read(Page, Address, new("", textBefore, "x86.msi")).Version);

    [Theory]
    [InlineData("x86.msi", "https://example.com/files/app-x86.msi")]
    [InlineData("app x64", "https://example.com/files/app%20x64.msi?a=1&b=2")]
    [InlineData("arm64", "https://cdn.example.com/app-arm64.exe")]
    [InlineData("https://other.com/v{version}/get", "https://other.com/v2.161.851.0/get")]
    public void FindsDownloadLinks(string link, string expected) =>
        Assert.Equal(expected, WebPage.Read(Page, Address, new("", "Version:", link)).DownloadUrl);

    [Theory]
    [InlineData("Not here", "x86.msi", "version number")]
    [InlineData("Version:", "missing", "app-x86.msi")] // Lists what is there.
    [InlineData("Version:", "http://other.com/a.msi", "HTTPS")]
    public void ExplainsWhatIsMissing(string textBefore, string link, string expected) =>
        Assert.Contains(expected, Assert.Throws<WebRuleException>(
            () => WebPage.Read(Page, Address, new("", textBefore, link))).Message);

    [Theory]
    [InlineData("http://example.com", "Version", "x64")]
    [InlineData("example.com", "Version", "x64")]
    [InlineData("https://example.com", " ", "x64")]
    [InlineData("https://example.com", "Version", "")]
    public void RejectsIncompleteRules(string page, string textBefore, string link) =>
        Assert.NotNull(WebChecker.GetProblem(new(page, textBefore, link)));
}
