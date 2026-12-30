using System.IO;
using System.Text.Json;
using ShellOut.Core;

namespace shell_out;

/// <summary>The app's colors. System matches Windows.</summary>
public enum Appearance { System, Light, Dark }

/// <summary>Choices saved for the current user.</summary>
/// <param name="Server">The PC the server is on, or blank for this one.</param>
/// <param name="CollapsedGroups">Groups that are closed in the list on the Deploy page.</param>
public sealed record AppSettings(string Server = "", Appearance Appearance = Appearance.System, string[]? CollapsedGroups = null)
{
    public static string DefaultPath => Path.Combine(DataFolder.ForCurrentUser.Root, "app.json");

    /// <summary>Uses the defaults if there are no settings, or they can't be read.</summary>
    public static AppSettings Read(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), ServerApi.Json) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    /// <exception cref="IOException"/>
    /// <exception cref="UnauthorizedAccessException"/>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, ServerApi.Json));
    }
}
