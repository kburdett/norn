using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Norn.Core.Ics;
using Norn.Core.Tasks;

namespace Norn.App.ViewModels;

/// <summary>One weekday's button in the repeat editor.</summary>
public sealed partial class RepeatDayViewModel(DayOfWeek day, CultureInfo culture, bool isOn, Action changed) : ObservableObject
{
    public DayOfWeek Day { get; } = day;

    /// <summary>"Mon"</summary>
    public string ShortName { get; } = culture.DateTimeFormat.GetAbbreviatedDayName(day);

    /// <summary>"Monday"</summary>
    public string Name { get; } = culture.DateTimeFormat.GetDayName(day);

    [ObservableProperty]
    public partial bool IsOn { get; set; } = isOn;

    partial void OnIsOnChanged(bool value) => changed();
}

/// <summary>
/// The repeat editor (design: "Repeat"): a rule being put together, with what it means and the
/// dates it gives. Nothing is saved until <see cref="TaskDetailViewModel.SaveRepeatAsync"/>.
/// </summary>
public sealed partial class RepeatEditorViewModel : ObservableObject
{
    private const int Never = 0, OnDate = 1, AfterCount = 2;

    private readonly CultureInfo _culture;
    private readonly DateOnly? _date;
    private readonly DateOnly _today;
    private readonly string? _weekStart;
    private readonly bool _keepsDueWeekday;
    private readonly List<MonthlyDay?> _monthly;
    private int _unitIndex;
    private int _monthlyIndex;
    private int _endIndex;

    /// <param name="rule">The task's rule, or null if it has none the editor can show.</param>
    /// <param name="unreadable">The task has a rule the editor can't show; saving replaces it.</param>
    /// <param name="date">The task's due date, or else its start date.</param>
    /// <param name="weekStartsOn">The first day of the week, as Windows is set.</param>
    public RepeatEditorViewModel(
        RepeatRule? rule, bool afterCompletion, bool unreadable, DateOnly? date, DateOnly today,
        DayOfWeek weekStartsOn, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        _culture = culture;
        _date = date;
        _today = today;
        _weekStart = rule?.WeekStart;
        ReplacesRule = unreadable;
        DateOnly day = date ?? today;

        _unitIndex = (int)(rule?.Unit ?? RepeatUnit.Week);
        Interval = rule?.Interval ?? 1;

        // A weekly rule that names no day falls on the due date's: it stays that way unless the days change.
        _keepsDueWeekday = rule is { Unit: RepeatUnit.Week, Weekdays.Count: 0 };
        IReadOnlyList<DayOfWeek> on = rule is { Weekdays.Count: > 0 } ? rule.Weekdays : new List<DayOfWeek> { day.DayOfWeek };
        Days = Enumerable.Range(0, 7).Select(i => (DayOfWeek)(((int)weekStartsOn + i) % 7))
            .Select(d => new RepeatDayViewModel(d, culture, on.Contains(d), Update)).ToList();

        // The ways to say the due date's day, and the rule's own if it's another.
        _monthly = [null];
        int week = (day.Day - 1) / 7 + 1;
        int daysInMonth = DateTime.DaysInMonth(day.Year, day.Month);
        if (week <= 4) _monthly.Add(new MonthlyDay(week, day.DayOfWeek));
        if (day.Day > daysInMonth - 7) _monthly.Add(new MonthlyDay(-1, day.DayOfWeek));
        if (day.Day == daysInMonth) _monthly.Add(new MonthlyDay(-1));
        if (rule?.MonthlyOn is { } own)
        {
            if (own == new MonthlyDay(day.Day)) _monthly[0] = own; // the same words: keep it as it's written
            else if (!_monthly.Contains(own)) _monthly.Add(own);
            _monthlyIndex = _monthly.IndexOf(own);
        }
        MonthlyChoices = _monthly.Select(m => DescribeMonthly(m ?? new MonthlyDay(day.Day))).ToList();

        _endIndex = rule?.Until is not null ? OnDate : rule?.Count is not null ? AfterCount : Never;
        EndDate = new DateTimeOffset((rule?.Until ?? day.AddMonths(1)).ToDateTime(TimeOnly.MinValue));
        EndCount = rule?.Count ?? 10;
        AfterCompletion = afterCompletion;
        Update();
    }

    /// <summary>The task's own rule has parts the editor can't show, and is replaced on saving.</summary>
    public bool ReplacesRule { get; }

    /// <summary>A <see cref="RepeatUnit"/>. A picker reports -1 while its choices load; that isn't a choice.</summary>
    public int UnitIndex
    {
        get => _unitIndex;
        set { if (value >= 0 && SetProperty(ref _unitIndex, value)) Update(); }
    }

    /// <summary>NaN while the box is empty.</summary>
    [ObservableProperty]
    public partial double Interval { get; set; }

