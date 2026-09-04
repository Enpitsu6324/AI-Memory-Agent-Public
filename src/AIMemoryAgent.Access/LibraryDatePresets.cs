namespace AIMemoryAgent.Access;

public static class LibraryDatePresets
{
    public static (DateOnly? From, DateOnly? To) Resolve(LibraryDatePreset preset, DateOnly today) => preset switch
    {
        LibraryDatePreset.Today => (today, today),
        LibraryDatePreset.Yesterday => (today.AddDays(-1), today.AddDays(-1)),
        LibraryDatePreset.Last7Days => (today.AddDays(-6), today),
        LibraryDatePreset.Last30Days => (today.AddDays(-29), today),
        LibraryDatePreset.ThisMonth => (new DateOnly(today.Year, today.Month, 1), today),
        LibraryDatePreset.LastMonth => PreviousMonth(today),
        LibraryDatePreset.ThisYear => (new DateOnly(today.Year, 1, 1), today),
        _ => (null, null)
    };

    private static (DateOnly From, DateOnly To) PreviousMonth(DateOnly today)
    {
        var firstThisMonth = new DateOnly(today.Year, today.Month, 1);
        var lastPreviousMonth = firstThisMonth.AddDays(-1);
        return (new DateOnly(lastPreviousMonth.Year, lastPreviousMonth.Month, 1), lastPreviousMonth);
    }
}
