using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AIMemoryAgent.Canonical;
using AIMemoryAgent.RawArchive;

namespace AIMemoryAgent.Adapters.WebExport.Raw;

public sealed class WebExportCanonicalAdapter(string rawRoot)
{
    private const string Provider = "web-export-md-v1";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex ExportName = new(@"\A(chatgpt|claude|gemini)-([A-Za-z0-9_-]+)\.md\z");
    private static readonly Regex VisibleCount = new(@"^- \*\*(?:Visible messages|可见消息数):\*\* ([0-9]+)$");
    private static readonly Regex Footer = new(@"^\*(?:Exported from .+ on |由 .+ 导出于 )(\S+)\*$");
    private static readonly string[] TimestampFormats = ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"];
    private readonly RawSnapshotReader _reader = new(rawRoot);

    public CanonicalBuildResult Build(Action<int, int>? progress = null, CancellationToken cancellationToken = default)
    {
        var snapshot = _reader.Pin(Provider);
        var items = new List<CanonicalConversation>();
        var groups = snapshot.Sources.Select(source => (Source: source, Name: ReadExportName(source)))
            .GroupBy(item => item.Name.Value, StringComparer.Ordinal).ToArray();
        progress?.Invoke(0, groups.Length);
        foreach (var group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (source, name) = group.OrderByDescending(item => item.Source.Generation)
                .ThenByDescending(item => item.Source.Segments[0].CreatedUtc).First();

            using var document = new MemoryStream();
            foreach (var segment in source.Segments)
            {
                using var input = _reader.OpenObject(segment);
                input.CopyTo(document);
            }

            var bytes = document.GetBuffer().AsSpan(0, checked((int)document.Length));
            items.Add(Parse(source, name.Groups[1].Value, name.Groups[2].Value, bytes));
            progress?.Invoke(items.Count, groups.Length);
        }

        var ordered = items.OrderBy(item => item.ConversationId, StringComparer.Ordinal).ToArray();
        return new CanonicalBuildResult(
            snapshot.SnapshotId, snapshot.RawBytes, snapshot.RawObjects, snapshot.Manifests,
            ordered.Length,
            ordered.Sum(item => item.Messages.Count(message => message.Role == "user")),
            ordered.Sum(item => item.Messages.Count(message => message.Role == "assistant")),
            ordered.Sum(item => item.Diagnostics.Count),
            OmittedKnownEvents: ordered.Sum(item => item.Diagnostics.Count(diagnostic => diagnostic.Status == "omitted")),
            UnknownEvents: 0,
            PartialConversations: ordered.Count(item => item.Coverage == "partial"),
            DuplicateMessageIds: 0,
            ProvenanceFailures: 0,
            HiddenReasoningLeakage: 0,
            InternalOrchestrationLeakage: 0,
            OversizedEvents: 0,
            MalformedEvents: ordered.Sum(item => item.Diagnostics.Count(diagnostic => diagnostic.Kind == "invalid-utf8")),
            PeakWorkingSetBytes: 0,
            Items: ordered);
    }

    private static Match ReadExportName(RawSourceGeneration source)
    {
        var name = ExportName.Match(Path.GetFileName(source.Segments[0].SourcePathOriginal));
        return name.Success ? name : throw new InvalidDataException("Web export Raw manifest has an invalid source filename.");
    }

