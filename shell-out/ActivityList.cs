using System.Collections.ObjectModel;
using System.Windows.Threading;
using ShellOut.Core;

namespace shell_out;

/// <summary>One of the choices above a list, such as "Failed 3".</summary>
public sealed class CategoryChoice(string text, Action<CategoryChoice> chosen) : Observable
{
    private bool _isSelected;
    private int _count;

    public string Text => text;
    public int Count { get => _count; set => Set(ref _count, value); }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            Set(ref _isSelected, value);
            if (value) chosen(this);
        }
    }
}

public sealed record PersonChoice(string Text, string Account);

/// <summary>A list of what happened, newest first, with a search and filters. The server does the searching, so it covers everything.</summary>
public abstract class ActivityList<TEntry, TRow, TCategory> : Observable where TCategory : struct, Enum
{
    private const int PageSize = 200;
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Action _needsLoad;
    private readonly List<TEntry> _entries = [];
    private readonly TCategory?[] _categories;
    private string _search = "", _person = "", _showing = "";
    private int _days, _limit = PageSize;
    private bool _canShowMore, _isLoaded, _isNewSearch;

    /// <param name="needsLoad">Called when the choices change, so it should be loaded again.</param>
    protected ActivityList(Action needsLoad, params (string Text, TCategory? Category)[] categories)
    {
        _needsLoad = needsLoad;
        _categories = [.. categories.Select(c => c.Category)];
        Categories = [.. categories.Select(c => new CategoryChoice(c.Text, Choose))];
        Categories[0].IsSelected = true;
        _typing.Tick += (_, _) => FilterChanged();
    }

    public ObservableCollection<TRow> Rows { get; } = [];
    public CategoryChoice[] Categories { get; }
    public ObservableCollection<PersonChoice> People { get; } = [new("Anyone", "")];
    public Choice[] DayChoices { get; } =
        [new("Any time", 0), new("Today", 1), new("Last 7 days", 7), new("Last 30 days", 30), new("Last 90 days", 90)];

    /// <summary>Raised when the list shows something else, so it should start at the top.</summary>
    public event Action? StartedOver;

    /// <summary>Whether the choices have changed since it was last loaded.</summary>
    public bool NeedsLoad { get; private set; }

    public string Search
    {
        get => _search;
        set
        {
            if (_search == value) return;
            Set(ref _search, value);
            Notify(nameof(HasFilters));
            // Waits for a pause in typing.
            _typing.Stop();
            _typing.Start();
        }
    }

    public string? Person
    {
        get => _person;
        set
        {
            if (value is null || _person == value) return; // Null while the choices are being updated.
            Set(ref _person, value);
            FilterChanged();
        }
    }

    public int Days
    {
        get => _days;
        set
        {
            if (_days == value) return;
            Set(ref _days, value);
            FilterChanged();
        }
    }

    public virtual bool HasFilters => Search.Trim() != "" || _person != "" || Days != 0 || Category is not null;

    /// <summary>Such as "Showing 200 of 1,340".</summary>
    public string Showing { get => _showing; private set => Set(ref _showing, value); }
    public bool CanShowMore { get => _canShowMore; private set => Set(ref _canShowMore, value); }
    /// <summary>There's nothing to show, now or before.</summary>
    public bool IsEmpty => _isLoaded && Rows.Count == 0 && !HasFilters;
    /// <summary>There's nothing that matches the filters.</summary>
    public bool HasNoMatches => _isLoaded && Rows.Count == 0 && HasFilters;

    protected TCategory? Category => _categories[Math.Max(0, Array.FindIndex(Categories, c => c.IsSelected))];
    protected int Limit => _limit;
    protected DateTimeOffset? Since => Days == 0 ? null : DateTime.Today.AddDays(1 - Days);

    protected abstract Task<ActivityPage<TEntry, TCategory>> GetAsync(ServerClient server);
    protected abstract TRow CreateRow(TEntry entry);

    public void ShowMore()
    {
        _limit += PageSize;
        NeedsLoad = true;
        _needsLoad();
    }

    public virtual void ClearFilters()
    {
        _typing.Stop();
        (_search, _person, _days) = ("", "", 0);
        foreach (var name in new[] { nameof(Search), nameof(Person), nameof(Days) }) Notify(name);
        Categories[0].IsSelected = true;
        FilterChanged();
    }

    private void Choose(CategoryChoice chosen)
    {
        // The buttons do this too, but not before the list is loaded.
        foreach (var other in Categories)
            if (other != chosen) other.IsSelected = false;
        FilterChanged();
    }

    protected void FilterChanged()
    {
        _typing.Stop();
        _limit = PageSize;
        _isNewSearch = true;
        NeedsLoad = true;
        Notify(nameof(HasFilters));
        _needsLoad();
    }

