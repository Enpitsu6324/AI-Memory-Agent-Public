using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIMemoryAgent.Canonical;
using AIMemoryAgent.RawArchive;

namespace AIMemoryAgent.Adapters.OpenAI.Raw;

public sealed class OpenAiRawCanonicalAdapter
{
    public const int DefaultMaximumStructuredEventBytes = 16 * 1024 * 1024;
    private static readonly DateTime Epoch = DateTime.UnixEpoch;
    private readonly RawSnapshotReader _reader;
    private readonly int _maximumEventBytes;

    public OpenAiRawCanonicalAdapter(string rawArchiveRoot, int maximumEventBytes = DefaultMaximumStructuredEventBytes)
    {
        _reader = new RawSnapshotReader(rawArchiveRoot);
        _maximumEventBytes = maximumEventBytes;
    }

    public CanonicalBuildResult Build()
    {
        var snapshot = _reader.Pin();
        var aggregates = new Dictionary<string, ConversationAccumulator>(StringComparer.Ordinal);
        long omitted = 0;
        long unknown = 0;
        long oversized = 0;
        long malformed = 0;

        foreach (var source in snapshot.Sources)
        {
            ProcessSource(source, aggregates, ref omitted, ref unknown, ref oversized, ref malformed);
        }

        var duplicateIds = 0;
        var conversations = new List<CanonicalConversation>();
        foreach (var aggregate in aggregates.Values.OrderBy(item => item.ThreadId, StringComparer.Ordinal))
        {
            var ordered = aggregate.Messages
                .OrderBy(item => item.SourceGeneration)
                .ThenBy(item => item.SourceByteStart)
                .ThenBy(item => item.MessageId, StringComparer.Ordinal)
                .ToArray();
            var unique = new List<CanonicalMessage>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var message in ordered)
            {
                if (!seen.Add(message.MessageId))
                {
                    duplicateIds++;
                    continue;
                }

                unique.Add(message with { Sequence = unique.Count + 1 });
            }

            var diagnostics = aggregate.Diagnostics
                .OrderBy(item => item.SourceGeneration)
                .ThenBy(item => item.SourceByteStart)
                .Select((item, index) => item with { Sequence = index + 1 })
                .ToArray();
            var times = unique.Select(item => item.TimestampUtc).Where(item => item != Epoch).ToArray();
            conversations.Add(new CanonicalConversation(
                "openai-local:" + aggregate.ThreadId,
                "openai-local-work",
                aggregate.ThreadId,
                times.Length == 0 ? Epoch : times.Min(),
                times.Length == 0 ? Epoch : times.Max(),
                "none",
                "local-unknown",
                diagnostics.Length == 0 ? "complete" : "partial",
                unique,
                diagnostics));
        }

