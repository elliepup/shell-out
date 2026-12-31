using System.Windows;
using Microsoft.Win32;

namespace shell_out;

/// <summary>Picks the app's colors: light, dark, or high contrast.</summary>
public static class Theme
{
    private static ResourceDictionary? _colors;
    private static Appearance _appearance;

    /// <summary>Applies a choice now, and keeps up with changes to Windows settings.</summary>
    public static void Follow(Application app, Appearance appearance)
    {
        Choose(app, appearance);
        SystemEvents.UserPreferenceChanged += (_, _) => app.Dispatcher.BeginInvoke(() => Use(app, GetName()));
    }

    public static void Choose(Application app, Appearance appearance)
    {
        _appearance = appearance;
        // Covers what our own styles don't, such as the calendar and tooltips.
        app.ThemeMode = appearance switch
        {
            Appearance.Light => ThemeMode.Light,
            Appearance.Dark => ThemeMode.Dark,
            _ => ThemeMode.System
        };
        Use(app, GetName());
    }

    /// <param name="name">Light, Dark, or HighContrast.</param>
    public static void Use(Application app, string name)
    {
        var source = new Uri($"/{typeof(Theme).Assembly.GetName().Name};component/Themes/{name}.xaml", UriKind.Relative);
        if (_colors?.Source == source) return;
        var colors = new ResourceDictionary { Source = source };
        var merged = app.Resources.MergedDictionaries;
        // Added before the old one goes, so nothing is ever without a color.
        merged.Add(colors);
        if (_colors is not null) merged.Remove(_colors);
        _colors = colors;
    }

    /// <summary>High contrast wins, because people who turn it on need it.</summary>
    private static string GetName() =>
        SystemParameters.HighContrast ? "HighContrast"
        : _appearance != Appearance.System ? _appearance.ToString()
        : Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0 ? "Dark" : "Light";
}
