using System.Security.Cryptography;
using System.Text;
using AIMemoryAgent.Canonical;
using AIMemoryAgent.MemoryCore;

namespace AIMemoryAgent.Extraction;

public sealed class CanonicalExtractionSource : ICanonicalExtractionSource
{
    private readonly string _root;
    private readonly string _conversations;
    private readonly IPendingExtractionQueue _queue;
    private readonly Func<string, string> _sourceLabel;

    public CanonicalExtractionSource(string canonicalRoot, IPendingExtractionQueue queue, Func<string, string>? sourceLabel = null)
    {
        _root = Path.GetFullPath(canonicalRoot);
        _conversations = Path.Combine(_root, "conversations");
        _queue = queue;
        _sourceLabel = sourceLabel ?? (key => key);
    }

    public int Reconcile()
    {
        if (!Directory.Exists(_conversations)) return 0;
        using var corpusLock = CanonicalCorpusLock.AcquireRead(_root);
        var verifier = new CanonicalIntegrityVerifier();
        var discovered = new List<PendingExtractionWork>();
        foreach (var conversationDirectory in Directory.EnumerateDirectories(
                     _conversations, "conv_*", SearchOption.TopDirectoryOnly)
                 .Order(StringComparer.Ordinal))
        {
            if (!verifier.VerifyConversation(conversationDirectory).Passed)
            {
                throw new ExtractionSourceException(
                    "EXTRACTION_CANONICAL_INTEGRITY_FAILED",
                    "Canonical conversation integrity check failed.");
            }

            var metadata = ReadConversationValues(conversationDirectory);
            if (metadata.GetValueOrDefault("Coverage") == CanonicalConversation.InternalCoverage) continue;
            var projectKey = metadata.GetValueOrDefault("Project-Key") ?? "none";
            foreach (var messagePath in Directory.EnumerateFiles(
                         Path.Combine(conversationDirectory, "messages"), "*.md", SearchOption.TopDirectoryOnly)
                     .Order(StringComparer.Ordinal))
            {
                var parsed = ParseMessage(messagePath);
                var relative = Path.GetRelativePath(_root, messagePath).Replace('\\', '/');
                var contentHash = HashFile(messagePath);
                var workId = "work_" + Hex(parsed.MessageId + "\0" + contentHash)[..32];
                discovered.Add(new PendingExtractionWork(
                    workId,
                    relative,
                    contentHash,
                    parsed.ConversationId,
                    parsed.MessageId,
                    parsed.Sequence,
                    parsed.Role,
                    parsed.TimestampUtc,
                    projectKey,
                    parsed.SourceHash,
                    parsed.RawRefs,
                    PendingWorkStatus.Pending));
            }
        }

        return _queue.Reconcile(discovered);
    }

