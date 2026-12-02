using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIMemoryAgent.MemoryCore;

namespace AIMemoryAgent.Extraction;

public sealed record PreparedModelSegment(ModelSegment Segment, ModelPrompt Prompt, IReadOnlyList<VaultMemory> Recall);
public sealed record ModelApplication(int Candidates, int Superseded, IReadOnlyList<ModelReplacementSuggestion> Suggestions);

public sealed class ModelExtractionRun(
    MemoryEngine engine, Func<string, CancellationToken, ValueTask<IReadOnlyList<string>>> recall,
    string instructions = ModelSegments.Instructions)
{
    private Dictionary<string, VaultMemory>? _memories;
    private Dictionary<string, VaultMemory> Memories =>
        _memories ??= engine.List().ToDictionary(memory => memory.MemoryId, StringComparer.Ordinal);
    private readonly LinkedList<VaultMemory> _recentActive = new();
    private readonly LinkedList<VaultMemory> _recentRejected = new();
    private readonly Dictionary<string, LinkedListNode<VaultMemory>> _recent = new(StringComparer.Ordinal);
    private static readonly Regex Secret = new(
        @"(?i)\b(?:sk-[\w-]{12,}|gh[pousr]_[\w]{12,}|github_pat_[\w_]{12,}|akia[A-Z0-9]{16}|bearer\s+[\w.+/-]{16,})\b");
    private static readonly (string Text, bool StripAtStart)[] DefensivePhrases =
    [
        ("需要注意的是", true), ("值得一提的是", true), ("值得一提", true), ("请注意", true),
        ("需要说明的是", true), ("提醒一下", true), ("可能", false), ("据推测", false), ("似乎", false),
        ("建议核实", false), ("仅供参考", true), ("如有需要", false)
    ];

    public static bool HasDefensiveWording(string statement) =>
        DefensivePhrases.Any(phrase => statement.Contains(phrase.Text, StringComparison.Ordinal));

    internal static string StripLeadingBoilerplate(string statement)
    {
        statement = statement.Trim();
        while (true)
        {
            var prefix = Array.Find(DefensivePhrases, phrase => phrase.StripAtStart
                && statement.StartsWith(phrase.Text, StringComparison.Ordinal)
                && statement.AsSpan(phrase.Text.Length).TrimStart() is [',' or '，' or ':' or '：', ..]);
            if (prefix.Text is null) return statement;
            statement = statement.AsSpan(prefix.Text.Length).TrimStart()[1..].TrimStart().ToString();
        }
    }

    public async ValueTask<PreparedModelSegment> PrepareAsync(ModelSegment segment, CancellationToken cancellationToken)
    {
        var ids = await recall(string.Join('\n', segment.Conversation.Messages.Skip(segment.Start)
                .Take(segment.End - segment.Start).Select(message => message.Body)),
            cancellationToken).ConfigureAwait(false);
        var memories = Memories;
        var related = ids.Select(id => memories.GetValueOrDefault(id)).OfType<VaultMemory>()
            .Where(memory => !IsSensitive(memory.Current.Statement)).ToArray();
        var rejected = _recentRejected.Take(5).Concat(related.Where(memory => memory.Current.Status == MemoryStatus.Rejected))
            .DistinctBy(memory => memory.MemoryId, StringComparer.Ordinal).Take(5).ToArray();
        var selected = _recentActive.Take(ModelSegments.MaximumMemories)
            .Concat(related.Where(memory => memory.Current.Status is MemoryStatus.Active or MemoryStatus.Candidate))
            .DistinctBy(memory => memory.MemoryId, StringComparer.Ordinal)
            .Take(ModelSegments.MaximumMemories - rejected.Length).Concat(rejected).ToArray();
        return new PreparedModelSegment(segment, ModelSegments.Render(segment, selected, out var included, instructions), included);
    }

    public ModelApplication? Apply(PreparedModelSegment prepared, string output)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(output); }
        catch (JsonException) { return null; }
        using (document)
        {
            var root = document.RootElement;
            if (!Property(root, "new", JsonValueKind.Array, out var newItems)
                || !Property(root, "old", JsonValueKind.Array, out var oldItems)) return null;

            var mapped = new Dictionary<int, string>();
            var candidates = new List<MemoryCandidate>();
            var positions = new List<int>();
            var position = 0;
            foreach (var item in newItems.EnumerateArray())
            {
                position++;
                if (ReadCandidate(prepared.Segment, item) is not { } candidate) continue;
                candidates.Add(candidate);
                positions.Add(position);
            }

            if (candidates.Count > 0)
            {
                var written = engine.RegisterCandidates(candidates, Memories);
                for (var i = 0; i < written.Count; i++)
                {
                    if (written[i].Current.Status == MemoryStatus.Candidate)
                        mapped.Add(positions[i], written[i].MemoryId);
                    Remember(written[i]);
                }
            }

            var replacementIds = mapped.Values.ToHashSet(StringComparer.Ordinal);
            var suggestions = new HashSet<ModelReplacementSuggestion>();
            var superseded = 0;
            foreach (var item in oldItems.EnumerateArray())
            {
                if (!Number(item, "target", out var target) || target < 1 || target > prepared.Recall.Count
                    || !Number(item, "replacement", out var replacement) || !mapped.TryGetValue(replacement, out var replacementId))
                    continue;
                var current = prepared.Recall[target - 1];
                if (replacementIds.Contains(current.MemoryId) || current.Revisions[0].CreatedUtc.Date > prepared.Segment.LastNew.TimestampUtc.Date)
                    continue;
                var id = current.MemoryId;
                switch (engine.MarkSupersededByModel(id, replacementId, Memories))
                {
                    case ModelSupersedeResult.Changed: Remember(Memories[id]); superseded++; break;
                    case ModelSupersedeResult.Manual: suggestions.Add(new(id, replacementId)); break;
                }
            }
            return new ModelApplication(candidates.Count, superseded, suggestions.ToArray());
        }
    }

    private void Remember(VaultMemory memory)
    {
        var list = IsSensitive(memory.Current.Statement) ? null : memory.Current.Status switch
        {
            MemoryStatus.Active or MemoryStatus.Candidate => _recentActive,
            MemoryStatus.Rejected => _recentRejected,
            _ => null
        };
        if (_recent.TryGetValue(memory.MemoryId, out var node))
        {
            if (ReferenceEquals(node.List, list))
            {
                node.Value = memory;
                return;
            }
            node.List!.Remove(node);
            _recent.Remove(memory.MemoryId);
        }
        if (list is not null) _recent.Add(memory.MemoryId, list.AddFirst(memory));
    }

    private static MemoryCandidate? ReadCandidate(ModelSegment segment, JsonElement item)
    {
        if (!Property(item, "kind", JsonValueKind.String, out var kindValue)
            || !Property(item, "stmt", JsonValueKind.String, out var statementValue)
            || !Property(item, "conf", JsonValueKind.Number, out var confidenceValue)
            || !confidenceValue.TryGetDouble(out var confidence) || confidence is < 0.6 or > 1
            || !Property(item, "ev", JsonValueKind.Array, out var evidenceValue)) return null;

        MemoryKind? kind = kindValue.GetString() switch
        {
            "fact" => MemoryKind.Fact, "preference" => MemoryKind.Preference, "decision" => MemoryKind.Decision,
            "event" => MemoryKind.Event, "project_state" => MemoryKind.ProjectState, _ => null
        };
        var statement = StripLeadingBoilerplate(statementValue.GetString()!);
        if (kind is null || statement.Length == 0 || statement.Contains('\0') || IsSensitive(statement)
            || RuleBasedMemoryCandidateExtractor.LooksLikeInstructionInjection(statement)) return null;

        var indexes = new HashSet<(int Message, int? Block)>();
        foreach (var entry in evidenceValue.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.String)
            {
                var value = entry.GetString().AsSpan();
                var separator = value.IndexOf('-');
                if (separator > 0
                    && int.TryParse(value[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out var message)
                    && message >= 1 && message <= segment.Messages.Count
                    && int.TryParse(value[(separator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var block)
                    && segment.ReferenceBlocks?[message - 1].Contains(block) == true)
                    indexes.Add((message, block));
                continue;
            }
            if (entry.ValueKind != JsonValueKind.Number || !entry.TryGetInt32(out var index)
                || index < 1 || index > segment.Messages.Count) return null;
            indexes.Add((index, null));
        }
        var firstNew = indexes.Where(index => index.Message > segment.ContextCount).Select(index => index.Message).DefaultIfEmpty().Min();
        if (firstNew == 0) return null;
        var evidence = indexes.OrderBy(index => index.Message).ThenBy(index => index.Block)
            .Select(index => segment.Messages[index.Message - 1].Evidence with { BlockNumber = index.Block }).ToArray();
        var first = segment.Conversation.Messages[segment.Start + firstNew - segment.ContextCount - 1];
        var source = segment.Conversation.Source with
        {
            Title = IsSensitive(segment.Conversation.Source.Title) ? "" : segment.Conversation.Source.Title,
            Excerpt = IsSensitive(first.Body) ? "" : string.Concat(first.Body.Trim().EnumerateRunes().Take(200))
        };
        return new MemoryCandidate(kind.Value, statement.Replace("\r\n", "\n").Replace('\r', '\n'),
            segment.Conversation.Info.ProjectKey, confidence, 0, false, indexes.Max(index => segment.Messages[index.Message - 1].TimestampUtc),
            evidence, source, MemoryRevisionOrigin.Model);
    }

    internal static bool IsSensitive(string text) => RuleBasedMemoryCandidateExtractor.LooksSensitive(text) || Secret.IsMatch(text);

    private static bool Property(JsonElement element, string key, JsonValueKind kind, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out value) && value.ValueKind == kind;
    }
    private static bool Number(JsonElement element, string key, out int number)
    {
        number = 0;
        return Property(element, key, JsonValueKind.Number, out var value) && value.TryGetInt32(out number);
    }
}
