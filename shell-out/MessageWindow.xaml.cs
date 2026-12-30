using System.Windows;

namespace shell_out;

/// <summary>A short message or question.</summary>
public partial class MessageWindow : AppWindow
{
    private MessageWindow(Window owner, string title, string message, string action, bool isQuestion)
    {
        InitializeComponent();
        (Owner, Title, MessageText.Text, ActionButton.Content) = (owner, title, message, action);
        if (isQuestion)
        {
            ActionButton.Style = (Style)FindResource("DangerButton");
            // Enter does the safe thing.
            CancelButton.IsDefault = true;
            CancelButton.Focus();
        }
        else
        {
            CancelButton.Visibility = Visibility.Collapsed;
            (ActionButton.IsDefault, ActionButton.IsCancel) = (true, true);
            ActionButton.Focus();
        }
    }

    public static void Tell(Window owner, string title, string message) =>
        new MessageWindow(owner, title, message, "OK", isQuestion: false).ShowDialog();

    /// <param name="action">What the button that goes ahead says.</param>
    /// <returns>Whether to go ahead.</returns>
    public static bool Ask(Window owner, string title, string message, string action) =>
        new MessageWindow(owner, title, message, action, isQuestion: true).ShowDialog() == true;

    private void OnAction(object sender, RoutedEventArgs e) => DialogResult = true;
}
