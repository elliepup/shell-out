using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using shell_out;

namespace ShellOut.Manager;

/// <summary>Changes the account that the server runs as and deploys with.</summary>
public partial class AccountWindow : AppWindow
{
    private readonly ControlModel _model;
    private bool _isSaving;

    public AccountWindow(ControlModel model)
    {
        InitializeComponent();
        _model = model;
        if (!model.Status.IsLocalSystem) AccountBox.Text = model.Status.Account;
        AccountChoice.IsChecked = true;
        Loaded += (_, _) => (AccountBox.Text == "" ? AccountBox : (Control)PasswordBox).Focus();
    }

    private bool IsSystem => SystemChoice.IsChecked == true;

    private void OnKindChosen(object sender, RoutedEventArgs e)
    {
        AccountPanel.Visibility = IsSystem ? Visibility.Hidden : Visibility.Visible;
        SystemText.Visibility = IsSystem ? Visibility.Visible : Visibility.Hidden;
        OnChanged(sender, e);
    }

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        if (SaveButton is null) return; // Still loading.
        SaveButton.IsEnabled = IsSystem || AccountBox.Text.Trim() != "";
        Show("", "Bad");
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        _isSaving = true;
        Fields.IsEnabled = SaveButton.IsEnabled = CancelButton.IsEnabled = false;
        Show("Checking the account and restarting the server…", "TextSecondary");
        var result = await _model.RunAsync("Restarting…", ["account", IsSystem ? "system" : AccountBox.Text.Trim()], IsSystem ? null : PasswordBox.Password);
        _isSaving = false;
        if (result.Succeeded)
        {
            DialogResult = true;
            return;
        }
        Fields.IsEnabled = SaveButton.IsEnabled = CancelButton.IsEnabled = true;
        Show(result.Output, "Bad");
        if (!IsSystem) PasswordBox.Focus();
    }

    private void Show(string text, string color)
    {
        ErrorText.Text = text;
        ErrorText.SetResourceReference(TextBlock.ForegroundProperty, color);
    }

    /// <summary>Stopping halfway isn't possible, so wait for the answer.</summary>
    private void OnClosing(object? sender, CancelEventArgs e) => e.Cancel = _isSaving;
}
