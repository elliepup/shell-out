using System.Globalization;
using System.Windows;
using System.Windows.Controls.Primitives;
using ShellOut.Core;

namespace shell_out;

/// <summary>Chooses when to deploy a package or sequence, or changes that later. The schedule has been saved if the dialog returns true.</summary>
public partial class ScheduleWindow : AppWindow
{
    private readonly ServerClient _server;
    private readonly long _itemId;
    private readonly ItemKind _itemKind;
    private readonly string[] _computers = [];
    private readonly ComputerGroup[] _groups = [];
    private readonly bool _force;
    /// <summary>What's being changed, or null for a new one.</summary>
    private readonly Schedule? _original;
    private readonly ComputerGroupRow[] _groupRows = [];
    /// <summary>Stays the same when someone in another time zone changes a weekly schedule.</summary>
    private readonly TimeZoneInfo _zone = TimeZoneInfo.Local;

    private sealed record RetryChoice(string Text, int Minutes);

    public ScheduleWindow(ItemRow item, string[] computers, ComputerGroup[] groups, bool force, ServerClient server)
        : this(server, item.Id, item.ItemKind)
    {
        (_computers, _groups, _force) = (computers, groups, force);
        var count = computers.Concat(groups.SelectMany(g => g.Computers)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Title = groups.Length > 0 ? $"Schedule {item.Name}" : $"Deploy {item.Name} to {Friendly.Count(count)}";
        ComputersText.Text = string.Join(", ", groups.Select(g => g.Name).Concat(computers))
            + (groups.Length > 0 ? $"\n{Friendly.Count(count)} now. The PCs in a group are looked up when the deployment starts." : "") + (force ? "\nReinstalls packages on PCs that already have them." : "");
        var start = DateTime.Today.AddHours(2);
        if (start <= DateTime.Now) start = start.AddDays(1);
        (DateBox.SelectedDate, TimeBox.Text) = (start.Date, start.ToShortTimeString());
        TimeBox.SelectAll();
    }

    /// <summary>Changes a schedule that hasn't started.</summary>
    /// <param name="groups">All the groups to choose from.</param>
    public ScheduleWindow(Schedule schedule, IEnumerable<ComputerGroup> groups, ServerClient server)
        : this(server, schedule.ItemId, schedule.Kind)
    {
        _original = schedule;
        Title = $"Edit the schedule for {schedule.Name}";
        Width = 784;
        ComputersText.Visibility = Visibility.Collapsed;
        RepeatChoices.Margin = default;
        PcsPanel.Visibility = Visibility.Visible;
        ComputersBox.Text = string.Join(Environment.NewLine, schedule.Computers);
        _groupRows = [.. groups.Select(g => new ComputerGroupRow(g, schedule.GroupIds.Contains(g.Id), () => OnChanged(this, new())))];
        GroupList.ItemsSource = _groupRows;
        if (_groupRows.Length == 0) GroupsPanel.Visibility = Visibility.Collapsed;
        ForceBox.IsChecked = schedule.Force;
        SaveButton.Content = "_Save";

        var choices = (RetryChoice[])RetryList.ItemsSource;
        if (choices.All(c => c.Minutes != schedule.RetryMinutes))
            RetryList.ItemsSource = choices = [.. choices, new($"Keep trying for {schedule.RetryMinutes} minutes", schedule.RetryMinutes)];
        RetryList.SelectedItem = choices.First(c => c.Minutes == schedule.RetryMinutes);

        var start = schedule.StartAt.LocalDateTime;
        if (schedule.Repeat is { } repeat)
        {
            _zone = TimeZoneInfo.FindSystemTimeZoneById(repeat.TimeZone);
            foreach (var button in DayButtons.Children.OfType<ToggleButton>()) button.IsChecked = repeat.Days.Contains((DayOfWeek)button.Tag);
            WeeklyChoice.IsChecked = true;
        }
        (DateBox.SelectedDate, TimeBox.Text) = (start.Date, schedule.Repeat?.Time.ToShortTimeString() ?? start.ToShortTimeString());
        TimeBox.SelectAll();
        OnChanged(this, new());
    }

    private ScheduleWindow(ServerClient server, long itemId, ItemKind itemKind)
    {
        InitializeComponent();
        (_server, _itemId, _itemKind) = (server, itemId, itemKind);
        RetryList.ItemsSource = new RetryChoice[]
        {
            new("Skip it", 0), new("Keep trying for 1 hour", 60), new("Keep trying for 4 hours", 240),
            new("Keep trying for 8 hours", 480), new("Keep trying for 1 day", 1440), new("Keep trying for 3 days", 4320)
        };
        RetryList.SelectedIndex = 2;
        var names = CultureInfo.CurrentCulture.DateTimeFormat;
        for (var i = 0; i < 7; i++)
        {
            var day = (DayOfWeek)(((int)names.FirstDayOfWeek + i) % 7);
            var button = new ToggleButton { Tag = day, Content = names.GetAbbreviatedDayName(day), Style = (Style)FindResource("DayButton") };
            System.Windows.Automation.AutomationProperties.SetName(button, names.GetDayName(day));
            button.Click += OnChanged;
            DayButtons.Children.Add(button);
        }
    }

    private string[] Computers => _original is null ? _computers : BatchDeployer.ParseComputers(ComputersBox.Text);
    private long[] GroupIds => _original is null ? [.. _groups.Select(g => g.Id)] : [.. _groupRows.Where(r => r.IsChosen).Select(r => r.Group.Id)];

    /// <summary>The chosen days, or null if it only runs once.</summary>
    private WeeklyRepeat? Repeat => WeeklyChoice.IsChecked == true && TimeOnly.TryParse(TimeBox.Text, out var time)
        ? new([.. DayButtons.Children.OfType<ToggleButton>().Where(b => b.IsChecked == true).Select(b => (DayOfWeek)b.Tag)],
            time, _zone.Id)
        : null;

    /// <summary>When it first starts, or null if what's chosen can't be used.</summary>
    private DateTime? Start
    {
        get
        {
            if (DateBox.SelectedDate is not { } date || !TimeOnly.TryParse(TimeBox.Text, out var time)) return null;
            if (Repeat is { } repeat)
            {
                if (repeat.GetProblem() is not null) return null;
                // The date is the earliest it can be, so it doesn't have to be one of the days.
                var from = date.Date > DateTime.Now ? date.Date.AddTicks(-1) : DateTime.Now;
                return repeat.GetNext(new DateTimeOffset(from)).LocalDateTime;
            }
            var start = date.Date + time.ToTimeSpan();
            // Clocks skip an hour in spring, so some times don't exist.
            return TimeZoneInfo.Local.IsInvalidTime(start) ? null : start;
        }
    }

    private void OnRepeatChosen(object sender, RoutedEventArgs e)
    {
        if (DayButtons is null || DayButtons.Children.Count == 0) return; // Still loading.
        var isWeekly = WeeklyChoice.IsChecked == true;
        var days = DayButtons.Children.OfType<ToggleButton>().ToArray();
        if (isWeekly && days.All(d => d.IsChecked != true) && DateBox.SelectedDate is { } date)
            days.First(d => (DayOfWeek)d.Tag == date.DayOfWeek).IsChecked = true;
        DaysPanel.Visibility = isWeekly ? Visibility.Visible : Visibility.Collapsed;
        DateLabel.Content = isWeekly ? "Starting _on or after" : "_Date";
        OnChanged(sender, e);
    }

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        if (RetryList.SelectedItem is not RetryChoice retry) return; // Still loading.
        ErrorText.Text = "";
        var hasPcs = Computers.Length > 0 || GroupIds.Length > 0;
        SaveButton.IsEnabled = Start > DateTime.Now && hasPcs;
        if (!hasPcs) ErrorText.Text = "Enter at least one computer or choose a group.";
        // Spelled out, because it's easy to pick the wrong day for a time after midnight.
        WhenText.Text = Repeat is { Days.Length: 0 } ? "Choose at least one day."
            : Start is not { } start ? "Enter a time, such as 2:00 AM."
            : start <= DateTime.Now ? "That time has already passed."
            : Repeat is { } repeat ? $"Starts {repeat.Describe()}{(_zone.Id == TimeZoneInfo.Local.Id ? "" : $" ({_zone.StandardName})")}. The {(_original is null ? "first" : "next")} time is {start:dddd, MMMM d}, {Describe(start - DateTime.Now)} from now."
            : $"Starts {start:dddd, MMMM d} at {start:t}, {Describe(start - DateTime.Now)} from now.";
        RetryText.Text = Start is not { } from || retry.Minutes == 0
            ? "PCs that are off show as failed in History."
            : "Checks every 10 minutes and installs once the PC is on. " + (Repeat is not null
                ? $"Gives up after {retry.Text.Replace("Keep trying for ", "")}, or when it's time for the next one."
                : $"Gives up on {from.AddMinutes(retry.Minutes):dddd} at {from.AddMinutes(retry.Minutes):t}.");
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
            var request = new ScheduleRequest(_itemId, Computers, _original is null ? _force : ForceBox.IsChecked == true,
                new DateTimeOffset(start), retry.Minutes, _itemKind, GroupIds, Repeat);
            await (_original is null ? _server.AddScheduleAsync(request) : _server.EditScheduleAsync(_original.Id, request));
            if (IsVisible) DialogResult = true;
        }
        catch (ServerException ex)
        {
            ErrorText.Text = ex.Message;
            SaveButton.IsEnabled = true;
        }
    }
}