        var internalLeakage = conversations.Sum(conversation => conversation.Messages.Count(message => InternalOrchestrationContext.TryClassify(message.Body, out _)));
        using var process = Process.GetCurrentProcess();
        return new CanonicalBuildResult(
            snapshot.SnapshotId,
            snapshot.RawBytes,
            snapshot.RawObjects,
            snapshot.Manifests,
            conversations.Count,
            conversations.Sum(item => item.Messages.Count(message => message.Role == "user")),
            conversations.Sum(item => item.Messages.Count(message => message.Role == "assistant")),
            conversations.Sum(item => item.Diagnostics.Count),
            omitted,
            unknown,
            conversations.Count(item => item.Coverage != "complete"),
            duplicateIds,
            0,
            0,
            internalLeakage,
            oversized,
            malformed,
            process.PeakWorkingSet64,
            conversations);
    }

    private void ProcessSource(
        RawSourceGeneration source,
        IDictionary<string, ConversationAccumulator> conversations,
        ref long omitted,
        ref long unknown,
        ref long oversized,
        ref long malformed)
    {
        string? threadId = null;
        var pending = new List<CanonicalDiagnostic>();
        using var lineHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var lineBuffer = new MemoryStream(Math.Min(_maximumEventBytes, 64 * 1024));
        var readBuffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var lineStart = 0L;
        var absolute = 0L;
        var isOversized = false;
        var touched = new List<RawObjectManifest>();

        try
        {
            foreach (var segment in source.Segments)
            {
                using var input = _reader.OpenObject(segment);
                int read;
                while ((read = input.Read(readBuffer, 0, readBuffer.Length)) > 0)
                {
                    var bytes = readBuffer.AsSpan(0, read);
                    var cursor = 0;
                    while (cursor < bytes.Length)
                    {
                        var newline = bytes[cursor..].IndexOf((byte)'\n');
                        var count = newline < 0 ? bytes.Length - cursor : newline + 1;
                        var part = bytes.Slice(cursor, count);
                        if (touched.Count == 0 || !ReferenceEquals(touched[^1], segment)) touched.Add(segment);
                        lineHash.AppendData(part);
                        if (!isOversized)
                        {
                            if (lineBuffer.Length + part.Length <= _maximumEventBytes)
                            {
                                lineBuffer.Write(part);
                            }
                            else
                            {
                                isOversized = true;
                                lineBuffer.SetLength(0);
                            }
                        }

                        cursor += count;
                        absolute += count;
                        if (newline < 0) continue;

                        var sourceHash = "sha256:" + Convert.ToHexString(lineHash.GetHashAndReset()).ToLowerInvariant();
                        var refs = BuildRefs(source, lineStart, absolute);
                        if (isOversized)
                        {
                            oversized++;
                            pending.Add(new CanonicalDiagnostic(0, "oversized-event", "omitted-large-payload", source.Generation, lineStart, absolute, sourceHash, refs));
                        }
                        else
                        {
                            var data = lineBuffer.ToArray();
                            InspectLine(data.AsSpan(0, Math.Max(0, data.Length - 1)), source, lineStart, absolute, sourceHash, refs,
                                ref threadId, conversations, pending, ref omitted, ref unknown, ref malformed);
                        }

                        lineBuffer.SetLength(0);
                        isOversized = false;
                        touched.Clear();
                        lineStart = absolute;
                    }
                }
            }

            if (absolute > lineStart)
            {
                var sourceHash = "sha256:" + Convert.ToHexString(lineHash.GetHashAndReset()).ToLowerInvariant();
                var refs = BuildRefs(source, lineStart, absolute);
                malformed++;
                pending.Add(new CanonicalDiagnostic(0, "partial-eof", "omitted-incomplete-event", source.Generation, lineStart, absolute, sourceHash, refs));
            }

            if (threadId is not null && pending.Count > 0)
            {
                GetConversation(conversations, threadId).Diagnostics.AddRange(pending);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
        }
    }

    private static void InspectLine(
        ReadOnlySpan<byte> utf8,
        RawSourceGeneration source,
        long start,
        long end,
        string sourceHash,
        IReadOnlyList<string> refs,
        ref string? threadId,
        IDictionary<string, ConversationAccumulator> conversations,
        List<CanonicalDiagnostic> pending,
        ref long omitted,
        ref long unknown,
        ref long malformed)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8, true, default);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            var outerType = String(root, "type") ?? "unknown";
            var payload = root.TryGetProperty("payload", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
            var payloadType = payload.ValueKind == JsonValueKind.Object ? String(payload, "type") : null;

            if (outerType == "session_meta" && payload.ValueKind == JsonValueKind.Object)
            {
                threadId = String(payload, "id");
                if (threadId is not null)
                {
                    var conversation = GetConversation(conversations, threadId);
                    conversation.Diagnostics.AddRange(pending);
                    pending.Clear();
                }
                omitted++;
                return;
            }

            if (outerType == "response_item" && payloadType == "message")
            {
                var role = String(payload, "role");
                if (role is not ("user" or "assistant") || threadId is null)
                {
                    omitted++;
                    return;
                }

                var body = ExtractVisibleText(payload, role);
                if (body is null)
                {
                    omitted++;
                    return;
                }

                if (InternalOrchestrationContext.TryClassify(body, out var contextKind))
                {
                    omitted++;
                    GetConversation(conversations, threadId).Diagnostics.Add(new CanonicalDiagnostic(
                        0,
                        "internal-orchestration-context",
                        "omitted-" + contextKind,
                        source.Generation,
                        start,
                        end,
                        sourceHash,
                        refs));
                    return;
                }

                var timestamp = ParseTimestamp(String(root, "timestamp"));
                var stableEventId = String(payload, "id");
                var eventId = stableEventId ?? $"raw:{source.Generation}:{start}";
                var messageId = MessageId(source.Provider, threadId, stableEventId, source.Generation, start, role, sourceHash);
                GetConversation(conversations, threadId).Messages.Add(new CanonicalMessage(
                    messageId,
                    "openai-local:" + threadId,
                    0,
                    role,
                    timestamp,
                    timestamp,
                    eventId,
                    sourceHash,
                    role == "user" ? "user" : "assistant-visible",
                    source.Provider,
                    source.Generation,
                    start,
                    end,
                    refs,
                    body));
                return;
            }

            if (IsKnownNonVisible(outerType, payloadType))
            {
                omitted++;
                return;
            }

            unknown++;
            pending.Add(new CanonicalDiagnostic(0, "unknown-event", "omitted-visibility-uncertain", source.Generation, start, end, sourceHash, refs));
        }
        catch (JsonException)
        {
            malformed++;
            pending.Add(new CanonicalDiagnostic(0, "malformed-event", "omitted-malformed", source.Generation, start, end, sourceHash, refs));
        }
    }

    private static string? ExtractVisibleText(JsonElement payload, string role)
    {
        if (!payload.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return null;
        var parts = new List<string>();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var type = String(item, "type");
            var eligible = role == "user" ? type is "input_text" or "text" : type is "output_text" or "text";
            if (eligible && item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
            {
                parts.Add(text.GetString() ?? string.Empty);
            }
        }

        return parts.Count == 0 ? null : string.Join("\n", parts).Replace("\r\n", "\n").Replace('\r', '\n');
    }

    private static bool IsKnownNonVisible(string outer, string? payload) =>
        outer is "session_meta" or "turn_context" or "event_msg" or "world_state" or "compacted" or "inter_agent_communication_metadata"
        || outer == "response_item" && payload is "reasoning" or "function_call" or "function_call_output" or "custom_tool_call"
            or "custom_tool_call_output" or "tool_search_call" or "tool_search_output" or "agent_message";

    private static IReadOnlyList<string> BuildRefs(RawSourceGeneration source, long start, long end) =>
        [$"rawref:{source.Provider}:{source.PathTag}:g{source.Generation}:{start}-{end}"];

    private static ConversationAccumulator GetConversation(IDictionary<string, ConversationAccumulator> items, string threadId)
    {
        if (!items.TryGetValue(threadId, out var item))
        {
            item = new ConversationAccumulator(threadId);
            items[threadId] = item;
        }
        return item;
    }

    private static string MessageId(
        string provider,
        string thread,
        string? stableEventId,
        int generation,
        long start,
        string role,
        string sourceHash)
    {
        var value = stableEventId is null
            ? string.Join("\0", "position", provider, thread, generation, start, role, sourceHash)
            : string.Join("\0", "event-id", provider, thread, stableEventId, role, sourceHash);
        return "msg_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..32];
    }

    private static string? String(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTime ParseTimestamp(string? value) =>
        DateTime.TryParse(value, null, System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : Epoch;

    private sealed class ConversationAccumulator(string threadId)
    {
        public string ThreadId { get; } = threadId;
        public List<CanonicalMessage> Messages { get; } = [];
        public List<CanonicalDiagnostic> Diagnostics { get; } = [];
    }
}
public static class InternalOrchestrationContext
{
    private static readonly HashSet<string> Roots = new(StringComparer.Ordinal)
    {
        "environment_context", "recommended_plugins", "app-context", "permissions instructions",
        "collaboration_mode", "apps_instructions", "plugins_instructions", "skills_instructions"
    };

    public static bool TryClassify(string text, out string kind)
    {
        kind = string.Empty;
        var remaining = text.AsSpan().Trim();
        var matched = new List<string>();
        while (!remaining.IsEmpty)
        {
            if (remaining[0] != '<') return false;
            var close = remaining.IndexOf('>');
            if (close <= 1) return false;
            var root = remaining.Slice(1, close - 1).ToString();
            if (!Roots.Contains(root)) return false;
            var closing = "</" + root + ">";
            var end = remaining.IndexOf(closing.AsSpan(), StringComparison.Ordinal);
            if (end < 0) return false;
            matched.Add(root);
            remaining = remaining[(end + closing.Length)..].Trim();
        }
        if (matched.Count == 0) return false;
        kind = string.Join("+", matched.Select(value => value.Replace(' ', '-')));
        return true;
    }
}