    private static CanonicalConversation Parse(RawSourceGeneration source, string platform, string threadId, ReadOnlySpan<byte> bytes)
    {
        var conversationId = $"web-{platform}:{threadId}";
        var messages = new List<CanonicalMessage>();
        var diagnostics = new List<CanonicalDiagnostic>();
        var partial = false;
        Line[] lines;
        try
        {
            lines = ReadLines(bytes);
        }
        catch (DecoderFallbackException)
        {
            diagnostics.Add(Diagnostic(source, bytes, 0, bytes.Length, "invalid-utf8", "malformed"));
            return new CanonicalConversation(conversationId, $"web-export-{platform}", threadId,
                DateTime.UnixEpoch, DateTime.UnixEpoch, "none", "local-unknown", "partial", messages, diagnostics);
        }

        var limit = PreviousNonBlank(lines, lines.Length - 1) + 1;
        var separator = PreviousNonBlank(lines, limit - 2);
        if (separator >= 0 && lines[separator] is { OutsideFence: true, Text: "---" }
            && lines[limit - 1].OutsideFence
            && Footer.Match(lines[limit - 1].Text) is { Success: true } footer
            && TryTimestamp(footer.Groups[1].Value, out _))
        {
            limit = separator;
        }

        var candidates = new List<Header>();
        for (var i = 0; i < limit; i++)
        {
            if (!lines[i].OutsideFence) continue;
            var text = lines[i].Text;
            string? role = text switch
            {
                _ when text.StartsWith("### 👤 ", StringComparison.Ordinal) => "user",
                _ when text.StartsWith("### 🤖 ", StringComparison.Ordinal) => "assistant",
                _ when text.StartsWith("### ⚙️ ", StringComparison.Ordinal) => "system",
                _ => null
            };
            if (role is null) continue;

            var next = NextNonBlank(lines, i + 1, limit);
            var hasModel = next < limit && lines[next] is { OutsideFence: true, Text: var model }
                && model.StartsWith("*Model: ", StringComparison.Ordinal) && model.EndsWith('*');
            if (hasModel) next = NextNonBlank(lines, next + 1, limit);
            if (next < limit && lines[next] is { OutsideFence: true, Text: var time }
                && time.Length > 2 && time[0] == '*' && time[^1] == '*'
                && TryTimestamp(time[1..^1], out var timestamp))
            {
                candidates.Add(new Header(i, next + 1, role, timestamp, true));
            }
            else
            {
                var hasExportLayout = hasModel || (i + 1 < limit && string.IsNullOrWhiteSpace(lines[i + 1].Text));
                candidates.Add(new Header(i, hasModel ? next : i + 1, role, null, hasExportLayout));
            }
        }

        var bodyLimit = limit;
        var lastContent = PreviousNonBlank(lines, limit - 1);
        var lastTimed = candidates.FindLastIndex(header => header.Timestamp is not null);
        var afterLastTimed = lastTimed < 0 ? 0 : candidates[lastTimed].LineIndex + 1;
        for (var i = afterLastTimed; i < limit; i++)
        {
            if (!lines[i].OutsideFence) continue;
            var next = NextNonBlank(lines, i + 1, limit);
            if (lines[i].Text is "## 工件" or "## Artifacts" && next < limit
                && lines[next] is { OutsideFence: true, Text: var note }
                && note.Length > 2 && note[0] == '_' && note[^1] == '_')
            {
                bodyLimit = i;
                diagnostics.Add(Diagnostic(source, bytes, lines[i].Offset, Offset(lines, limit, bytes.Length),
                    "artifacts", "omitted"));
                break;
            }

            if (lines[i].Text == "## Tool activity" && next < limit
                && lines[lastContent] is { OutsideFence: true, Text: var summary }
                && summary.StartsWith("Coverage: ", StringComparison.Ordinal)
                && summary.EndsWith(". Only provider-exposed events are represented.", StringComparison.Ordinal))
            {
                bodyLimit = i;
                diagnostics.Add(Diagnostic(source, bytes, lines[i].Offset, Offset(lines, limit, bytes.Length),
                    "tool-activity", "omitted"));
                break;
            }
        }

        candidates.RemoveAll(header => header.LineIndex >= bodyLimit);
        var preambleEnd = candidates.Count == 0 ? bodyLimit : candidates[0].LineIndex;
        int? declaredCount = null;
        for (var i = 0; i < preambleEnd; i++)
        {
            if (lines[i].OutsideFence && VisibleCount.Match(lines[i].Text) is { Success: true } count
                && int.TryParse(count.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var declared))
            {
                declaredCount = declared;
                break;
            }
        }

        var dated = candidates.Count(header => header.Role != "system" && header.Timestamp is not null);
        var possible = candidates.Count(header => header.Role != "system" && header.HasExportLayout);
        // Recover undated turns only when the export's message count corroborates all candidate headers.
        var recoverMissingTimes = declaredCount == possible && possible > dated;
        var headers = candidates.Where(header => header.Timestamp is not null
            || (recoverMissingTimes && header.Role != "system" && header.HasExportLayout)).ToArray();
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < headers.Length; i++)
        {
            var header = headers[i];
            var endLine = i + 1 < headers.Length ? headers[i + 1].LineIndex : bodyLimit;
            var start = lines[header.LineIndex].Offset;
            var end = Offset(lines, endLine, bytes.Length);
            if (header.Role == "system")
            {
                diagnostics.Add(Diagnostic(source, bytes, start, end, "system-message", "omitted"));
                continue;
            }

            var timestamp = header.Timestamp ?? DateTime.UnixEpoch;
            if (header.Timestamp is null)
            {
                partial = true;
                diagnostics.Add(Diagnostic(source, bytes, start, end, "missing-timestamp", "epoch"));
            }

            var sequence = messages.Count + 1;
            var bodyStart = NextNonBlank(lines, header.BodyIndex, endLine);
            var bodyEnd = endLine;
            while (bodyEnd > bodyStart && string.IsNullOrWhiteSpace(lines[bodyEnd - 1].Text)) bodyEnd--;
            var body = string.Join('\n', lines[bodyStart..bodyEnd].Select(line => line.Text));
            var key = FormattableString.Invariant($"{header.Role}|{timestamp:O}|{Hash(Utf8.GetBytes(body))}");
            var occurrence = occurrences.GetValueOrDefault(key) + 1;
            occurrences[key] = occurrence;
            var idInput = FormattableString.Invariant($"{conversationId}|{key}|{occurrence}");
            messages.Add(new CanonicalMessage(
                "msg_" + Hash(Utf8.GetBytes(idInput))[..32], conversationId, sequence, header.Role,
                timestamp, timestamp, $"raw:{source.Generation}:{start}", "sha256:" + Hash(bytes[start..end]),
                header.Role == "user" ? "user" : "assistant-visible", source.Provider, source.Generation,
                start, end, References(source, start, end), body));
        }

