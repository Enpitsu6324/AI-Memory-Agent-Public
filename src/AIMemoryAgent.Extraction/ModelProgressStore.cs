using System.Security.Cryptography;
using System.Text;

namespace AIMemoryAgent.Extraction;

public sealed record ModelFailure(string FirstMessageId, string LastMessageId, int Attempts);
public sealed record ModelCursor(string? LastMessageId, string? PrefixHash, int Segments, ModelFailure? Failure);
public sealed record ModelSkippedSegment(string ConversationId, string FirstMessageId, string LastMessageId, int Segment);
public sealed record ModelReplacementSuggestion(string MemoryId, string ReplacementId);

public sealed record ModelProgress(
    Dictionary<string, ModelCursor> Conversations, ModelSkippedSegment[] Skipped, ModelReplacementSuggestion[] Suggestions)
{
    public ModelCursor? For(string id) => Conversations.GetValueOrDefault(id);

    public ModelProgress Advance(ModelSegment segment, IEnumerable<ModelReplacementSuggestion> suggestions)
    {
        var copy = this with { Conversations = new Dictionary<string, ModelCursor>(Conversations, StringComparer.Ordinal) };
        copy.AdvanceCursor(segment);
        return copy with { Suggestions = Suggestions.Concat(suggestions).Distinct().ToArray() };
    }

    public ModelProgress ContentFailure(ModelSegment segment)
    {
        var copy = this with { Conversations = new Dictionary<string, ModelCursor>(Conversations, StringComparer.Ordinal) };
        var skipped = copy.RecordContentFailure(segment);
        return skipped is null ? copy : copy with { Skipped = [.. Skipped, skipped] };
    }

    public void AdvanceCursor(ModelSegment segment)
    {
        var id = segment.Conversation.Info.Id;
        Conversations[id] = new(segment.LastNew.Evidence.MessageId, ModelSegments.PrefixHash(segment.Conversation, segment.End),
            (For(id)?.Segments ?? 0) + 1, null);
    }

    public ModelSkippedSegment? RecordContentFailure(ModelSegment segment)
    {
        var id = segment.Conversation.Info.Id;
        var previous = For(id) ?? new ModelCursor(null, null, 0, null);
        var first = segment.FirstNew.Evidence.MessageId;
        var last = segment.LastNew.Evidence.MessageId;
        var same = previous.Failure is { } failure && failure.FirstMessageId == first && failure.LastMessageId == last;
        var attempts = same ? previous.Failure!.Attempts + 1 : 1;
        if (attempts == 3)
        {
            AdvanceCursor(segment);
            return new ModelSkippedSegment(id, first, last, previous.Segments + 1);
        }
        Conversations[id] = previous with { Failure = new ModelFailure(first, last, attempts) };
        return null;
    }
}

public sealed class ModelProgressStore(string controlRoot, string? vaultRoot = null)
{
    private readonly string _path = Path.Combine(Path.GetFullPath(controlRoot), FileName(vaultRoot));
    private readonly Dictionary<string, ConversationCheckpoint> _checkpoints = new(StringComparer.Ordinal);

    private static string FileName(string? root)
    {
        if (root is null) return "model-extraction-v1.json";
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return $"model-extraction-{hash[..24].ToLowerInvariant()}-v1.json";
    }

    public ModelProgress Load()
    {
        var state = new ModelProgress(new(StringComparer.Ordinal), [], []);
        _checkpoints.Clear();
        try
        {
            if (File.Exists(_path))
            {
                var legacy = DurableJson.Read<Envelope>(_path, FileShare.Read | FileShare.Delete);
                if (legacy.Schema != 1 || legacy.State is null || legacy.Hash != DurableJson.Hash(legacy.State))
                    throw new InvalidDataException("模型提炼进度校验失败。");
                state = legacy.State;
            }
            var directory = _path + ".conversations";
            if (!Directory.Exists(directory)) return state;
            var skipped = new List<ModelSkippedSegment>(state.Skipped);
            var suggestions = new HashSet<ModelReplacementSuggestion>(state.Suggestions);
            foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
            {
                var record = DurableJson.Read<ConversationEnvelope>(file, FileShare.Read | FileShare.Delete);
                var checkpoint = record.State;
                if (record.Schema != 1 || checkpoint?.Id is not { Length: > 0 } id
                    || checkpoint.Cursor is null || checkpoint.Skipped is null || checkpoint.Suggestions is null
                    || record.Hash != DurableJson.Hash(checkpoint) || file != CheckpointPath(id))
                    throw new InvalidDataException("对话提炼进度校验失败。");
                _checkpoints.Add(id, checkpoint);
                state.Conversations[id] = checkpoint.Cursor;
                skipped.AddRange(checkpoint.Skipped);
                suggestions.UnionWith(checkpoint.Suggestions);
            }
            return state with { Skipped = skipped.ToArray(), Suggestions = suggestions.ToArray() };
        }
        catch (System.Text.Json.JsonException) { throw new InvalidDataException("模型提炼进度格式无效。"); }
    }

    public void Save(ModelProgress state) => DurableJson.WriteAtomic(_path, new Envelope(1, state, DurableJson.Hash(state)));

    public void SaveConversation(string id, ModelCursor cursor, ModelSkippedSegment? skipped,
        IReadOnlyList<ModelReplacementSuggestion> suggestions)
    {
        var previous = _checkpoints.GetValueOrDefault(id);
        var skippedItems = previous?.Skipped ?? [];
        var replacements = previous?.Suggestions ?? [];
        var next = new ConversationCheckpoint(id, cursor, skipped is null ? skippedItems : [.. skippedItems, skipped],
            suggestions.Count == 0 ? replacements : replacements.Concat(suggestions).Distinct().ToArray());
        DurableJson.WriteAtomic(CheckpointPath(id), new ConversationEnvelope(1, next, DurableJson.Hash(next)));
        _checkpoints[id] = next;
    }

    private string CheckpointPath(string id) => Path.Combine(_path + ".conversations",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))).ToLowerInvariant() + ".json");

    private sealed record Envelope(int Schema, ModelProgress State, string Hash);
    private sealed record ConversationEnvelope(int Schema, ConversationCheckpoint State, string Hash);
    private sealed record ConversationCheckpoint(string Id, ModelCursor Cursor, ModelSkippedSegment[] Skipped,
        ModelReplacementSuggestion[] Suggestions);
}
