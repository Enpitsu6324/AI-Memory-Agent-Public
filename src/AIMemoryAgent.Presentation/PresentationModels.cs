using AIMemoryAgent.Access;

namespace AIMemoryAgent.Presentation;

public enum AppThemeMode { System, Light, Dark }

public sealed record LibraryFilterState(
    string Query,
    LibrarySearchMode SearchMode,
    IReadOnlySet<LibraryContentType> ContentTypes,
    DateOnly? DateFrom,
    DateOnly? DateTo,
    LibraryDateField DateField,
    IReadOnlySet<string> Sources,
    IReadOnlySet<string> Projects,
    IReadOnlySet<LibraryRole> Roles,
    IReadOnlySet<string> MemoryStatuses,
    LibrarySort Sort,
    int Page,
    int PageSize)
{
    public static LibraryFilterState Default { get; } = new(
        "", LibrarySearchMode.Exact, Enum.GetValues<LibraryContentType>().ToHashSet(), null, null,
        LibraryDateField.Occurred, new HashSet<string>(), new HashSet<string>(), new HashSet<LibraryRole>(),
        new HashSet<string>(), LibrarySort.Relevance, 1, 25);

    public SearchRequest ToRequest() => new(Query, SearchMode, ContentTypes, DateFrom, DateTo, DateField,
        Sources, Projects, Roles, MemoryStatuses, Sort, Math.Max(1, Page), Math.Clamp(PageSize, 10, 100));
}

public sealed record SearchPresentationState(
    LibraryFilterState Filter,
    SearchResponse? Response,
    bool IsBusy,
    string? ErrorZhCn,
    string? ErrorCode,
    TimeSpan ActionToReady);

public enum ReaderPresentationKind { None, Conversation, Record }

public sealed record ReaderPresentationState(
    ReaderPresentationKind Kind,
    ConversationView? Conversation,
    LibraryRecordView? Record,
    string Query,
    LibrarySearchMode SearchMode,
    string? FocusMessageId,
    bool IsBusy,
    string? ErrorZhCn,
    string? ErrorCode,
    TimeSpan ActionToReady);

public readonly record struct HighlightRange(int Start, int Length);

public static class LexicalHighlighting
{
    public static IReadOnlyList<HighlightRange> Find(string text, string query, LibrarySearchMode mode)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(query)) return [];
        var terms = mode == LibrarySearchMode.Exact
            ? new[] { query.Trim() }
            : query.Split([' ', '\t', '\r', '\n', ',', '，', '.', '。', ':', '：', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(term => term.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (terms.Length == 0) terms = [query.Trim()];
        var ranges = new List<HighlightRange>();
        foreach (var term in terms)
        {
            var index = 0;
            while (index < text.Length)
            {
                var match = text.IndexOf(term, index, StringComparison.OrdinalIgnoreCase);
                if (match < 0) break;
                ranges.Add(new HighlightRange(match, term.Length));
                index = match + Math.Max(1, term.Length);
            }
        }
        return ranges.OrderBy(range => range.Start).ThenByDescending(range => range.Length)
            .Aggregate(new List<HighlightRange>(), (merged, next) =>
            {
                if (merged.Count == 0 || next.Start >= merged[^1].Start + merged[^1].Length) merged.Add(next);
                else
                {
                    var previous = merged[^1];
                    var end = Math.Max(previous.Start + previous.Length, next.Start + next.Length);
                    merged[^1] = new HighlightRange(previous.Start, end - previous.Start);
                }
                return merged;
            });
    }
}

public sealed class UiLatencySeries
{
    private readonly object _gate = new();
    private readonly Queue<double> _milliseconds = new();
    private readonly int _capacity;
    public UiLatencySeries(int capacity = 200) => _capacity = Math.Max(20, capacity);
    public void Add(TimeSpan elapsed)
    {
        lock (_gate)
        {
            _milliseconds.Enqueue(Math.Max(0, elapsed.TotalMilliseconds));
            while (_milliseconds.Count > _capacity) _milliseconds.Dequeue();
        }
    }
    public int Count { get { lock (_gate) return _milliseconds.Count; } }
    public double Percentile95Milliseconds
    {
        get
        {
            lock (_gate)
            {
                if (_milliseconds.Count == 0) return 0;
                var values = _milliseconds.Order().ToArray();
                return values[Math.Clamp((int)Math.Ceiling(values.Length * 0.95) - 1, 0, values.Length - 1)];
            }
        }
    }
}