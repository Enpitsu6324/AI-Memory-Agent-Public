using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AIMemoryAgent.RawArchive;

namespace AIMemoryAgent.Collector.WebExport.Local;

public sealed class WebExportRawCollector(string archiveRoot)
{
    private const string Provider = "web-export-md-v1";
    private static readonly Regex ExportName = new(@"\A(chatgpt|claude|gemini)-([A-Za-z0-9_-]+)\.md\z");
    private readonly string _archiveRoot = Path.GetFullPath(archiveRoot);

    public RawCollectionSummary ReconcileAll(string exportDir, Action<int, int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var sourceRoot = Path.GetFullPath(exportDir);
        var resolvedSource = ResolveDirectory(sourceRoot);
        var resolvedArchive = ResolveDirectory(_archiveRoot);
        if (Overlaps(sourceRoot, _archiveRoot) || Overlaps(resolvedSource, resolvedArchive))
        {
            throw new InvalidOperationException("Raw Archive and web export roots must be physically separate.");
        }

        var sources = new DirectoryInfo(resolvedSource).EnumerateFiles()
            .Select(file => (File: file, Name: ExportName.Match(file.Name)))
            .Where(source => source.Name.Success && !source.File.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .OrderBy(source => source.File.Name, StringComparer.Ordinal)
            .ToArray();
        var identityProvider = new WindowsFileIdentityProvider();
        var collector = new DurableRawCollector(resolvedArchive);
        var results = new List<RawCollectionResult>(sources.Length);
        progress?.Invoke(0, sources.Length);
        for (var index = 0; index < sources.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (file, name) = sources[index];
            var conversationId = $"web-{name.Groups[1].Value}:{name.Groups[2].Value}";
            var descriptor = CreateDescriptor(Path.Combine(sourceRoot, file.Name), file.FullName, conversationId);
            using var snapshot = new MemoryStream();
            string identity;
            DateTime mtime;
            using (var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                identity = identityProvider.Read(input.SafeFileHandle).Value;
                mtime = File.GetLastWriteTimeUtc(file.FullName);
                input.CopyTo(snapshot);
            }

            results.Add(collector.CollectSnapshot(descriptor, snapshot.ToArray(), identity, mtime));
            progress?.Invoke(index + 1, sources.Length);
        }

        using var process = Process.GetCurrentProcess();
        return new RawCollectionSummary(
            sources.Length,
            results.Sum(result => result.SourceBytesObserved),
            results.Sum(result => result.RawBytesCommitted),
            results.Sum(result => result.ObjectsCreated),
            results.Sum(result => result.ObjectsReused),
            results.Sum(result => result.ManifestsCreated),
            results.Sum(result => result.TransactionsRecovered),
            results.Count(result => result.GenerationChanged),
            process.PeakWorkingSet64,
            results,
            []);
    }

    private static RawSourceDescriptor CreateDescriptor(string original, string canonical, string conversationId)
    {
        var pathTag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(conversationId)))
            .ToLowerInvariant()[..24];
        var extended = canonical.StartsWith(@"\\?\", StringComparison.Ordinal) ? canonical
            : canonical.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + canonical[2..]
            : @"\\?\" + canonical;
        return new RawSourceDescriptor(Provider, original, canonical, extended, pathTag);
    }

    private static bool Overlaps(string left, string right)
    {
        left = Path.TrimEndingDirectorySeparator(RemoveExtendedPrefix(left));
        right = Path.TrimEndingDirectorySeparator(RemoveExtendedPrefix(right));
        if (!Path.EndsInDirectorySeparator(left)) left += Path.DirectorySeparatorChar;
        if (!Path.EndsInDirectorySeparator(right)) right += Path.DirectorySeparatorChar;
        return left.StartsWith(right, StringComparison.OrdinalIgnoreCase)
            || right.StartsWith(left, StringComparison.OrdinalIgnoreCase);
    }

    private static string RemoveExtendedPrefix(string fullPath) =>
        fullPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + fullPath[8..]
            : fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? fullPath[4..]
            : fullPath;

    private static string ResolveDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        if (directory.Parent is not { } parent) return directory.FullName;

        var candidate = new DirectoryInfo(Path.Combine(ResolveDirectory(parent.FullName), directory.Name));
        return candidate.Exists && candidate.Attributes.HasFlag(FileAttributes.ReparsePoint)
            ? candidate.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? candidate.FullName
            : candidate.FullName;
    }
}
