using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIMemoryAgent.RawArchive;

public sealed record PinnedRawSnapshot(
    string SnapshotId,
    long RawBytes,
    int RawObjects,
    int Manifests,
    IReadOnlyList<RawSourceGeneration> Sources);

public sealed record RawSourceGeneration(
    string Provider,
    string PathTag,
    string SourceFileIdentity,
    int Generation,
    long RawBytes,
    IReadOnlyList<RawObjectManifest> Segments);

public sealed class RawSnapshotReader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ArchiveLayout _layout;

    public RawSnapshotReader(string archiveRoot)
    {
        _layout = new ArchiveLayout(archiveRoot);
    }

    public PinnedRawSnapshot Pin(string? provider = null)
    {
        if (!Directory.Exists(_layout.ManifestsRoot))
        {
            throw new DirectoryNotFoundException("Raw Archive manifests are missing.");
        }

        var manifests = Directory.EnumerateFiles(_layout.ManifestsRoot, "*.json", SearchOption.AllDirectories)
            .Select(ReadManifest)
            .Where(item => provider is null || item.Provider == provider)
            .OrderBy(item => item.PathTag, StringComparer.Ordinal)
            .ThenBy(item => item.Generation)
            .ThenBy(item => item.StartOffset)
            .ThenBy(item => item.EndOffset)
            .ToArray();

        var sources = manifests
            .GroupBy(item => (item.Provider, item.PathTag, item.SourceFileIdentity, item.Generation))
            .Select(group =>
            {
                var ordered = group.OrderBy(item => item.StartOffset).ToArray();
                var expected = 0L;
                foreach (var segment in ordered)
                {
                    if (segment.StartOffset != expected)
                    {
                        throw new InvalidDataException("Raw snapshot contains a gap or overlap.");
                    }

                    expected = segment.EndOffset;
                }

                return new RawSourceGeneration(
                    group.Key.Provider,
                    group.Key.PathTag,
                    group.Key.SourceFileIdentity,
                    group.Key.Generation,
                    expected,
                    ordered);
            })
            .OrderBy(source => source.PathTag, StringComparer.Ordinal)
            .ThenBy(source => source.Generation)
            .ToArray();

        var verifier = new RawArchiveVerifier(_layout.Root);
        foreach (var source in sources)
        {
            var verification = verifier.Verify(source.PathTag, source.Generation, source.RawBytes);
            if (!verification.IsContiguous || !verification.AllObjectHashesValid)
            {
                throw new InvalidDataException("Pinned Raw snapshot failed immutable object integrity verification.");
            }
        }

        var components = manifests.Select(manifest =>
            string.Join("|",
                manifest.Provider,
                manifest.PathTag,
                manifest.SourceFileIdentity,
                manifest.Generation,
                manifest.StartOffset,
                manifest.EndOffset,
                manifest.RawObjectSha256));
        var snapshotId = "rawsnap_sha256_" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", components)))).ToLowerInvariant();

        return new PinnedRawSnapshot(
            snapshotId,
            sources.Sum(source => source.RawBytes),
            manifests.Select(item => item.RawObjectSha256).Distinct(StringComparer.Ordinal).Count(),
            manifests.Length,
            sources);
    }

    public Stream OpenObject(RawObjectManifest manifest) =>
        new FileStream(
            Path.Combine(_layout.Root, manifest.ObjectRelativePath),
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            128 * 1024,
            FileOptions.SequentialScan);

    private static RawObjectManifest ReadManifest(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return JsonSerializer.Deserialize<RawObjectManifest>(input, JsonOptions)
            ?? throw new InvalidDataException("Raw manifest is unreadable.");
    }
}
