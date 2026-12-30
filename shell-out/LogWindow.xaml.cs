using System.IO;
using System.Windows;
using System.Windows.Input;

namespace shell_out;

/// <summary>
/// Shows an install log. Built in because opening the default app for .log files
/// can be denied when this app runs under a separate admin account.
/// </summary>
public partial class LogWindow : Window
{
    /// <exception cref="IOException">The log can't be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The log can't be read.</exception>
    public LogWindow(string path)
    {
        InitializeComponent();
        PathText.Text = path;
        LogText.Text = File.ReadAllText(path);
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
