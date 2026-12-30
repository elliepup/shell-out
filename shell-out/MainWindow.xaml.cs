using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace shell_out;

public partial class MainWindow : Window
{
    private readonly MainViewModel _model;

    public MainWindow()
    {
        InitializeComponent();
        _model = (MainViewModel)DataContext;
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Outcome)) ShowResult(_model.Outcome != Outcome.None);
        };
    }

    private async void OnDeploy(object sender, RoutedEventArgs e) => await _model.DeployAsync();

    private void OnCancel(object sender, RoutedEventArgs e) => _model.Cancel();

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Windows Installer packages (*.msi)|*.msi" };
        if (dialog.ShowDialog(this) == true) UseInstaller(dialog.FileName);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = DroppedMsi(e) is null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (DroppedMsi(e) is { } path) UseInstaller(path);
    }

    private string? DroppedMsi(DragEventArgs e) =>
        _model.IsIdle && e.Data.GetData(DataFormats.FileDrop) is string[] and [var path]
        && path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ? path : null;

    private void UseInstaller(string path)
    {
        _model.MsiPath = path;
        ComputerBox.Focus();
    }

    private void OnOpenLog(object sender, RoutedEventArgs e)
    {
        if (_model.LogPath is not { } path) return;
        try
        {
            new LogWindow(path) { Owner = this }.Show();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Couldn't open the log: {ex.Message}", Title,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_model.IsRunning) return;
        var answer = MessageBox.Show(this,
            "A deployment is still running. If you close now, you won't see its result, " +
            "and temporary files may be left on the other PC.\n\nClose anyway?",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        e.Cancel = answer != MessageBoxResult.Yes;
    }

    /// <summary>Fades the result in with a slight rise. Hides it instantly when a new deployment starts.</summary>
    private void ShowResult(bool visible)
    {
        var shift = (TranslateTransform)ResultPanel.RenderTransform;
        ResultPanel.BeginAnimation(OpacityProperty, null);
        shift.BeginAnimation(TranslateTransform.YProperty, null);
        ResultPanel.Opacity = visible ? 1 : 0;
        if (!visible) return;

        ResultPanel.BeginAnimation(OpacityProperty, EaseOut(from: 0, to: 1));
        // With animations turned off in Windows, keep the gentle fade but skip the movement.
        if (SystemParameters.ClientAreaAnimation)
            shift.BeginAnimation(TranslateTransform.YProperty, EaseOut(from: 6, to: 0));

        UIElementAutomationPeer.CreatePeerForElement(ResultText)
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private static DoubleAnimationUsingKeyFrames EaseOut(double from, double to) => new()
    {
        KeyFrames =
        {
            new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)),
            new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(200)),
                new KeySpline(0.23, 1, 0.32, 1))
        }
    };
}
