using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using ShellOut.Core;

namespace shell_out;

/// <summary>
/// Edits the page a package checks for updates. If the dialog returns true, <see cref="Rule"/> holds a rule
/// that was tested, or null to stop using a page.
/// </summary>
public partial class WebRuleWindow : AppWindow
{
    private readonly ServerClient _server;
    private readonly CancellationTokenSource _cancel = new();

    public WebRuleWindow(WebRule? rule, ServerClient server)
    {
        InitializeComponent();
        _server = server;
        (PageBox.Text, BeforeBox.Text, LinkBox.Text) = (rule?.PageUrl ?? "https://", rule?.TextBefore ?? "", rule?.Link ?? "");
        RemoveButton.Visibility = rule is null ? Visibility.Hidden : Visibility.Visible;
        PageBox.CaretIndex = PageBox.Text.Length;
    }

    public WebRule? Rule { get; private set; }

    /// <summary>The version found when the rule was tested.</summary>
    public string Version { get; private set; } = "";

    private void OnChanged(object sender, TextChangedEventArgs e) => SaveButton.IsEnabled = false;

    private async void OnTest(object sender, RoutedEventArgs e)
    {
        var rule = new WebRule(PageBox.Text.Trim(), BeforeBox.Text.Trim(), LinkBox.Text.Trim());
        if (WebChecker.GetProblem(rule) is { } problem)
        {
            ShowResult(problem);
            return;
        }

        Fields.IsEnabled = TestButton.IsEnabled = SaveButton.IsEnabled = false;
        ShowResult("Reading the page…");
        try
        {
            var result = await _server.TestWebRuleAsync(rule, _cancel.Token);
            (Rule, Version) = (rule, result.Version);
            ShowResult($"Found version {result.Version}\nDownload: {result.DownloadUrl}");
            SaveButton.IsEnabled = true;
        }
        catch (ServerException ex)
        {
            ShowResult(ex.Message);
        }
        catch (OperationCanceledException)
        {
            return; // The window was closed.
        }
        Fields.IsEnabled = TestButton.IsEnabled = true;
    }

    private void OnSave(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        (Rule, Version) = (null, "");
        DialogResult = true;
    }

    private void ShowResult(string text)
    {
        ResultText.Text = text;
        UIElementAutomationPeer.CreatePeerForElement(ResultText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void OnClosed(object? sender, EventArgs e) => _cancel.Cancel();
}
