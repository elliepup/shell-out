using System.Net;
using System.Text.RegularExpressions;

namespace ShellOut.Core;

/// <summary>How to find an app's latest version on a web page, for apps that aren't in winget.</summary>
/// <param name="TextBefore">Text that comes just before the version number.</param>
/// <param name="Link">Part of the download link on the page, or a full address. Can include {version}.</param>
public sealed record WebRule(string PageUrl, string TextBefore, string Link);

public sealed record WebResult(string Version, string DownloadUrl);

/// <summary>The page was read, but what the rule describes isn't there.</summary>
public sealed class WebRuleException(string message) : Exception(message);

/// <summary>Finds versions and download links in a page's HTML.</summary>
public static partial class WebPage
{
    /// <exception cref="WebRuleException"/>
    public static WebResult Read(string html, Uri address, WebRule rule)
    {
        var version = FindVersion(html, rule.TextBefore)
            ?? throw new WebRuleException(
                $"Couldn't find a version number after \"{rule.TextBefore}\". " +
                "If you can see it in your browser, the page may load it afterwards, which isn't supported.");
        return new(version, FindLink(html, address, rule.Link.Replace("{version}", version)));
    }

    private static string? FindVersion(string html, string textBefore)
    {
        // Try what a person would see on the page first, then its source.
        var visible = WebUtility.HtmlDecode(Tags().Replace(Hidden().Replace(html, " "), " "));
        return FindVersionIn(visible, textBefore) ?? FindVersionIn(html, textBefore);
    }

    private static string? FindVersionIn(string text, string textBefore)
    {
        text = Spaces().Replace(text, " ");
        textBefore = Spaces().Replace(textBefore, " ").Trim();
        for (var i = 0; (i = text.IndexOf(textBefore, i, StringComparison.OrdinalIgnoreCase)) >= 0;)
        {
            i += textBefore.Length;
            var nearby = text.Substring(i, Math.Min(200, text.Length - i));
            if (DottedVersion().Match(nearby) is { Success: true } match) return match.Value;
            // Some apps use a single number, but only trust one right after the text.
            if (WholeVersion().Match(nearby) is { Success: true } whole) return whole.Groups[1].Value;
        }
        return null;
    }

    private static string FindLink(string html, Uri address, string link)
    {
        if (Uri.TryCreate(link, UriKind.Absolute, out var full) && full.Scheme is "http" or "https")
            return RequireHttps(full);

        // Links can be in the page itself or in data used by its scripts, where slashes may be escaped.
        var source = html.Replace(@"\/", "/").Replace(@"\u002F", "/", StringComparison.OrdinalIgnoreCase);
        var installers = LinkTargets().Matches(source).Select(m => m.Groups[1].Value)
            .Concat(InstallerAddresses().Matches(source).Select(m => m.Value))
            .Select(l => Uri.TryCreate(address, WebUtility.HtmlDecode(l), out var uri) ? uri : null)
            .OfType<Uri>().Where(uri => InstallerType.IsSupported(uri.AbsolutePath))
            .DistinctBy(uri => uri.AbsoluteUri).ToList();
        var match = installers.FirstOrDefault(uri =>
            uri.AbsoluteUri.Contains(link, StringComparison.OrdinalIgnoreCase)
            || Uri.UnescapeDataString(uri.AbsoluteUri).Contains(link, StringComparison.OrdinalIgnoreCase));
        if (match is not null) return RequireHttps(match);

        throw new WebRuleException(installers.Count == 0
            ? "Couldn't find any MSI or EXE links on the page. You can enter the full download address instead."
            : $"No download link contains \"{link}\". The page links to: "
              + string.Join(", ", installers.Take(5).Select(uri => uri.Segments[^1])) + ".");
    }

    /// <summary>These downloads have no published hash, so the connection has to be secure.</summary>
    private static string RequireHttps(Uri uri) => uri.Scheme == "https"
        ? uri.AbsoluteUri
        : throw new WebRuleException($"The download link isn't secure (HTTPS): {uri}");

    [GeneratedRegex(@"<(script|style|head)\b.*?</\1\s*>|<!--.*?-->", RegexOptions.IgnoreCase | RegexOptions.Singleline, 5000)]
    private static partial Regex Hidden();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"[0-9]+(\.[0-9]+)+")]
    private static partial Regex DottedVersion();

    [GeneratedRegex(@"^\W{0,5}v?([0-9]+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WholeVersion();

    [GeneratedRegex("""href\s*=\s*["']([^"']+)""", RegexOptions.IgnoreCase)]
    private static partial Regex LinkTargets();

    [GeneratedRegex("""https?://[^\s"'<>\\]+?\.(msi|exe)\b(\?[^\s"'<>\\]*)?""", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerAddresses();
}

/// <summary>Downloads pages and applies rules to them.</summary>
public sealed class WebChecker(HttpMessageHandler? handler = null)
{
    private const int MaxPageSize = 20 * 1024 * 1024;
    private readonly HttpClient _http = CreateClient(handler);

    /// <returns>What's wrong with the rule, or null if it can be tried.</returns>
    public static string? GetProblem(WebRule rule) =>
        !Uri.TryCreate(rule.PageUrl, UriKind.Absolute, out var url) || url.Scheme != "https"
            ? "Enter a page address that starts with https://."
            : rule.TextBefore.Trim() == "" ? "Enter the text that comes just before the version number."
            : rule.Link.Trim() == "" ? "Enter part of the download link, such as x64.msi."
            : null;

    /// <exception cref="CatalogException">The page couldn't be read, or didn't match the rule.</exception>
    public async Task<WebResult> CheckAsync(WebRule rule, CancellationToken cancel = default)
    {
        try
        {
            if (GetProblem(rule) is { } problem) throw new WebRuleException(problem);
            using var response = await _http.GetAsync(rule.PageUrl, cancel);
            response.EnsureSuccessStatusCode();
            var html = await response.Content.ReadAsStringAsync(cancel);
            // Links are relative to where we ended up, which may not be the address we asked for.
            var address = response.RequestMessage?.RequestUri ?? new Uri(rule.PageUrl);
            return await Task.Run(() => WebPage.Read(html, address, rule), cancel);
        }
        catch (WebRuleException ex)
        {
            throw new CatalogException(ex.Message, ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or RegexMatchTimeoutException
                                   || (ex is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            var reason = ex is OperationCanceledException ? "It took too long." : WingetCatalog.Describe(ex);
            throw new CatalogException($"Couldn't read the page: {reason}", ex);
        }
    }

    private static HttpClient CreateClient(HttpMessageHandler? handler)
    {
        var client = WingetCatalog.CreateClient(handler);
        client.Timeout = TimeSpan.FromSeconds(30);
        client.MaxResponseContentBufferSize = MaxPageSize;
        return client;
    }
}