        if (declaredCount is { } expected && expected != messages.Count)
        {
            partial = true;
            diagnostics.Add(Diagnostic(source, bytes, 0, Offset(lines, preambleEnd, bytes.Length),
                "visible-message-count-mismatch", "partial"));
        }

        var times = messages.Select(message => message.TimestampUtc).Where(time => time != DateTime.UnixEpoch).ToArray();
        return new CanonicalConversation(
            conversationId, $"web-export-{platform}", threadId,
            times.Length == 0 ? DateTime.UnixEpoch : times.Min(), times.Length == 0 ? DateTime.UnixEpoch : times.Max(),
            "none", "local-unknown", partial ? "partial" : "complete", messages,
            diagnostics.OrderBy(diagnostic => diagnostic.SourceByteStart)
                .Select((diagnostic, index) => diagnostic with { Sequence = index + 1 }).ToArray());
    }

    private static Line[] ReadLines(ReadOnlySpan<byte> bytes)
    {
        var lines = new List<Line>();
        char fence = '\0';
        var fenceLength = 0;
        for (var start = 0; start < bytes.Length;)
        {
            var newline = bytes[start..].IndexOf((byte)'\n');
            var end = newline < 0 ? bytes.Length : start + newline;
            var text = Utf8.GetString(bytes[start..end]).TrimEnd('\r');
            if (start == 0) text = text.TrimStart('\uFEFF');
            var candidate = text.AsSpan().TrimStart(' ');
            var run = 0;
            if (text.Length - candidate.Length <= 3 && !candidate.IsEmpty && candidate[0] is '\x60' or '~')
            {
                while (run < candidate.Length && candidate[run] == candidate[0]) run++;
            }

            var outsideFence = fenceLength == 0;
            if (outsideFence && run >= 3 && (candidate[0] != '\x60' || !candidate[run..].Contains('\x60')))
            {
                fence = candidate[0];
                fenceLength = run;
                outsideFence = false;
            }
            else if (!outsideFence && run >= fenceLength && candidate[0] == fence && candidate[run..].Trim().IsEmpty)
            {
                fenceLength = 0;
            }

            lines.Add(new Line(text, start, outsideFence));
            start = end + 1;
        }

        return lines.ToArray();
    }

    private static int NextNonBlank(Line[] lines, int index, int limit)
    {
        while (index < limit && string.IsNullOrWhiteSpace(lines[index].Text)) index++;
        return index;
    }

    private static int PreviousNonBlank(Line[] lines, int index)
    {
        while (index >= 0 && string.IsNullOrWhiteSpace(lines[index].Text)) index--;
        return index;
    }

    private static bool TryTimestamp(string value, out DateTime timestamp) =>
        DateTime.TryParseExact(value, TimestampFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out timestamp);

    private static int Offset(Line[] lines, int index, int length) => index < lines.Length ? lines[index].Offset : length;

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string[] References(RawSourceGeneration source, int start, int end) =>
        [FormattableString.Invariant($"rawref:{source.Provider}:{source.PathTag}:g{source.Generation}:{start}-{end}")];

    private static CanonicalDiagnostic Diagnostic(RawSourceGeneration source, ReadOnlySpan<byte> bytes,
        int start, int end, string kind, string status) =>
        new(1, kind, status, source.Generation, start, end, "sha256:" + Hash(bytes[start..end]), References(source, start, end));

    private sealed record Line(string Text, int Offset, bool OutsideFence);
    private sealed record Header(int LineIndex, int BodyIndex, string Role, DateTime? Timestamp, bool HasExportLayout);
}
