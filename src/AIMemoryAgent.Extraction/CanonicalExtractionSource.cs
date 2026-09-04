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

    public CanonicalExtractionSource(string canonicalRoot, IPendingExtractionQueue queue)
    {
        _root = Path.GetFullPath(canonicalRoot);
        _conversations = Path.Combine(_root, "conversations");
        _queue = queue;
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

            var projectKey = ReadValue(Path.Combine(conversationDirectory, "conversation.md"), "Project-Key") ?? "none";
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
            parsed.Body);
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
