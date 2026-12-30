using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using ShellOut.Core;

namespace shell_out;

/// <summary>Adds or edits a check. <see cref="Check"/> holds the result if the dialog returns true.</summary>
public partial class CheckWindow : AppWindow
{
    // The lists in the XAML are in the same order as the enums they set.
    public CheckWindow(Check check)
    {
        InitializeComponent();
        Check = check;
        PhaseBox.SelectedIndex = (int)check.Phase;
        KindBox.SelectedIndex = (int)check.Kind;
        TestBox.SelectedIndex = (int)check.Test;
        (PathBox.Text, ValueNameBox.Text, ExpectedBox.Text) = (check.Path, check.ValueName, check.Expected);
    }

    public Check Check { get; private set; }

    private Check Current
    {
        get
        {
            var check = new Check
            {
                Phase = (CheckPhase)PhaseBox.SelectedIndex,
                Kind = (CheckKind)KindBox.SelectedIndex,
                Test = (CheckTest)TestBox.SelectedIndex,
                Path = PathBox.Text.Trim().Trim('"').TrimEnd('\\'),
            };
            return check with
            {
                ValueName = check.Kind == CheckKind.Registry ? ValueNameBox.Text.Trim() : "",
                Expected = check.NeedsExpected ? ExpectedBox.Text.Trim() : ""
            };
        }
    }

    private void OnChoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KindBox.SelectedIndex < 0 || TestBox.SelectedIndex < 0) return; // Still loading.
        var isRegistry = Current.Kind == CheckKind.Registry;
        PathLabel.Content = isRegistry ? "Registry _key" : "_Path";
        PathHint.Text = isRegistry
            ? @"For example: HKLM\SOFTWARE\VideoLAN\VLC"
            : @"For example: %ProgramFiles%\VideoLAN\VLC\vlc.exe";
        EqualToItem.Content = isRegistry ? "Is exactly" : "Is version";
        ValueNameBox.IsEnabled = isRegistry;
        ExpectedBox.IsEnabled = Current.NeedsExpected;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var check = Current;
        if (check.GetProblem() is { } problem)
        {
            ErrorText.Text = problem;
            UIElementAutomationPeer.CreatePeerForElement(ErrorText)
                ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            return;
        }
        Check = check;
        DialogResult = true;
    }
}