    /// <param name="startOver">Word every row again, for example because "Today" has moved on.</param>
    public async Task LoadAsync(ServerClient server, bool startOver = false)
    {
        NeedsLoad = false;
        ActivityPage<TEntry, TCategory> page;
        try
        {
            page = await GetAsync(server);
        }
        catch
        {
            NeedsLoad = true;
            throw;
        }

        // Rows that are still right stay, so showing more doesn't jump back to the top.
        var same = startOver ? 0 : _entries.Zip(page.Items).TakeWhile(p => EqualityComparer<TEntry>.Default.Equals(p.First, p.Second)).Count();
        if (same == 0) Rows.Clear();
        while (Rows.Count > same) Rows.RemoveAt(Rows.Count - 1);
        foreach (var entry in page.Items.Skip(same)) Rows.Add(CreateRow(entry));
        _entries.Clear();
        _entries.AddRange(page.Items);

        for (var i = 0; i < Categories.Length; i++)
            Categories[i].Count = _categories[i] is { } category ? page.Counts.GetValueOrDefault(category) : page.Total;
        var matching = Categories.FirstOrDefault(c => c.IsSelected)?.Count ?? page.Total;
        CanShowMore = matching > Rows.Count;
        Showing = CanShowMore ? $"Showing the latest {Rows.Count:N0} of {matching:N0}" : "";
        ShowPeople(page.People);
        ShowEmptiness(true);
        if (_isNewSearch && !NeedsLoad) // Otherwise the choices changed again while it loaded.
        {
            _isNewSearch = false;
            StartedOver?.Invoke();
        }
    }

    /// <summary>Forgets everything, for example because it's from another server.</summary>
    public void Reset()
    {
        ClearFilters();
        Rows.Clear();
        _entries.Clear();
        while (People.Count > 1) People.RemoveAt(1);
        foreach (var category in Categories) category.Count = 0;
        (CanShowMore, Showing) = (false, "");
        ShowEmptiness(false);
    }

    private void ShowEmptiness(bool isLoaded)
    {
        _isLoaded = isLoaded;
        Notify(nameof(IsEmpty));
        Notify(nameof(HasNoMatches));
    }

    /// <summary>Adds new people. Nobody is taken out, because a choice that's in use would be cleared.</summary>
    private void ShowPeople(string[] accounts)
    {
        foreach (var account in accounts.Where(a => People.All(p => !p.Account.Equals(a, StringComparison.OrdinalIgnoreCase))))
        {
            var name = Friendly.Account(account);
            // Shows the domain if that's the only difference.
            var isShared = accounts.Count(a => Friendly.Account(a).Equals(name, StringComparison.OrdinalIgnoreCase)) > 1;
            People.Add(new(isShared ? account : name, account));
        }
    }
}

public sealed class HistoryList(Action needsLoad) : ActivityList<HistoryEntry, HistoryRow, HistoryResult>(needsLoad,
    ("All", null), ("Succeeded", HistoryResult.Succeeded), ("Needs attention", HistoryResult.Attention),
    ("Failed", HistoryResult.Failed), ("Skipped", HistoryResult.Skipped))
{
    private int _kind;

    public Choice[] KindChoices { get; } = [new("Everything", 0), new("Packages", 1), new("Sequences", 2)];

    public int Kind
    {
        get => _kind;
        set
        {
            if (_kind == value) return;
            Set(ref _kind, value);
            FilterChanged();
        }
    }

    public override bool HasFilters => base.HasFilters || Kind != 0;

    public override void ClearFilters()
    {
        _kind = 0;
        Notify(nameof(Kind));
        base.ClearFilters();
    }

    protected override Task<ActivityPage<HistoryEntry, HistoryResult>> GetAsync(ServerClient server) => server.GetHistoryAsync(
        new(Search, Person!, Since, Kind switch { 1 => ItemKind.Package, 2 => ItemKind.Sequence, _ => null }, Category, Limit));

    protected override HistoryRow CreateRow(HistoryEntry entry) => new(entry);
}

public sealed class ChangeList(Action needsLoad) : ActivityList<Change, ChangeRow, ChangeArea>(needsLoad,
    ("All", null), ("Packages", ChangeArea.Package), ("Sequences", ChangeArea.Sequence), ("Schedules", ChangeArea.Schedule), ("Access", ChangeArea.Access),
    ("Computer groups", ChangeArea.ComputerGroup), ("Settings", ChangeArea.Settings))
{
    protected override Task<ActivityPage<Change, ChangeArea>> GetAsync(ServerClient server) =>
        server.GetChangesAsync(new(Search, Person!, Since, Category, Limit));

    protected override ChangeRow CreateRow(Change entry) => new(entry);
}
