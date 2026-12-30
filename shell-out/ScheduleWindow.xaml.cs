using System.Windows;
using ShellOut.Core;

namespace shell_out;

/// <summary>Chooses when to deploy a package or sequence. The schedule has been saved if the dialog returns true.</summary>
public partial class ScheduleWindow : AppWindow
{
    private readonly ServerClient _server;
    private readonly ItemRow _item;
    private readonly string[] _computers;
    private readonly ComputerGroup[] _groups;
    private readonly bool _force;

    private sealed record RetryChoice(string Text, int Minutes);

    public ScheduleWindow(ItemRow item, string[] computers, ComputerGroup[] groups, bool force, ServerClient server)
    {
        InitializeComponent();
        (_item, _computers, _groups, _force, _server) = (item, computers, groups, force, server);
        var count = computers.Concat(groups.SelectMany(g => g.Computers)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Title = groups.Length > 0 ? $"Schedule {item.Name}" : $"Deploy {item.Name} to {Friendly.Count(count)}";
        ComputersText.Text = string.Join(", ", groups.Select(g => g.Name).Concat(computers))
            + (groups.Length > 0 ? $"\n{Friendly.Count(count)} now. The PCs in a group are looked up when the deployment starts." : "") + (force ? "\nReinstalls packages on PCs that already have them." : "");
        RetryList.ItemsSource = new RetryChoice[]
        {
            new("Skip it", 0), new("Keep trying for 1 hour", 60), new("Keep trying for 4 hours", 240),
            new("Keep trying for 8 hours", 480), new("Keep trying for 1 day", 1440), new("Keep trying for 3 days", 4320)
        };
        RetryList.SelectedIndex = 2;

        var start = DateTime.Today.AddHours(2);
        if (start <= DateTime.Now) start = start.AddDays(1);
        (DateBox.SelectedDate, TimeBox.Text) = (start.Date, start.ToShortTimeString());
        TimeBox.SelectAll();
    }

    /// <summary>The chosen time, or null if it can't be used.</summary>
    private DateTime? Start
    {
        get
        {
            if (DateBox.SelectedDate is not { } date || !TimeOnly.TryParse(TimeBox.Text, out var time)) return null;
            var start = date.Date + time.ToTimeSpan();
            // Clocks skip an hour in spring, so some times don't exist.
            return TimeZoneInfo.Local.IsInvalidTime(start) ? null : start;
        }
    }

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        if (RetryList.SelectedItem is not RetryChoice retry) return; // Still loading.
        ErrorText.Text = "";
        SaveButton.IsEnabled = Start > DateTime.Now;
        // Spelled out, because it's easy to pick the wrong day for a time after midnight.
        WhenText.Text = Start is not { } start ? "Enter a time, such as 2:00 AM."
            : start <= DateTime.Now ? "That time has already passed."
            : $"Starts {start:dddd, MMMM d} at {start:t}, {Describe(start - DateTime.Now)} from now.";
        RetryText.Text = Start is not { } from || retry.Minutes == 0
            ? "PCs that are off show as failed in History."
            : "Checks every 10 minutes and installs once the PC is on. "
              + $"Gives up on {from.AddMinutes(retry.Minutes):dddd} at {from.AddMinutes(retry.Minutes):t}.";
    }

    private static string Describe(TimeSpan wait) => wait switch
    {
        { TotalMinutes: < 1.5 } => "1 minute",
        { TotalMinutes: < 90 } => $"{wait.TotalMinutes:0} minutes",
        { TotalHours: < 48 } => $"{wait.TotalHours:0} hours",
        _ => $"{wait.TotalDays:0} days"
    };

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (Start is not { } start || RetryList.SelectedItem is not RetryChoice retry) return;
        SaveButton.IsEnabled = false;
        try
        {
            await _server.AddScheduleAsync(new(_item.Id, _computers, _force, new DateTimeOffset(start), retry.Minutes, _item.ItemKind,
                [.. _groups.Select(g => g.Id)]));
            if (IsVisible) DialogResult = true;
        }
        catch (ServerException ex)
        {
            ErrorText.Text = ex.Message;
            SaveButton.IsEnabled = true;
        }
    }
}