    public ExtractionInput Read(PendingExtractionWork work)
    {
        using var corpusLock = CanonicalCorpusLock.AcquireRead(_root);
        var path = Path.GetFullPath(Path.Combine(
            _root,
            work.CanonicalRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = _root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw Failure(
                "EXTRACTION_CANONICAL_INTEGRITY_FAILED",
                "CanonicalPathEscape",
                work,
                null,
                "Pending work points outside the committed Canonical root.");
        }

        var conversationDirectory = Path.GetDirectoryName(Path.GetDirectoryName(path)!)!;
        if (Directory.Exists(conversationDirectory)
            && !new CanonicalIntegrityVerifier().VerifyConversation(conversationDirectory).Passed)
            throw Failure(
                "EXTRACTION_CANONICAL_INTEGRITY_FAILED",
                "CanonicalCorruption",
                work,
                File.Exists(path) ? HashFile(path) : null,
                "Committed Canonical conversation failed its integrity manifest.");

        var actualHash = File.Exists(path) ? HashFile(path) : null;
        if (actualHash != work.CanonicalContentHash)
            throw Failure(
                "EXTRACTION_CANONICAL_STALE_REVISION",
                "StaleQueueRevision",
                work,
                actualHash,
                "Pending work references an older coherent Canonical revision.");

        var parsed = ParseMessage(path);
        if (parsed.MessageId != work.MessageId
            || parsed.ConversationId != work.ConversationId
            || parsed.SourceHash != work.SourceHash)
        {
            throw Failure(
                "EXTRACTION_CANONICAL_STALE_REVISION",
                "StaleQueueProvenance",
                work,
                actualHash,
                "Canonical provenance changed after pending work was committed.");
        }

        return new ExtractionInput(
            work.WorkId,
            work.ConversationId,
            work.MessageId,
            work.Role,
            work.TimestampUtc,
            work.ProjectKey,
            work.SourceHash,
            work.RawRefs,
            parsed.Body,
            ReadSourceContext(conversationDirectory, parsed.Body, _sourceLabel));
    }

    public IReadOnlyList<ModelConversationInfo> ListModelConversations()
    {
        if (!Directory.Exists(_conversations)) return [];
        using var corpusLock = CanonicalCorpusLock.AcquireRead(_root);
        return Directory.EnumerateDirectories(_conversations, "conv_*")
            .Select(ReadModelInfo).OfType<ModelConversationInfo>().OrderByDescending(info => info.LastSeenUtc)
            .ThenBy(info => info.Id, StringComparer.Ordinal).ToArray();
    }

    public ModelConversation ReadModelConversation(string conversationId)
    {
        using var corpusLock = CanonicalCorpusLock.AcquireRead(_root);
        var directory = Path.Combine(_conversations, "conv_" + Hex(conversationId)[..24]);
        if (!new CanonicalIntegrityVerifier().VerifyConversation(directory).Passed)
            throw new ExtractionSourceException("EXTRACTION_CANONICAL_INTEGRITY_FAILED", "标准对话完整性校验失败。");
        var info = ReadModelInfo(directory) ?? throw new ExtractionSourceException(
            "EXTRACTION_INTERNAL_CONVERSATION", "内部编排对话不参与记忆提炼。");
        if (info.Id != conversationId) throw new InvalidDataException("标准对话标识不一致。");
        var messages = Directory.EnumerateFiles(Path.Combine(directory, "messages"), "*.md")
            .Select(ParseMessage).OrderBy(message => message.Sequence).Select(message =>
                new ModelMessage(message.Role, message.TimestampUtc, message.Body,
                    new MemorySourceReference(message.ConversationId, message.MessageId, message.SourceHash, message.RawRefs))).ToArray();
        var first = messages.FirstOrDefault(message => message.Role == "user");
        var titleLine = first?.Body.Split('\n').FirstOrDefault(line => !string.IsNullOrWhiteSpace(line)) ?? "";
        var title = string.Concat(titleLine.Trim().EnumerateRunes().Take(80));
        return new ModelConversation(info, new MemorySourceContext(info.Source, _sourceLabel(info.Source), title, ""), messages);
    }

    private static ModelConversationInfo? ReadModelInfo(string directory)
    {
        var values = ReadConversationValues(directory);
        if (values.GetValueOrDefault("Coverage") == CanonicalConversation.InternalCoverage) return null;
        if (!DateTimeOffset.TryParse(Required(values, "Last-Seen-UTC"), out var last))
            throw new InvalidDataException("标准对话时间无效。");
        return new ModelConversationInfo(Required(values, "Conversation-ID"),
            values.GetValueOrDefault("Project-Key") ?? "none", Required(values, "Source"), last.UtcDateTime);
    }

    private static Dictionary<string, string> ReadConversationValues(string directory) =>
        ParseValues(File.ReadAllText(Path.Combine(directory, "conversation.md"), new UTF8Encoding(false, true)));

    internal static MemorySourceContext FindSourceContext(string canonicalRoot, MemorySourceReference reference, Func<string, string> sourceLabel)
    {
        var directory = Path.Combine(canonicalRoot, "conversations", "conv_" + Hex(reference.ConversationId)[..24]);
        if (!Directory.Exists(directory) || !new CanonicalIntegrityVerifier().VerifyConversation(directory).Passed)
            return MemorySourceContext.Unknown;
        foreach (var path in Directory.EnumerateFiles(Path.Combine(directory, "messages"), "*.md"))
        {
            var message = ParseMessage(path);
            if (message.ConversationId == reference.ConversationId && message.MessageId == reference.MessageId
                && message.SourceHash == reference.SourceHash)
                return ReadSourceContext(directory, message.Body, sourceLabel);
        }
        return MemorySourceContext.Unknown;
    }

    private static MemorySourceContext ReadSourceContext(string directory, string body, Func<string, string> sourceLabel)
    {
        var source = ReadValue(Path.Combine(directory, "conversation.md"), "Source") ?? "unknown";
        var firstUser = Directory.EnumerateFiles(Path.Combine(directory, "messages"), "*_user.md")
            .Order(StringComparer.Ordinal).FirstOrDefault();
        var firstLine = firstUser is null ? "" : ParseMessage(firstUser).Body.Split('\n')
            .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line)) ?? "";
        var title = string.Concat(firstLine.Trim().EnumerateRunes().Take(80));
        var excerpt = string.Concat(body.Trim().EnumerateRunes().Take(200));
        return new MemorySourceContext(source, sourceLabel(source), title, excerpt);
    }

    private static ParsedMessage ParseMessage(string path)
    {
        var text = File.ReadAllText(path, new UTF8Encoding(false, true))
            .Replace("\r\n", "\n").Replace('\r', '\n');
        var separator = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (separator < 0) throw new InvalidDataException("Canonical message metadata separator is missing.");
        var header = text[..separator];
        var values = ParseValues(header);
        var messageId = Required(values, "Message-ID");
        var conversationId = Required(values, "Conversation-ID");
        var role = Required(values, "Role");
        var sourceHash = Required(values, "Source-Hash");
        if (role is not ("user" or "assistant"))
        {
            throw new InvalidDataException("Canonical message role is invalid.");
        }

        if (!int.TryParse(Required(values, "Sequence"), out var sequence)
            || !DateTime.TryParse(Required(values, "Timestamp-UTC"), out var timestamp))
        {
            throw new InvalidDataException("Canonical message ordering metadata is invalid.");
        }

        var refs = Required(values, "Raw-Refs")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (refs.Length == 0) throw new InvalidDataException("Canonical message Raw-Refs are missing.");
        return new ParsedMessage(
            messageId,
            conversationId,
            sequence,
            role,
            timestamp.ToUniversalTime(),
            sourceHash,
            refs,
            text[(separator + 2)..]);
    }

    private static string? ReadValue(string path, string key)
    {
        var values = ParseValues(File.ReadAllText(path, new UTF8Encoding(false, true)));
        return values.GetValueOrDefault(key);
    }

    private static Dictionary<string, string> ParseValues(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0 || line.StartsWith("<!--", StringComparison.Ordinal)) continue;
            values[line[..colon]] = line[(colon + 1)..].TrimStart();
        }

        return values;
    }

    private static string Required(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidDataException($"Canonical message field is missing: {key}");

    private static string HashFile(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }

    private static string Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static ExtractionSourceException Failure(
        string code,
        string category,
        PendingExtractionWork work,
        string? actualHash,
        string message) => new(code, message, new ExtractionFailureDetail(
            code,
            category,
            work.WorkId,
            work.CanonicalRelativePath,
            work.ConversationId,
            work.MessageId,
            work.CanonicalContentHash,
            actualHash,
            work.SourceHash,
            work.RawRefs));

    private sealed record ParsedMessage(
        string MessageId,
        string ConversationId,
        int Sequence,
        string Role,
        DateTime TimestampUtc,
        string SourceHash,
        string[] RawRefs,
        string Body);
}

public sealed class ExtractionSourceException(
    string code,
    string message,
    ExtractionFailureDetail? failureDetail = null) : IOException(message)
{
    public string Code { get; } = code;
    public ExtractionFailureDetail? FailureDetail { get; } = failureDetail;
}
