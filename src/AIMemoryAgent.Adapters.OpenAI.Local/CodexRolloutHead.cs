using System.Buffers;
using System.Text;
using System.Text.Json;

namespace AIMemoryAgent.Adapters.OpenAI.Local;

public enum CodexRolloutKind { Ordinary, ApprovalReview, AwaitingFirstUser }

public static class CodexRolloutHead
{
    public const int MaximumBytes = 64 * 1024;

    public static CodexRolloutKind Classify(Stream input)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(MaximumBytes);
        try
        {
            var count = input.ReadAtLeast(buffer.AsSpan(0, MaximumBytes), MaximumBytes, false);
            var remaining = buffer.AsSpan(0, count);
            var session = false;
            var hasAssistant = false;
            while (!remaining.IsEmpty)
            {
                var newline = remaining.IndexOf((byte)'\n');
                var line = newline < 0 ? remaining : remaining[..newline];
                var decision = Inspect(line, ref session, ref hasAssistant);
                if (decision is { } classified) return classified;
                if (newline < 0)
                {
                    if (HasTruncatedApproval(line)) return CodexRolloutKind.ApprovalReview;
                    break;
                }
                remaining = remaining[(newline + 1)..];
            }
            return session && !hasAssistant && count < MaximumBytes ? CodexRolloutKind.AwaitingFirstUser : CodexRolloutKind.Ordinary;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static CodexRolloutKind? Inspect(ReadOnlySpan<byte> line, ref bool session, ref bool hasAssistant)
    {
        try
        {
            var reader = new Utf8JsonReader(line);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("payload", out var payload)
                || payload.ValueKind != JsonValueKind.Object) return null;
            if (Is(root, "type", "session_meta"))
            {
                session = true;
                return CodexSessionClassification.IsApprovalMetadata(payload) ? CodexRolloutKind.ApprovalReview : null;
            }
            if (!Is(root, "type", "response_item") || !Is(payload, "type", "message")) return null;
            if (Is(payload, "role", "assistant")) hasAssistant = true;
            if (!Is(payload, "role", "user") || !payload.TryGetProperty("content", out var content)
                || content.ValueKind != JsonValueKind.Array) return null;
            var text = string.Join('\n', content.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object
                && (Is(item, "type", "input_text") || Is(item, "type", "text"))
                && item.TryGetProperty("text", out var body) && body.ValueKind == JsonValueKind.String)
                .Select(item => item.GetProperty("text").GetString()));
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (!CodexSessionClassification.TryClassify(text, out var kind)) return CodexRolloutKind.Ordinary;
            return kind == CodexSessionClassification.ApprovalReview ? CodexRolloutKind.ApprovalReview : null;
        }
        catch (JsonException) { return null; }
    }

    private static bool HasTruncatedApproval(ReadOnlySpan<byte> line)
    {
        // The first user event can itself exceed the head budget. Confirm its JSON fields
        // before inspecting the start of the unfinished input_text token.
        var reader = new Utf8JsonReader(line, isFinalBlock: false, state: default);
        var response = false;
        var payload = false;
        var user = false;
        var message = false;
        var content = false;
        var textItem = false;
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    if (reader.CurrentDepth == 1) payload = false;
                    if (reader.CurrentDepth == 3) textItem = false;
                }
                if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == 2) content = false;
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                var name = reader.ValueSpan;
                var depth = reader.CurrentDepth;
                var start = (int)reader.BytesConsumed;
                var isText = response && payload && message && user && content && textItem && depth == 4
                    && name.SequenceEqual("text"u8);
                if (!reader.Read()) return isText && HasApprovalOpening(line[start..]);
                if (depth == 1 && name.SequenceEqual("type"u8))
                    response = IsString(ref reader, "response_item"u8);
                if (depth == 1 && name.SequenceEqual("payload"u8))
                    payload = reader.TokenType == JsonTokenType.StartObject;
                if (payload && depth == 2 && name.SequenceEqual("role"u8)) user = IsString(ref reader, "user"u8);
                if (payload && depth == 2 && name.SequenceEqual("type"u8)) message = IsString(ref reader, "message"u8);
                if (payload && depth == 2 && name.SequenceEqual("content"u8)) content = reader.TokenType == JsonTokenType.StartArray;
                if (content && depth == 4 && name.SequenceEqual("type"u8))
                    textItem = IsString(ref reader, "input_text"u8) || IsString(ref reader, "text"u8);
                if (isText && reader.TokenType == JsonTokenType.String && reader.GetString() is { } text
                    && !string.IsNullOrWhiteSpace(text))
                    return CodexSessionClassification.IsApprovalPrompt(text.AsSpan().TrimStart());
            }
        }
        catch (JsonException) { }
        return false;
    }

    private static bool HasApprovalOpening(ReadOnlySpan<byte> value)
    {
        var start = 0;
        while (start < value.Length && value[start] is (byte)' ' or (byte)'\t') start++;
        if (start == value.Length || value[start++] != (byte)'"') return false;
        while (start < value.Length)
        {
            if (value[start] == (byte)' ') start++;
            else if (value[start..].StartsWith("\\n"u8) || value[start..].StartsWith("\\r"u8)
                     || value[start..].StartsWith("\\t"u8)) start += 2;
            else break;
        }
        return CodexSessionClassification.IsApprovalPrompt(Encoding.UTF8.GetString(value.Slice(start, Math.Min(128, value.Length - start))));
    }

    private static bool Is(JsonElement value, string name, string expected) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && field.ValueEquals(expected);

    private static bool IsString(ref Utf8JsonReader reader, ReadOnlySpan<byte> value) =>
        reader.TokenType == JsonTokenType.String && reader.ValueTextEquals(value);
}