    public IReadOnlyList<RepeatDayViewModel> Days { get; }

    /// <summary>"On the 23rd", "On the 4th Wed", …</summary>
    public IReadOnlyList<string> MonthlyChoices { get; }

    public int MonthlyIndex
    {
        get => _monthlyIndex;
        set { if (value >= 0 && SetProperty(ref _monthlyIndex, value)) Update(); }
    }

    /// <summary>0 never, 1 on a date, 2 after a number of times.</summary>
    public int EndIndex
    {
        get => _endIndex;
        set { if (value >= 0 && SetProperty(ref _endIndex, value)) Update(); }
    }

    [ObservableProperty]
    public partial DateTimeOffset? EndDate { get; set; }

    [ObservableProperty]
    public partial double EndCount { get; set; }

    [ObservableProperty]
    public partial bool AfterCompletion { get; set; }

    partial void OnIntervalChanged(double value) => Update();

    partial void OnEndDateChanged(DateTimeOffset? value) => Update();

    partial void OnEndCountChanged(double value) => Update();

    partial void OnAfterCompletionChanged(bool value) => Update();

    // ---- What it comes to ----

    public bool IsWeekly => UnitIndex == (int)RepeatUnit.Week;

    public bool IsMonthly => UnitIndex == (int)RepeatUnit.Month;

    public bool EndsOnDate => EndIndex == OnDate;

    public bool EndsAfterCount => EndIndex == AfterCount;

    /// <summary>"week", or "weeks" for more than one.</summary>
    public string UnitText => ((RepeatUnit)UnitIndex).ToString().ToLowerInvariant() + (Interval == 1 ? "" : "s");

    /// <summary>The rule as it stands; null while something in it is missing or wrong.</summary>
    public RepeatRule? Rule { get; private set; }

    public bool CanSave => Rule is not null;

    /// <summary>The rule in words and its next dates, or what's wrong with it.</summary>
    public string Preview { get; private set; } = "";

    private void Update()
    {
        if (MonthlyChoices is null) return; // still being set up
        (Rule, Preview) = Read();
        OnPropertyChanged(string.Empty); // most of it depends on most of it
    }

    private (RepeatRule? Rule, string Preview) Read()
    {
        if (Whole(Interval) is not { } interval) return (null, $"Choose how often, from 1 to {RepeatRule.Most}.");
        RepeatRule rule = new((RepeatUnit)UnitIndex, interval) { WeekStart = _weekStart };

        if (IsWeekly)
        {
            List<DayOfWeek> on = Days.Where(d => d.IsOn).Select(d => d.Day).ToList();
            if (on.Count == 0) return (null, "Choose at least one day.");
            bool dueWeekday = _keepsDueWeekday && on is [var only] && only == (_date ?? _today).DayOfWeek;
            if (!dueWeekday) rule = rule with { Weekdays = on };
        }
        else if (IsMonthly)
        {
            rule = rule with { MonthlyOn = _monthly[MonthlyIndex] };
        }

        DateOnly first = _date ?? rule.FirstDay(_today);
        if (EndsOnDate)
        {
            if (EndDate is not { } end) return (null, "Choose the last day.");
            DateOnly until = DateOnly.FromDateTime(end.Date);
            if (until < first) return (null, $"It can't end before {Day(first)}, when the task is next due.");
            rule = rule with { Until = until };
        }
        else if (EndsAfterCount)
        {
            if (Whole(EndCount) is not { } count) return (null, $"Choose how many times, from 1 to {RepeatRule.Most}.");
            rule = rule with { Count = count };
        }

        string text = RecurrenceText.Describe(rule.ToRuleText(), _culture, afterCompletion: AfterCompletion);
        if (_date is null) text += $"\nFirst due {Day(first)}";
        if (AfterCompletion) return (rule, text); // the dates depend on when it's done
        IReadOnlyList<DateOnly> next = TaskRecurrence.Upcoming(rule, first, 3);
        return (rule, text + (next.Count == 0 ? "\nNo more dates after this one" : "\nThen " + string.Join(" · ", next.Select(Day))));
    }

    private static int? Whole(double value) => value is >= 1 and <= RepeatRule.Most && value == Math.Floor(value) ? (int)value : null;

    /// <summary>"Wed, Dec 23", with the year when it isn't this one.</summary>
    private string Day(DateOnly day) => day.ToString(day.Year == _today.Year ? "ddd, MMM d" : "ddd, MMM d, yyyy", _culture);

    private string DescribeMonthly(MonthlyDay on)
    {
        string number = on.Number == -1 ? "last" : RecurrenceText.Ordinal(on.Number);
        return on.Weekday is { } weekday ? $"On the {number} {_culture.DateTimeFormat.GetDayName(weekday)}"
            : on.Number == -1 ? "On the last day" : $"On the {number}";
    }
}
