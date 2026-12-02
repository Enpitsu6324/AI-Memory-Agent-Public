using System.Security.Cryptography;
using System.Text;
using AIMemoryAgent.Access;
using AIMemoryAgent.Canonical;
using AIMemoryAgent.MemoryCore;

namespace AIMemoryAgent.SearchIndex;

internal sealed record CorpusDocument(
    string DocumentId, LibraryContentType ContentType, string RecordOrigin, string Source, string Project,
    LibraryRole? Role, string Title, DateTime OccurredUtc, DateTime UpdatedUtc, string? MemoryStatus,
    string Body, string SearchText, string? ConversationId, string? MessageId, int? Sequence,
    string? MemoryId, string? Coverage, string? SourceHash, string[] RawReferences,
    string[] EvidenceMessageIds, string SourceVersion);

internal sealed class MarkdownCorpusScanner
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly string _canonicalRoot;
    private readonly Func<VaultMemoryStore> _vault;
    private volatile IReadOnlyList<VaultDiagnostic> _vaultDiagnostics = [];

    public IReadOnlyList<VaultDiagnostic> VaultDiagnostics => _vaultDiagnostics;
    public VaultMemory? ReadMemory(string id) => _vault().ReadMemory(id);

    public MarkdownCorpusScanner(string canonicalRoot, Func<VaultMemoryStore> vault)
    {
        _canonicalRoot = Path.GetFullPath(canonicalRoot);
        _vault = vault;
    }

    public IEnumerable<CorpusDocument> Scan(Action<int, int>? progress, CancellationToken cancellationToken)
    {
        var projects = new Dictionary<(string Source, string Project), (DateTime First, DateTime Last, int Messages)>();
        var localMessages = new HashSet<(string ConversationId, string MessageId, string Hash)>();
        var conversationOrigins = new Dictionary<string, (string Source, string Project)>(StringComparer.Ordinal);
        var conversations = Path.Combine(_canonicalRoot, "conversations");
        var directories = Directory.Exists(conversations)
            ? Directory.EnumerateDirectories(conversations, "conv_*", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal).ToArray() : [];
        var snapshot = progress is null ? null : _vault().ReadSnapshot();
        var total = directories.Length + (snapshot?.Memories.Count ?? 0);
        var processed = 0;
        progress?.Invoke(0, total);
        if (directories.Length > 0)
        {
            var verifier = new CanonicalIntegrityVerifier();
            foreach (var directory in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!verifier.VerifyConversation(directory).Passed)
                    throw new SearchIndexException("INDEX_CANONICAL_INTEGRITY_FAILED", "标准对话完整性检查失败，搜索索引未读取受影响内容。");

                var metadata = ParseMetadata(File.ReadAllText(Path.Combine(directory, "conversation.md"), StrictUtf8));
                var coverage = metadata.GetValueOrDefault("Coverage") ?? "unknown";
                if (coverage == CanonicalConversation.InternalCoverage)
                {
                    progress?.Invoke(++processed, total);
                    continue;
                }
                var conversationId = Required(metadata, "Conversation-ID");
                var source = Required(metadata, "Source");
                var project = metadata.GetValueOrDefault("Project-Key") ?? "none";
                var first = ParseUtc(metadata.GetValueOrDefault("First-Seen-UTC"));
                var last = ParseUtc(metadata.GetValueOrDefault("Last-Seen-UTC"));
                var parsed = Directory.EnumerateFiles(Path.Combine(directory, "messages"), "*.md")
                    .OrderBy(path => path, StringComparer.Ordinal).Select(ParseMessage).ToArray();
                var title = BuildConversationTitle(parsed.FirstOrDefault(item => item.Role == LibraryRole.User)?.Body);
                conversationOrigins[conversationId] = (source, project);
                if (project != "none")
                {
                    var key = (source, project);
                    projects[key] = projects.TryGetValue(key, out var value)
                        ? (value.First < first ? value.First : first, value.Last > last ? value.Last : last, value.Messages + parsed.Length)
                        : (first, last, parsed.Length);
                }

                foreach (var message in parsed)
                {
                    localMessages.Add((conversationId, message.MessageId, message.SourceHash));
                    var relative = Path.GetRelativePath(_canonicalRoot, message.Path).Replace(Path.DirectorySeparatorChar, '/');
                    yield return new CorpusDocument(
                        "conversation:" + message.MessageId, LibraryContentType.Conversation, "canonical",
                        source, project, message.Role, title, message.OccurredUtc, message.OccurredUtc, null,
                        message.Body, NormalizeSearch(message.Body), conversationId, message.MessageId,
                        message.Sequence, null, coverage, message.SourceHash, message.RawReferences, [],
                        HashFile(message.Path) + ":" + relative);
                }
                progress?.Invoke(++processed, total);
            }
        }

        foreach (var project in projects.OrderBy(item => item.Key.Source, StringComparer.Ordinal)
                     .ThenBy(item => item.Key.Project, StringComparer.Ordinal))
        {
            var id = "project:" + Hex(project.Key.Source + "\0" + project.Key.Project)[..32];
            var body = $"项目：{project.Key.Project}\n来源：{project.Key.Source}\n对话消息：{project.Value.Messages}";
            yield return new CorpusDocument(
                id, LibraryContentType.ProjectRecord, "project", project.Key.Source, project.Key.Project, null,
                project.Key.Project, project.Value.Last, project.Value.Last, null, body, NormalizeSearch(body),
                null, null, null, null, "derived", null, [], [],
                Hex(body + project.Value.Last.ToUniversalTime().ToString("O")));
        }

        var vault = snapshot ?? _vault().ReadSnapshot();
        _vaultDiagnostics = vault.Diagnostics;
        foreach (var memory in vault.Memories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var revision = memory.Current;
            var localEvidence = revision.Evidence.Concat(memory.Evidence)
                .Where(item => localMessages.Contains((item.ConversationId, item.MessageId, item.SourceHash)));
            var local = localEvidence.FirstOrDefault(item => item.BlockNumber.HasValue) ?? localEvidence.FirstOrDefault();
            var source = revision.Source.Source;
            var project = memory.ProjectKey;
            if (local is not null && conversationOrigins.TryGetValue(local.ConversationId, out var origin))
            {
                if (source == "unknown") source = origin.Source;
                if (project == "none") project = origin.Project;
            }
            var status = revision.Status.ToString().ToLowerInvariant();
            var focus = local?.BlockNumber is not null ? local.ConversationId + "\0" + local.MessageId : local?.ConversationId ?? "";
            var version = Hex(string.Join("\n", memory.Revisions.Select(item => item.ContentHash)
                .Prepend(focus).Prepend(source).Prepend(project)));
            var references = memory.Evidence.SelectMany(item => item.RawRefs).Distinct(StringComparer.Ordinal).ToArray();
            var ids = memory.Evidence.Select(item => item.MessageId).Distinct(StringComparer.Ordinal).ToArray();
            var coverage = memory.HasConflict ? "memory-conflict" : "memory";
            yield return new CorpusDocument(
                "memory:" + memory.MemoryId, LibraryContentType.LongTermMemory, "memory", source, project, null,
                "长期记忆", revision.CreatedUtc, revision.CreatedUtc, status, revision.Statement,
                NormalizeSearch("长期记忆\n" + revision.Statement), local?.ConversationId, local?.MessageId, null,
                memory.MemoryId, coverage, revision.ContentHash, references, ids, version);

            if (memory.Kind == MemoryKind.Event)
            {
                yield return new CorpusDocument(
                    "timeline:" + memory.MemoryId, LibraryContentType.Timeline, "timeline", source, project, null,
                    "时间线记录", revision.CreatedUtc, revision.CreatedUtc, status, revision.Statement,
                    NormalizeSearch("时间线记录\n" + revision.Statement), local?.ConversationId, local?.MessageId, null,
                    memory.MemoryId, coverage, revision.ContentHash, references, ids, version + ":timeline");
            }
            else if (memory.Kind == MemoryKind.ProjectState)
            {
                yield return new CorpusDocument(
                    "memory-project:" + memory.MemoryId, LibraryContentType.ProjectRecord, "memory-project", source, project, null,
                    project == "none" ? "项目记录" : project, revision.CreatedUtc, revision.CreatedUtc, status, revision.Statement,
                    NormalizeSearch("项目记录\n" + revision.Statement), local?.ConversationId, local?.MessageId, null,
                    memory.MemoryId, coverage, revision.ContentHash, references, ids, version + ":project");
            }
            progress?.Invoke(++processed, total);
        }
    }

    public DateTime LatestSourceWriteUtc()
    {
        var latest = _vault().LatestWriteUtc();
        foreach (var root in new[] { _canonicalRoot })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (Path.GetFileName(path) == ".canonical-access-v1.lock") continue;
                var value = File.GetLastWriteTimeUtc(path);
                if (value > latest) latest = value;
            }
        }
        return latest;
    }
    private static ParsedMessage ParseMessage(string path)
    {
        var document = ParseBodyDocument(path);
        var role = Required(document.Metadata, "Role") switch
        {
            "user" => LibraryRole.User,
            "assistant" => LibraryRole.Assistant,
            _ => throw new InvalidDataException("Canonical role is unsupported.")
        };
        return new ParsedMessage(
            path, Required(document.Metadata, "Message-ID"),
            int.Parse(Required(document.Metadata, "Sequence"), System.Globalization.CultureInfo.InvariantCulture),
            role, ParseUtc(Required(document.Metadata, "Timestamp-UTC")),
            Required(document.Metadata, "Source-Hash"),
            Required(document.Metadata, "Raw-Refs").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            document.Body);
    }

    private static BodyDocument ParseBodyDocument(string path)
    {
        var text = File.ReadAllText(path, StrictUtf8).Replace("\r\n", "\n").Replace('\r', '\n');
        var separator = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (separator < 0) throw new InvalidDataException("Markdown metadata separator is missing.");
        return new BodyDocument(ParseMetadata(text[..separator]), text[(separator + 2)..]);
    }

    private static Dictionary<string, string> ParseMetadata(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0 || line.StartsWith("<!--", StringComparison.Ordinal)) continue;
            result[line[..separator].Trim()] = line[(separator + 1)..].TrimStart();
        }
        return result;
    }

    private static string BuildConversationTitle(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "未命名对话";
        var first = body.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Trim())
            .FirstOrDefault(line => line.Length > 0) ?? "未命名对话";
        return first.Length <= 80 ? first : first[..80] + "…";
    }

    private static string NormalizeSearch(string value) =>
        value.Replace("\r\n", "\n").Replace('\r', '\n').ToUpperInvariant();

    private static DateTime ParseUtc(string? value) =>
        DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out var result) ? result.ToUniversalTime() : DateTime.UnixEpoch;

    private static string Required(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new InvalidDataException($"Required metadata field is missing: {key}");

    private static string HashFile(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }

    private static string Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record ParsedMessage(string Path, string MessageId, int Sequence, LibraryRole Role,
        DateTime OccurredUtc, string SourceHash, string[] RawReferences, string Body);
    private sealed record BodyDocument(Dictionary<string, string> Metadata, string Body);
}

public sealed class SearchIndexException(string code, string message, Exception? innerException = null)
    : IOException(message, innerException)
{
    public string Code { get; } = code;
}
