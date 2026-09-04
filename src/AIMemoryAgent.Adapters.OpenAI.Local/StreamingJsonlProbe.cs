using System.Buffers;
using System.Text;
using System.Text.Json;

namespace AIMemoryAgent.Adapters.OpenAI.Local;

public sealed class StreamingJsonlProbe
{
    public const int DefaultMaximumLineBytes = 16 * 1024 * 1024;
    private const int ReadBufferBytes = 64 * 1024;

    public JsonlProbeResult Probe(string path, int maximumLineBytes = DefaultMaximumLineBytes)
    {
        if (maximumLineBytes < 256)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumLineBytes), "The line limit must be at least 256 bytes.");
        }

        long complete = 0;
        long malformed = 0;
        long oversized = 0;
        long pendingBytes = 0;
        long users = 0;
        long assistants = 0;
        var eventKinds = new Dictionary<string, long>(StringComparer.Ordinal);
        var keySets = new HashSet<string>(StringComparer.Ordinal);
        var line = new ArrayBufferWriter<byte>(Math.Min(maximumLineBytes, ReadBufferBytes));
        var discardingOversizedLine = false;
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);

        try
        {
            using var stream = OpenReadShared(path);
            int bytesRead;
            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                var chunk = buffer.AsSpan(0, bytesRead);
                var position = 0;
                while (position < chunk.Length)
                {
                    var newlineIndex = chunk[position..].IndexOf((byte)'\n');
                    var endsLine = newlineIndex >= 0;
                    var segmentLength = endsLine ? newlineIndex : chunk.Length - position;
                    var segment = chunk.Slice(position, segmentLength);

                    if (!discardingOversizedLine)
                    {
                        if (line.WrittenCount + segment.Length <= maximumLineBytes)
                        {
                            line.Write(segment);
                        }
                        else
                        {
                            discardingOversizedLine = true;
                            line.Clear();
                        }
                    }

                    position += segmentLength + (endsLine ? 1 : 0);
                    if (!endsLine)
                    {
                        continue;
                    }

                    complete++;
                    if (discardingOversizedLine)
                    {
                        oversized++;
                    }
                    else
                    {
                        var payload = TrimCarriageReturn(line.WrittenSpan);
                        if (!TryInspect(payload, eventKinds, keySets, ref users, ref assistants))
                        {
                            malformed++;
                        }
                    }

                    discardingOversizedLine = false;
                    line.Clear();
                }
            }

            pendingBytes = discardingOversizedLine ? maximumLineBytes + 1L : line.WrittenCount;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var schemaComponents = keySets.Select(keys => "keys:" + keys)
            .Concat(eventKinds.Keys.Select(kind => "kind:" + kind));

        return new JsonlProbeResult(
            complete,
            malformed,
            oversized,
            pendingBytes > 0,
            pendingBytes,
            users,
            assistants,
            eventKinds.Freeze(),
            keySets,
            Sanitization.Fingerprint(schemaComponents));
    }

    public AggregateProbeResult ProbeAll(IEnumerable<SourceFile> files, int maximumLineBytes = DefaultMaximumLineBytes)
    {
        var count = 0;
        long bytes = 0;
        long lines = 0;
        long malformed = 0;
        long oversized = 0;
        var partial = 0;
        long users = 0;
        long assistants = 0;
        var kinds = new Dictionary<string, long>(StringComparer.Ordinal);
        var schemaShapes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var result = Probe(file.FullPath, maximumLineBytes);
            count++;
            bytes += file.Length;
            lines += result.CompleteLines;
            malformed += result.MalformedLines;
            oversized += result.OversizedLines;
            partial += result.HasPendingPartialLine ? 1 : 0;
            users += result.VisibleUserMessages;
            assistants += result.VisibleAssistantMessages;
            schemaShapes.Add(result.SchemaFingerprint);
            foreach (var pair in result.EventKinds)
            {
                kinds[pair.Key] = kinds.GetValueOrDefault(pair.Key) + pair.Value;
            }
        }

        var components = schemaShapes.Select(shape => "shape:" + shape)
            .Concat(kinds.Keys.Select(kind => "kind:" + kind));
        return new AggregateProbeResult(
            count,
            bytes,
            lines,
            malformed,
            oversized,
            partial,
            users,
            assistants,
            kinds.Freeze(),
            Sanitization.Fingerprint(components));
    }

    internal static FileStream OpenReadShared(string path) => new(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete,
        ReadBufferBytes,
        FileOptions.SequentialScan);

    private static ReadOnlySpan<byte> TrimCarriageReturn(ReadOnlySpan<byte> value) =>
        value.Length > 0 && value[^1] == (byte)'\r' ? value[..^1] : value;

    private static bool TryInspect(
        ReadOnlySpan<byte> utf8,
        IDictionary<string, long> eventKinds,
        ISet<string> keySets,
        ref long users,
        ref long assistants)
    {
        if (utf8.IsEmpty)
        {
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(utf8, isFinalBlock: true, state: default);
            using var document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var root = document.RootElement;
            var keys = root.EnumerateObject().Select(property => Sanitization.SchemaToken(property.Name))
                .Order(StringComparer.Ordinal);
            keySets.Add(string.Join(",", keys));

            var outerType = TryString(root, "type") ?? TryString(root, "kind") ?? "unknown";
            var payload = root.TryGetProperty("payload", out var payloadValue) && payloadValue.ValueKind == JsonValueKind.Object
                ? payloadValue
                : default;
            var payloadType = payload.ValueKind == JsonValueKind.Object
                ? TryString(payload, "type") ?? TryString(payload, "kind")
                : null;
            var kind = Sanitization.SchemaToken(payloadType is null ? outerType : outerType + ":" + payloadType);
            eventKinds.TryGetValue(kind, out var existingKindCount);
            eventKinds[kind] = existingKindCount + 1;

            if (payload.ValueKind == JsonValueKind.Object && IsVisibleMessagePayload(payload, out var role))
            {
                if (role == "user") users++;
                if (role == "assistant") assistants++;
            }
            else if (IsVisibleMessagePayload(root, out role))
            {
                if (role == "user") users++;
                if (role == "assistant") assistants++;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsVisibleMessagePayload(JsonElement value, out string? role)
    {
        role = TryString(value, "role");
        if (role is not ("user" or "assistant"))
        {
            return false;
        }

        var type = TryString(value, "type");
        if (type is "reasoning" or "analysis")
        {
            return false;
        }

        if (value.TryGetProperty("content", out var content))
        {
            return ContainsVisibleText(content);
        }

        return value.TryGetProperty("text", out var text)
            && text.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(text.GetString());
    }

    private static bool ContainsVisibleText(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
        {
            return !string.IsNullOrEmpty(content.GetString());
        }

        if (content.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(item.GetString()))
            {
                return true;
            }

            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var itemType = TryString(item, "type");
            if (itemType is "reasoning" or "analysis")
            {
                continue;
            }

            if (item.TryGetProperty("text", out var text)
                && text.ValueKind == JsonValueKind.String
                && !string.IsNullOrEmpty(text.GetString()))
            {
                return true;
            }
        }

        return false;
    }

    private static string? TryString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
