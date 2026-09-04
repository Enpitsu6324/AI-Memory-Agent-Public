using System.Security.Cryptography;
using System.Text;
using AIMemoryAgent.Access;
using AIMemoryAgent.Canonical;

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
    private readonly string _memoryRoot;

    public MarkdownCorpusScanner(string canonicalRoot, string memoryRoot)
    {
        _canonicalRoot = Path.GetFullPath(canonicalRoot);
        _memoryRoot = Path.GetFullPath(memoryRoot);
    }

    public IEnumerable<CorpusDocument> Scan()
    {
        var projects = new Dictionary<(string Source, string Project), (DateTime First, DateTime Last, int Messages)>();
        var conversationOrigins = new Dictionary<string, (string Source, string Project)>(StringComparer.Ordinal);
        var conversations = Path.Combine(_canonicalRoot, "conversations");
        if (Directory.Exists(conversations))
        {
            var verifier = new CanonicalIntegrityVerifier();
            foreach (var directory in Directory.EnumerateDirectories(conversations, "conv_*", SearchOption.TopDirectoryOnly)
                         .OrderBy(path => path, StringComparer.Ordinal))
            {
                if (!verifier.VerifyConversation(directory).Passed)
                    throw new SearchIndexException("INDEX_CANONICAL_INTEGRITY_FAILED", "标准对话完整性检查失败，搜索索引未读取受影响内容。");

                var metadata = ParseMetadata(File.ReadAllText(Path.Combine(directory, "conversation.md"), StrictUtf8));
                var conversationId = Required(metadata, "Conversation-ID");
                var source = Required(metadata, "Source");
                var project = metadata.GetValueOrDefault("Project-Key") ?? "none";
                var coverage = metadata.GetValueOrDefault("Coverage") ?? "unknown";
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
                    var relative = Path.GetRelativePath(_canonicalRoot, message.Path).Replace(Path.DirectorySeparatorChar, '/');
                    yield return new CorpusDocument(
                        "conversation:" + message.MessageId, LibraryContentType.Conversation, "canonical",
                        source, project, message.Role, title, message.OccurredUtc, message.OccurredUtc, null,
                        message.Body, NormalizeSearch(message.Body), conversationId, message.MessageId,
                        message.Sequence, null, coverage, message.SourceHash, message.RawReferences, [],
                        HashFile(message.Path) + ":" + relative);
                }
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

        var memoryDocuments = Path.Combine(_memoryRoot, "documents");
        if (!Directory.Exists(memoryDocuments)) yield break;
        VerifyManifest(memoryDocuments);
        var memoriesRoot = Path.Combine(memoryDocuments, "memories");
        if (!Directory.Exists(memoriesRoot)) yield break;
        foreach (var directory in Directory.EnumerateDirectories(memoriesRoot, "memory_*")
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var memoryPath = Path.Combine(directory, "memory.md");
            var memory = ParseBodyDocument(memoryPath);
            var memoryId = Required(memory.Metadata, "Memory-ID");
            var type = Required(memory.Metadata, "Type");
            var status = Required(memory.Metadata, "Status");
            var project = memory.Metadata.GetValueOrDefault("Project-Key") ?? "none";
            var revisionNumber = int.TryParse(memory.Metadata.GetValueOrDefault("Revision"), out var revision)
                ? revision : throw new InvalidDataException("Memory revision is invalid.");
            var revisionPath = Path.Combine(directory, "revisions", $"{revisionNumber:D6}.md");
            var revisionDocument = ParseBodyDocument(revisionPath);
            var occurred = ParseUtc(revisionDocument.Metadata.GetValueOrDefault("Created-UTC"));
            var references = ParseSourceReferences(revisionDocument.Metadata.GetValueOrDefault("Source-Refs"));
            var source = references.ConversationId is not null
                && conversationOrigins.TryGetValue(references.ConversationId, out var origin)
                ? origin.Source
                : "unknown";
            if (project == "none" && references.ConversationId is not null
                && conversationOrigins.TryGetValue(references.ConversationId, out origin))
                project = origin.Project;
            var sourceVersion = HashFile(memoryPath) + ":" + HashFile(revisionPath);
            var focusMessageId = references.MessageIds.Order(StringComparer.Ordinal).FirstOrDefault();
            yield return new CorpusDocument(
                "memory:" + memoryId, LibraryContentType.LongTermMemory, "memory", source, project, null, "长期记忆", occurred, occurred,
                status, memory.Body, NormalizeSearch("长期记忆\n" + memory.Body), references.ConversationId,
                focusMessageId, null, memoryId, "memory", revisionDocument.Metadata.GetValueOrDefault("Content-Hash"),
                references.RawReferences, references.MessageIds, sourceVersion);

            if (type == "event")
            {
                yield return new CorpusDocument(
                    "timeline:" + memoryId, LibraryContentType.Timeline, "timeline", source, project, null, "时间线记录", occurred, occurred,
                    status, memory.Body, NormalizeSearch("时间线记录\n" + memory.Body), references.ConversationId,
                    focusMessageId, null, memoryId, "memory-derived", revisionDocument.Metadata.GetValueOrDefault("Content-Hash"),
                    references.RawReferences, references.MessageIds, sourceVersion + ":timeline");
            }
            else if (type == "project_state")
            {
                yield return new CorpusDocument(
                    "memory-project:" + memoryId, LibraryContentType.ProjectRecord, "memory-project", source, project, null,
                    project == "none" ? "项目记录" : project, occurred, occurred, status, memory.Body,
                    NormalizeSearch("项目记录\n" + memory.Body), references.ConversationId, focusMessageId, null, memoryId,
                    "memory-derived", revisionDocument.Metadata.GetValueOrDefault("Content-Hash"), references.RawReferences,
                    references.MessageIds, sourceVersion + ":project");
            }
        }
    }

    public DateTime LatestSourceWriteUtc()
    {
        var latest = DateTime.UnixEpoch;
        foreach (var root in new[] { _canonicalRoot, Path.Combine(_memoryRoot, "documents") })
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

    private static SourceReferenceSet ParseSourceReferences(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return new SourceReferenceSet(null, [], []);
        var messages = new HashSet<string>(StringComparer.Ordinal);
        var raws = new HashSet<string>(StringComparer.Ordinal);
        string? conversation = null;
        foreach (var entry in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = entry.Split('|', 4, StringSplitOptions.None);
            if (parts.Length != 4) continue;
            conversation ??= parts[0];
            messages.Add(parts[1]);
            raws.Add(parts[3]);
        }
        return new SourceReferenceSet(conversation, messages.ToArray(), raws.ToArray());
    }

    private static void VerifyManifest(string root)
    {
        var manifest = Path.Combine(root, "integrity.manifest");
        if (!File.Exists(manifest))
            throw new SearchIndexException("INDEX_MEMORY_INTEGRITY_FAILED", "长期记忆完整性清单缺失。");
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(manifest))
        {
            if (!line.StartsWith("File: ", StringComparison.Ordinal)) continue;
            var parts = line[6..].Split(" sha256:", 2, StringSplitOptions.None);
            if (parts.Length != 2 || !listed.Add(parts[0]))
                throw new SearchIndexException("INDEX_MEMORY_INTEGRITY_FAILED", "长期记忆完整性清单无效。");
            var path = Path.GetFullPath(Path.Combine(root, parts[0].Replace('/', Path.DirectorySeparatorChar)));
            var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)
                || HashFile(path) != "sha256:" + parts[1])
                throw new SearchIndexException("INDEX_MEMORY_INTEGRITY_FAILED", "长期记忆文件未通过完整性检查。");
        }
        var actual = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !string.Equals(path, manifest, StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'))
            .ToHashSet(StringComparer.Ordinal);
        if (!listed.SetEquals(actual))
            throw new SearchIndexException("INDEX_MEMORY_INTEGRITY_FAILED", "长期记忆清单未覆盖完整文件集合。");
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
    private sealed record SourceReferenceSet(string? ConversationId, string[] MessageIds, string[] RawReferences);
}

public sealed class SearchIndexException(string code, string message, Exception? innerException = null)
    : IOException(message, innerException)
{
    public string Code { get; } = code;
}
