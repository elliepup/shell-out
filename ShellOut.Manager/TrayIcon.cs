using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace ShellOut.Manager;

/// <summary>Shows whether the server is running, with a menu. Runs without administrator rights, and asks for them when needed.</summary>
internal sealed class TrayIcon : IDisposable
{
    private const string SettingKey = @"HKEY_LOCAL_MACHINE\SOFTWARE\Shell Out Server", SettingName = "HideTrayIcon";
    private const int WmClose = 0x10, WmEndSession = 0x16;

    private readonly Application _app;
    private readonly Forms.NotifyIcon _icon = new();
    // Windows only closes a menu when something else is clicked if one of our windows was in front. It also gets the
    // message that the installer sends to close us.
    private readonly HwndSource _window;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly Icon _running, _stopped;
    private ServiceControllerStatus? _state;
    private bool _isBusy;

    public TrayIcon(Application app)
    {
        _app = app;
        using (var file = Application.GetResourceStream(new("/ShellOut.Manager;component/Assets/logo.ico", UriKind.Relative)).Stream)
            _running = new(file, Forms.SystemInformation.SmallIconSize);
        _stopped = AddDot(_running);
        _window = new(new HwndSourceParameters("Shell Out Server icon") { Width = 0, Height = 0, WindowStyle = 0 });
        _window.AddHook(OnMessage);
        _icon.MouseUp += (_, _) => ShowMenu();
        _timer.Tick += (_, _) => Update();
        _timer.Start();
        Update();
        _icon.Visible = true;
    }

    /// <summary>Only administrators can use it, and they can turn it off in the control panel.</summary>
    public static bool IsWanted => IsOn && IsAdministrator();

    public static bool IsOn
    {
        get => Registry.GetValue(SettingKey, SettingName, 0) is not 1;
        set => Registry.SetValue(SettingKey, SettingName, value ? 0 : 1, RegistryValueKind.DWord);
    }

    /// <summary>Starts it if it's on and isn't there, such as after an update. Asks Explorer, which doesn't run as administrator.</summary>
    public static void Start()
    {
        var shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "Shell Out Server.lnk");
        if (!IsOn || !File.Exists(shortcut)) return;
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{shortcut}\""))?.Dispose();
        }
        catch (Win32Exception)
        {
            // It starts at the next sign-in.
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _icon.Dispose();
        _window.Dispose();
        _running.Dispose();
        _stopped.Dispose();
    }

    private void Update()
    {
        if (!IsOn)
        {
            _app.Shutdown();
            return;
        }
        var state = ServiceStatus.ReadState();
        if (state == _state && _icon.Icon is not null) return;
        _state = state;
        _icon.Icon = state == ServiceControllerStatus.Running ? _running : _stopped;
        _icon.Text = $"Shell Out Server: {Describe().ToLowerInvariant()}";
    }

    private string Describe() => new ServiceStatus(_state, "", null).Describe();

    private void ShowMenu()
    {
        Update();
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint, FontSize = 13 };
        menu.Items.Add(new MenuItem { Header = $"Server: {Describe().ToLowerInvariant()}", IsEnabled = false });
        menu.Items.Add(new Separator());
        Add("_Control panel…", ServerProgram.OpenPanel);
        if (_state is not null && !_isBusy)
            Add(_state == ServiceControllerStatus.Stopped ? "_Start server…" : "_Restart server…", RestartAsync);
        menu.Items.Add(new Separator());
        Add("E_xit", _app.Shutdown);
        SetForegroundWindow(_window.Handle);
        menu.IsOpen = true;

        void Add(string text, Action action)
        {
            var item = new MenuItem { Header = text };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
    }

    private async void RestartAsync()
    {
        var isStart = _state == ServiceControllerStatus.Stopped;
        if (!isStart && MessageBox.Show("Deployments that are running now are cancelled.", "Restart the Shell Out server?",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        _isBusy = true;
        if (!await ServerProgram.RunElevatedAsync(isStart ? "start" : "restart"))
            _icon.ShowBalloonTip(10_000, "The server didn't start", "Open the control panel, or look in Event Viewer.", Forms.ToolTipIcon.Error);
        _isBusy = false;
        Update();
    }

    private nint OnMessage(nint window, int message, nint w, nint l, ref bool handled)
    {
        if (message is WmClose or WmEndSession) _app.Shutdown();
        return 0;
    }

    /// <summary>Without elevation, Windows turns this group off, but still lists it.</summary>
    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.Claims.Any(c => c.Value == "S-1-5-32-544");
    }

    private static Icon AddDot(Icon icon)
    {
        using var bitmap = icon.ToBitmap();
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var size = bitmap.Width / 2f;
            graphics.FillEllipse(Brushes.White, size - 1, size - 1, size + 1, size + 1);
            graphics.FillEllipse(Brushes.Firebrick, size, size, size - 1, size - 1);
        }
        // Copied, because the icon doesn't free the handle it's made from.
        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    [DllImport("user32")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32")]
    private static extern bool DestroyIcon(nint icon);
}
