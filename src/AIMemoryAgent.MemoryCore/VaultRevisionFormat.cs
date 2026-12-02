using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AIMemoryAgent.MemoryCore;

public static class VaultRevisionFormat
{
    private const string Header = "<!-- AIMEM-VAULT-REVISION v2 -->";
    private const string EmptyHash = "Content-Hash:";
    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex MemoryName = new(@"\Amem_[0-9a-f]{32}\z");
    private static readonly Regex MachineName = new(@"\A[0-9a-f]{32}\z");
    private static readonly Regex HashName = new(@"\A[0-9a-f]{64}\z");
    private static readonly Regex RevisionName = new(@"\Ar_[0-9]{8}T[0-9]{9}Z_[0-9a-f]{8}_[0-9a-f]{8}\.md\z");

    public static bool IsMemoryId(string value) => MemoryName.IsMatch(value);
    public static bool IsMachineId(string value) => MachineName.IsMatch(value);
    public static bool IsRevisionName(string value) => RevisionName.IsMatch(value);

    public static (VaultRevision Revision, byte[] Bytes) Encode(VaultRevision revision)
    {
        var timestamp = revision.CreatedUtc.ToUniversalTime();
        var time = timestamp.ToString(TimeFormat, CultureInfo.InvariantCulture);
        var headers = string.Join('\n', Header,
            Field("Memory-ID", revision.MemoryId), Field("Kind", Token(revision.Kind)), Field("Project-Key", revision.ProjectKey),
            Field("Status", Token(revision.Status)), Field("Origin", Token(revision.Origin)), Field("Created-UTC", time),
            Field("Machine-ID", revision.MachineId), Field("Parent-Hashes", revision.ParentHashes.Length == 0 ? "none" :
                string.Join(';', revision.ParentHashes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))),
            Field("Replaced-By", revision.ReplacedByMemoryId ?? ""),
            Field("Source", revision.Source.Source), Field("Source-Refs", FormatRefs(revision.Evidence)),
            Field("Source-Label", revision.Source.Label), Field("Source-Title", revision.Source.Title),
            Field("Source-Excerpt", string.Concat(SingleLine(revision.Source.Excerpt).EnumerateRunes().Take(200))),
            EmptyHash, "Schema-Version: 2");
        var hash = Hash(Utf8.GetBytes(headers + "\n\n" + revision.Statement));
        const string suffix = "\n" + EmptyHash + "\nSchema-Version: 2";
        var bytes = Utf8.GetBytes(headers[..^suffix.Length] + "\n" + EmptyHash + " " + hash + "\nSchema-Version: 2\n\n" + revision.Statement);
        return (Decode(bytes), bytes);
    }

    public static VaultRevision Decode(byte[] bytes)
    {
        var text = Utf8.GetString(bytes);
        var split = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (split < 0 || text.Contains('\r')) throw Invalid("修订须使用 UTF-8 和 LF。");
        var lines = text[..split].Split('\n');
        if (lines[0] != Header) throw Invalid("修订标识无效。");

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var hashIndex = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0 || lines[i].Contains('\0') || !fields.TryAdd(lines[i][..colon], lines[i][(colon + 2)..]))
                throw Invalid("修订头部格式无效或字段重复。");
            if (lines[i].StartsWith(EmptyHash, StringComparison.Ordinal) && lines[i][..colon] == "Content-Hash") hashIndex = i;
        }
        if (hashIndex < 0 || Get(fields, "Schema-Version") != "2") throw Invalid("修订哈希或版本缺失。");
        var contentHash = Get(fields, "Content-Hash");
        lines[hashIndex] = EmptyHash;
        var body = text[(split + 2)..];
        if (contentHash != Hash(Utf8.GetBytes(string.Join('\n', lines) + "\n\n" + body)))
            throw Invalid("修订内容哈希不符。");

        var memoryId = Get(fields, "Memory-ID");
        var machine = Get(fields, "Machine-ID");
        var parentField = Get(fields, "Parent-Hashes");
        var parents = parentField == "none" ? [] : parentField.Split(';');
        var replacedBy = Get(fields, "Replaced-By");
        var source = Get(fields, "Source");
        var excerpt = Get(fields, "Source-Excerpt");
        if (!IsMemoryId(memoryId) || !IsMachineId(machine) || parents.Any(parent => !HashName.IsMatch(parent))
            || (replacedBy.Length > 0 && !IsMemoryId(replacedBy)) || string.IsNullOrWhiteSpace(source)
            || excerpt.EnumerateRunes().Count() > 200 || !DateTime.TryParseExact(Get(fields, "Created-UTC"), TimeFormat,
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var created))
            throw Invalid("修订身份、时间或来源无效。");

        return new VaultRevision(memoryId, Parse<MemoryKind>(fields, "Kind"), Get(fields, "Project-Key"),
            Parse<MemoryStatus>(fields, "Status"), Parse<MemoryRevisionOrigin>(fields, "Origin"), created, machine, parents,
            replacedBy.Length == 0 ? null : replacedBy, new MemorySourceContext(source, Get(fields, "Source-Label"),
                Get(fields, "Source-Title"), excerpt), ParseRefs(Get(fields, "Source-Refs")), body, contentHash);
    }

    public static string FileName(VaultRevision revision) =>
        FormattableString.Invariant($"r_{revision.CreatedUtc:yyyyMMdd'T'HHmmssfff'Z'}_{revision.MachineId[..8]}_{VaultGraph.HexHash(revision)[..8]}.md");

    public static MemorySourceReference[] ParseRefs(string value)
    {
        if (value.Length == 0) return [];
        var refs = new List<MemorySourceReference>();
        foreach (var entry in value.Split(';'))
        {
            var parts = entry.Split('|');
            if (parts.Length is < 3 or > 5 || parts.Take(3).Any(string.IsNullOrWhiteSpace))
                throw Invalid("修订来源引用无效。");
            int? block = null;
            if (parts.Length == 5)
            {
                if (!int.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
                    throw Invalid("修订来源块号无效。");
                block = number;
            }
            refs.Add(new MemorySourceReference(parts[0], parts[1], parts[2],
                parts.Length >= 4 && parts[3].Length > 0 ? [parts[3]] : [], block));
        }
        return VaultGraph.UnionEvidence(refs);
    }

    private static string FormatRefs(IEnumerable<MemorySourceReference> refs) => string.Join(';',
        VaultGraph.UnionEvidence(refs).SelectMany(item =>
        {
            var reference = string.Join('|', RefPart(item.ConversationId), RefPart(item.MessageId), RefPart(item.SourceHash));
            if (item.BlockNumber is int number)
            {
                if (number < 1) throw Invalid("修订来源块号无效。");
                var suffix = "|" + number.ToString(CultureInfo.InvariantCulture);
                return item.RawRefs.Length == 0 ? [reference + "|" + suffix]
                    : item.RawRefs.Select(raw => reference + "|" + RefPart(raw) + suffix);
            }
            return item.RawRefs.Length == 0 ? [reference] : item.RawRefs.Select(raw => reference + "|" + RefPart(raw));
        }));

    private static string RefPart(string value) => value.Contains('|') || value.Contains(';')
        ? throw Invalid("来源引用包含保留分隔符。") : SingleLine(value);

    private static string SingleLine(string value) => value.Replace("\r", "").Replace("\n", "").Replace("\0", "");
    private static string Field(string key, string value) => key + ": " + SingleLine(value);
    private static string Get(Dictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out var value) ? value : throw Invalid($"修订缺少 {key}。");

    private static T Parse<T>(Dictionary<string, string> fields, string key) where T : struct, Enum
    {
        var value = Get(fields, key);
        foreach (var candidate in Enum.GetValues<T>())
            if (Token(candidate) == value) return candidate;
        throw Invalid($"修订 {key} 无效。");
    }

    private static string Token<T>(T value) where T : struct, Enum => value.ToString() switch
    {
        "ProjectState" => "project_state",
        "RuleBased" => "rule_based",
        var token => token.ToLowerInvariant()
    };

    private static InvalidDataException Invalid(string message) => new(message);
    private static string Hash(byte[] bytes) => "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
