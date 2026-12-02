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

public sealed class LibraryFacetDraft
{
    private readonly HashSet<string> _sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _projects = new(StringComparer.OrdinalIgnoreCase);

    public void ReplaceSources(IEnumerable<string> values) => Replace(_sources, values);
    public void ReplaceProjects(IEnumerable<string> values) => Replace(_projects, values);
    public void Reset() { _sources.Clear(); _projects.Clear(); }

    public LibraryFilterState ApplyTo(LibraryFilterState filter) => filter with
    {
        Sources = new HashSet<string>(_sources, StringComparer.OrdinalIgnoreCase),
        Projects = new HashSet<string>(_projects, StringComparer.OrdinalIgnoreCase)
    };

    public IReadOnlyList<FacetValue> PresentSources(IReadOnlyList<FacetValue> facets) => Present(facets, _sources);
    public IReadOnlyList<FacetValue> PresentProjects(IReadOnlyList<FacetValue> facets) => Present(facets, _projects)
        .Select(facet => facet with
        {
            DisplayName = LibraryEvidencePresentation.Project(facet.Key) +
                (facet.Count == 0 && facet.Selected ? "（已选择，当前结果未返回）" : "")
        }).ToArray();

    private static void Replace(HashSet<string> target, IEnumerable<string> values)
    {
        target.Clear();
        target.UnionWith(values);
    }

    private static IReadOnlyList<FacetValue> Present(IReadOnlyList<FacetValue> facets, IReadOnlySet<string> selected)
    {
        var presented = facets.Select(facet => facet with { Selected = selected.Contains(facet.Key) }).ToList();
        var seen = facets.Select(facet => facet.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        presented.AddRange(selected.Where(key => !seen.Contains(key)).OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
            .Select(key => new FacetValue(key, $"{key}（已选择，当前结果未返回）", 0, true)));
        return presented;
    }
}

public enum ReaderPresentationKind { None, Conversation, Record }
public enum ConversationWindowDirection { Earlier = -1, Later = 1 }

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
    TimeSpan ActionToReady,
    LibraryRecordView? ReturnRecord = null);

public sealed record RelatedMemoryPresentation(string MemoryId, string TypesZhCn, string Statement, string StatusZhCn, DateTime OccurredUtc);

public static class LibraryEvidencePresentation
{
    public static string Project(string? project) => string.IsNullOrWhiteSpace(project) ||
        project.Equals("none", StringComparison.OrdinalIgnoreCase) ||
        project.Equals("unknown", StringComparison.OrdinalIgnoreCase) ? "项目未解析" : project;

    public static string Message(ConversationMessageView message) =>
        $"消息来源哈希：{Provided(message.SourceHash)}\nRaw 引用：{References(message.RawReferences)}";

    public static string Record(LibraryRecordView record)
    {
        var hashName = record.MemoryId is not null ? "当前记忆内容哈希（不是逐条来源哈希）" : "记录哈希（现有返回值）";
        var sourceNote = record.ContentType == LibraryContentType.ProjectRecord && record.MemoryId is null
            ? "\n消息级来源：未提供"
            : "";
        return $"来源对话：{Provided(record.ConversationId)}\n来源消息焦点：{Provided(record.FocusMessageId)}\nMemory-ID：{Provided(record.MemoryId)}\n{hashName}：{Provided(record.SourceHash)}\nRaw 引用：{References(record.RawReferences)}{sourceNote}";
    }

    public static IReadOnlyList<RelatedMemoryPresentation> Related(IReadOnlyList<RelatedMemoryView> related) => related
        .GroupBy(item => item.MemoryId, StringComparer.Ordinal)
        .Select(group => new RelatedMemoryPresentation(group.Key,
            string.Join(" / ", group.Select(item => Type(item.ContentType)).Distinct(StringComparer.Ordinal)),
            group.First().Statement, Status(group.First().Status), group.Max(item => item.OccurredUtc)))
        .ToArray();

    public static string Status(string? status) => status?.ToLowerInvariant() switch
    {
        "candidate" => "候选（尚未核实）",
        "active" => "生效（不等于人工核实）",
        "rejected" => "已拒绝",
        "superseded" => "已取代（不代表已提供历史浏览）",
        null or "" => "未提供",
        _ => status
    };

    private static string Type(LibraryContentType type) => type switch
    {
        LibraryContentType.LongTermMemory => "长期记忆",
        LibraryContentType.Timeline => "时间线投影",
        LibraryContentType.ProjectRecord => "项目记录投影",
        _ => "对话"
    };
    private static string Provided(string? value) => string.IsNullOrWhiteSpace(value) ? "未提供" : value;
    private static string References(IReadOnlyList<string> values) => values.Count == 0 ? "未提供" : string.Join("\n", values);
}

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
