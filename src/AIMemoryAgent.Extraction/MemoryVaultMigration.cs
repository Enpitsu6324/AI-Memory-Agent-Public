using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AIMemoryAgent.MemoryCore;

namespace AIMemoryAgent.Extraction;

public sealed record MemoryMigrationResult(int Memories, int RevisionsWritten, int RevisionsAlreadyPresent);

public static class MemoryVaultMigration
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static MemoryMigrationResult Migrate(string oldDataRoot, VaultMemoryStore vault,
        Func<string, string> sourceLabel, CancellationToken cancellationToken = default, TimeProvider? clock = null,
        Action<int, int>? progress = null)
    {
        if (!Path.IsPathFullyQualified(oldDataRoot)) throw new ArgumentException("旧数据目录必须是绝对路径。", nameof(oldDataRoot));
        var root = Path.GetFullPath(oldDataRoot);
        _ = VaultPaths.Resolve(root, vault.Root);
        var legacy = Path.Combine(root, "memory");
        if (File.Exists(Path.Combine(legacy, "control", "memory-swap-v1.json")))
            throw new MemoryDomainException("MEMORY_V1_SWAP_PENDING", "旧记忆库有未完成的提交，请先用旧版正常打开一次。");

        var documents = Path.Combine(legacy, "documents");
        if (Directory.Exists(documents)) VerifyLegacyTree(documents, cancellationToken);
        var memories = Path.Combine(documents, "memories");
        var directories = Directory.Exists(memories) ? Directory.EnumerateDirectories(memories).Order(StringComparer.Ordinal).ToArray() : [];
        progress?.Invoke(0, directories.Length);

        var canonical = Path.Combine(root, "canonical");
        var count = 0;
        var written = 0;
        var existingCount = 0;
        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (header, _) = ReadMarkdown(Path.Combine(directory, "memory.md"), "<!-- AIMEM-MEMORY v1 -->");
            var id = Field(header, "Memory-ID");
            if (!VaultRevisionFormat.IsMemoryId(id)) throw Invalid("旧记忆标识无效。");
            var kind = Field(header, "Type") switch
            {
                "fact" => MemoryKind.Fact,
                "preference" => MemoryKind.Preference,
                "decision" => MemoryKind.Decision,
                "event" => MemoryKind.Event,
                "project_state" => MemoryKind.ProjectState,
                _ => throw Invalid("旧记忆类型无效。")
            };
            var project = Field(header, "Project-Key");
            var revisions = Directory.EnumerateFiles(Path.Combine(directory, "revisions"), "*.md")
                .Select(path => ReadRevision(path, id)).OrderBy(item => item.Number).ToArray();
            if (revisions.Length == 0 || revisions.Where((revision, index) => revision.Number != index + 1).Any())
                throw Invalid("旧修订号缺失或重复。");

            var existing = vault.ReadMemory(id)?.Revisions ?? [];
            string[] parents = [];
            foreach (var revision in revisions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var already = existing.FirstOrDefault(item => item.Kind == kind && item.ProjectKey == project
                    && item.Status == revision.Status && item.Origin == revision.Origin && item.Statement == revision.Body
                    && item.ReplacedByMemoryId == revision.ReplacedBy && item.ParentHashes.SequenceEqual(parents)
                    && SameEvidence(item.Evidence, revision.Evidence));

                if (already is not null)
                {
                    parents = [VaultGraph.HexHash(already)];
                    existingCount++;
                    continue;
                }

                var source = revision.Evidence.Select(reference =>
                        CanonicalExtractionSource.FindSourceContext(canonical, reference, sourceLabel))
                    .FirstOrDefault(context => context != MemorySourceContext.Unknown) ?? MemorySourceContext.Unknown;
                var appended = vault.Append(new VaultRevision(id, kind, project, revision.Status, revision.Origin,
                    (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime, vault.MachineId, parents, revision.ReplacedBy,
                    source, revision.Evidence, revision.Body));
                parents = [VaultGraph.HexHash(appended.Revision)];
                if (appended.Written) written++;
                else existingCount++;
            }
            count++;
            progress?.Invoke(count, directories.Length);
        }
        return new MemoryMigrationResult(count, written, existingCount);
    }

    private static LegacyRevision ReadRevision(string path, string expectedId)
    {
        var (fields, body) = ReadMarkdown(path, "<!-- AIMEM-MEMORY-REVISION v1 -->");
        if (Field(fields, "Memory-ID") != expectedId
            || !int.TryParse(Field(fields, "Revision"), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || Path.GetFileName(path) != number.ToString("D6", CultureInfo.InvariantCulture) + ".md"
            || !DateTimeOffset.TryParse(Field(fields, "Created-UTC"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out _))
            throw Invalid("旧修订标识或时间无效。");

        var status = Field(fields, "Status") switch
        {
            "candidate" => MemoryStatus.Candidate,
            "active" => MemoryStatus.Active,
            "rejected" => MemoryStatus.Rejected,
            "superseded" => MemoryStatus.Superseded,
            _ => throw Invalid("旧修订状态无效。")
        };
        var origin = Field(fields, "Origin") switch
        {
            "manual" => MemoryRevisionOrigin.Manual,
            // V1 tagged confirmation and rejection as rule_based, even though the user initiated them.
            "rule_based" when status is not MemoryStatus.Candidate => MemoryRevisionOrigin.Manual,
            "rule_based" => MemoryRevisionOrigin.RuleBased,
            _ => throw Invalid("旧修订起源无效。")
        };
        var replacedBy = Field(fields, "Replaced-By");
        if (replacedBy is "none" or "") replacedBy = null;
        else if (!VaultRevisionFormat.IsMemoryId(replacedBy)) throw Invalid("旧修订取代目标无效。");
        return new LegacyRevision(number, status, origin, replacedBy,
            VaultRevisionFormat.ParseRefs(Field(fields, "Source-Refs")), body);
    }

    private static bool SameEvidence(MemorySourceReference[] first, MemorySourceReference[] second) =>
        first.Length == second.Length && first.Zip(second).All(pair => pair.First.ConversationId == pair.Second.ConversationId
            && pair.First.MessageId == pair.Second.MessageId && pair.First.SourceHash == pair.Second.SourceHash
            && pair.First.BlockNumber == pair.Second.BlockNumber
            && pair.First.RawRefs.SequenceEqual(pair.Second.RawRefs));

    private static (Dictionary<string, string> Fields, string Body) ReadMarkdown(string path, string marker)
    {
        var text = File.ReadAllText(path, Utf8);
        var split = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (split < 0) throw Invalid("旧记忆缺少头部。");
        var lines = text[..split].Split('\n');
        if (lines[0] != marker) throw Invalid("旧记忆格式标识无效。");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon < 1 || !fields.TryAdd(line[..colon], line[(colon + 2)..]))
                throw Invalid("旧记忆字段格式无效。");
        }
        if (Field(fields, "Schema-Version") != "1") throw Invalid("旧记忆版本无效。");
        return (fields, text[(split + 2)..]);
    }

    private static string Field(Dictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out var value) ? value : throw Invalid($"旧记忆缺少 {key}。");

    private static void VerifyLegacyTree(string root, CancellationToken cancellationToken)
    {
        var manifest = Path.Combine(root, "integrity.manifest");
        var lines = File.ReadAllLines(manifest, Utf8);
        if (lines.FirstOrDefault() != "AIMEM-MEMORY-INTEGRITY v1") throw Invalid("旧记忆清单标识无效。");

        var files = Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint })
            .Where(path => path != manifest)
            .ToDictionary(path => Path.GetRelativePath(root, path).Replace('\\', '/'), StringComparer.Ordinal);
        foreach (var line in lines.Where(line => line.StartsWith("File: ", StringComparison.Ordinal)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parts = line[6..].Split(" sha256:", 2, StringSplitOptions.None);
            if (parts.Length != 2 || !files.Remove(parts[0], out var path))
                throw Invalid("旧记忆清单包含无效文件记录。");
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant() != parts[1])
                throw Invalid("旧记忆完整性检查失败。");
        }
        if (files.Count > 0) throw Invalid("旧记忆清单未覆盖全部文件。");
    }

    private static InvalidDataException Invalid(string message) => new(message);
    private sealed record LegacyRevision(int Number, MemoryStatus Status, MemoryRevisionOrigin Origin,
        string? ReplacedBy, MemorySourceReference[] Evidence, string Body);
}

