using System.Windows;
using Microsoft.Win32;

namespace shell_out;

/// <summary>Picks the colors that match Windows: light, dark, or high contrast.</summary>
public static class Theme
{
    private static ResourceDictionary? _colors;

    /// <summary>Matches Windows now and whenever its settings change.</summary>
    public static void Follow(Application app)
    {
        Use(app, NameFromWindows());
        SystemEvents.UserPreferenceChanged += (_, _) => app.Dispatcher.BeginInvoke(() => Use(app, NameFromWindows()));
    }

    /// <param name="name">Light, Dark, or HighContrast.</param>
    public static void Use(Application app, string name)
    {
        var source = new Uri($"/shell-out;component/Themes/{name}.xaml", UriKind.Relative);
        if (_colors?.Source == source) return;
        var colors = new ResourceDictionary { Source = source };
        var merged = app.Resources.MergedDictionaries;
        // Added before the old one goes, so nothing is ever without a color.
        merged.Add(colors);
        if (_colors is not null) merged.Remove(_colors);
        _colors = colors;
    }

    private static string NameFromWindows() =>
        SystemParameters.HighContrast ? "HighContrast"
        : Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0 ? "Dark" : "Light";
}
