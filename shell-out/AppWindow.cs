using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace shell_out;

/// <summary>A window that draws its own title bar. Its style provides the buttons.</summary>
public class AppWindow : Window
{
    public AppWindow()
    {
        Handle(SystemCommands.CloseWindowCommand, SystemCommands.CloseWindow);
        Handle(SystemCommands.MinimizeWindowCommand, SystemCommands.MinimizeWindow);
        Handle(SystemCommands.MaximizeWindowCommand, SystemCommands.MaximizeWindow);
        Handle(SystemCommands.RestoreWindowCommand, SystemCommands.RestoreWindow);
    }

    private void Handle(ICommand command, Action<Window> action) =>
        CommandBindings.Add(new(command, (_, _) => action(this)));

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Windows 11 only rounds windows with a standard title bar unless asked. Windows 10 ignores this.
        var round = 2;
        _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, sizeof(int));
        // Without this, a window sized to its content leaves room for the title bar it doesn't have.
        if (SizeToContent != SizeToContent.Manual) InvalidateMeasure();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
