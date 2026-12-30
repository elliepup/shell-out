using System.Windows;
using System.Windows.Input;

namespace shell_out;

/// <summary>
/// Shows a log, or other long text. Built in because opening the default app for .log files
/// can be denied when this app runs under a separate admin account.
/// </summary>
public partial class LogWindow : AppWindow
{
    /// <param name="source">Where the text is from, such as the log's path on the server.</param>
    public LogWindow(string source, string text)
    {
        InitializeComponent();
        PathText.Text = source;
        LogText.Text = text;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Loaded += (_, _) => ShowFailure();
    }

    /// <summary>Windows Installer writes "Return value 3" just after the step that failed.</summary>
    private void ShowFailure()
    {
        LogText.Focus();
        var index = LogText.Text.IndexOf("Return value 3", StringComparison.OrdinalIgnoreCase);
        if (index < 0) return;
        LogText.Select(index, "Return value 3".Length);
        // The cause is usually logged just above, so keep some earlier lines in view.
        LogText.ScrollToLine(Math.Max(0, LogText.GetLineIndexFromCharacterIndex(index) - 12));
    }
}
