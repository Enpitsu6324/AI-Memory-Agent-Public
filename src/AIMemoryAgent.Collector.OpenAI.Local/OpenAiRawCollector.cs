using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AIMemoryAgent.Adapters.OpenAI.Local;
using AIMemoryAgent.RawArchive;

namespace AIMemoryAgent.Collector.OpenAI.Local;

public sealed class OpenAiRawCollector
{
    private readonly string _archiveRoot;
    private readonly int _chunkBytes;
    private readonly ICommitBoundaryObserver? _observer;

    public OpenAiRawCollector(
        string archiveRoot,
        int chunkBytes = DurableRawCollector.DefaultChunkBytes,
        ICommitBoundaryObserver? observer = null)
    {
        _archiveRoot = Path.GetFullPath(archiveRoot);
        _chunkBytes = chunkBytes;
        _observer = observer;
    }

    public RawCollectionSummary ReconcileAll(string? explicitCodexHome = null, Action<int, int>? progress = null,
        CancellationToken cancellationToken = default) =>
        ReconcileAllWithProgress(explicitCodexHome, (processed, total, _) => progress?.Invoke(processed, total),
            cancellationToken);

    public RawCollectionSummary ReconcileAllWithProgress(string? explicitCodexHome, Action<int, int, int>? progress,
        CancellationToken cancellationToken = default)
    {
        var home = new CodexHomeDiscovery().Discover(explicitCodexHome);
        EnsureArchiveOutsideSource(home.ResolvedPath);
        var inventory = new SourceInventoryReader().Read(home);
        var sources = inventory.ActiveRollouts.Concat(inventory.ArchivedRollouts).ToArray();
        var collector = new DurableRawCollector(_archiveRoot, _chunkBytes, _observer);
        var results = new List<RawCollectionResult>(sources.Length);
        var gaps = new List<string>();
        var internalSessionsSkipped = 0;

        progress?.Invoke(0, sources.Length, internalSessionsSkipped);
        for (var index = 0; index < sources.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = sources[index];
            var descriptor = CreateDescriptor(source.FullPath);
            try
            {
                var kind = CodexRolloutKind.Ordinary;
                var result = collector.CollectFileIf(descriptor, input =>
                {
                    kind = CodexRolloutHead.Classify(input);
                    return kind == CodexRolloutKind.Ordinary;
                });
                if (result is not null) results.Add(result);
                if (kind == CodexRolloutKind.ApprovalReview) internalSessionsSkipped++;
            }
            catch (Exception exception) when (
                exception is FileNotFoundException
                    or DirectoryNotFoundException)
            {
                gaps.Add($"{descriptor.PathTag}:{exception.GetType().Name}");
            }
            progress?.Invoke(index + 1, sources.Length, internalSessionsSkipped);
        }

        using var process = Process.GetCurrentProcess();
        return new RawCollectionSummary(
            sources.Length,
            sources.Sum(source => source.Length),
            results.Sum(result => result.RawBytesCommitted),
            results.Sum(result => result.ObjectsCreated),
            results.Sum(result => result.ObjectsReused),
            results.Sum(result => result.ManifestsCreated),
            results.Sum(result => result.TransactionsRecovered),
            results.Count(result => result.GenerationChanged),
            process.PeakWorkingSet64,
            results,
            gaps,
            internalSessionsSkipped);
    }

    public RawCollectionResult ReconcileFile(string path)
    {
        var descriptor = CreateDescriptor(path);
        return new DurableRawCollector(_archiveRoot, _chunkBytes, _observer).CollectFile(descriptor);
    }

    public RawSourceDescriptor CreateDescriptor(string path)
    {
        var original = path;
        var canonical = Path.GetFullPath(path);
        var info = new FileInfo(canonical);
        if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            try
            {
                canonical = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? canonical;
            }
            catch (IOException)
            {
                // Preserve the canonical full path when link resolution is temporarily unavailable.
            }
        }

        canonical = Path.GetFullPath(canonical);
        return new RawSourceDescriptor(
            "openai-local-v1",
            original,
            canonical,
            ToExtendedPath(canonical),
            StableTag(canonical));
    }

    private void EnsureArchiveOutsideSource(string sourceRoot)
    {
        var source = Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var archive = _archiveRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (archive.StartsWith(source, StringComparison.OrdinalIgnoreCase)
            || source.StartsWith(archive, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Raw Archive and official source roots must be physically separate.");
        }
    }

    private static string StableTag(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())))
            .ToLowerInvariant()[..24];

    private static string ToExtendedPath(string fullPath)
    {
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }
}
