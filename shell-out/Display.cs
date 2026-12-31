using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace shell_out;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Notify(name);
    }

    protected void Notify(string? name) => PropertyChanged?.Invoke(this, new(name));
}

/// <summary>Words dates and accounts the way people say them.</summary>
public static class Friendly
{
    public static string Date(DateTimeOffset at)
    {
        var date = at.LocalDateTime;
        var day = (date.Date - DateTime.Today).Days switch
        {
            0 => "Today",
            1 => "Tomorrow",
            -1 => "Yesterday",
            _ => date.ToString(date.Year == DateTime.Today.Year ? "MMM d" : "MMM d, yyyy")
        };
        return $"{day}, {date:t}";
    }

    /// <summary>For a heading above everything from that day.</summary>
    public static string Day(DateTimeOffset at)
    {
        var date = at.LocalDateTime.Date;
        return (DateTime.Today - date).Days switch
        {
            0 => "Today",
            1 => "Yesterday",
            _ => date.ToString(date.Year == DateTime.Today.Year ? "dddd, MMMM d" : "MMMM d, yyyy")
        };
    }

    public static string Count(int computers) => computers == 1 ? "1 PC" : $"{computers:N0} PCs";

    public static string Time(DateTimeOffset at) => at.LocalDateTime.ToString("t");

    public static string ExactDate(DateTimeOffset at) => at.LocalDateTime.ToString("f");

    /// <summary>Leaves out the domain.</summary>
    public static string Account(string account) => account[(account.LastIndexOf('\\') + 1)..];
}
