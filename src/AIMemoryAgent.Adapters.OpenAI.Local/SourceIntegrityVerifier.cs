using System.Buffers;
using System.Security.Cryptography;

namespace AIMemoryAgent.Adapters.OpenAI.Local;

public sealed class SourceIntegrityVerifier
{
    public IReadOnlyDictionary<string, SourceDigest> Capture(IEnumerable<SourceFile> files)
    {
        var result = new Dictionary<string, SourceDigest>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            result[file.FullPath] = CaptureOne(file.FullPath, file.Category, null);
        }

        return result;
    }

    public IntegrityReport Compare(
        IReadOnlyDictionary<string, SourceDigest> before,
        IEnumerable<SourceFile> currentFiles)
    {
        var afterFiles = currentFiles.ToDictionary(file => file.FullPath, StringComparer.OrdinalIgnoreCase);
        var changes = new List<IntegrityChange>();
        var unchanged = 0;
        var appendOnly = 0;

        foreach (var pair in before)
        {
            if (!afterFiles.TryGetValue(pair.Key, out var current))
            {
                changes.Add(new IntegrityChange(Sanitization.StableTag(pair.Key), pair.Value.Category, IntegrityChangeKind.Removed));
                continue;
            }

            var previous = pair.Value;
            if (current.Length < previous.Length)
            {
                changes.Add(new IntegrityChange(current.PrivatePathTag, current.Category, IntegrityChangeKind.ReplacedOrMutated));
                continue;
            }

            var prefix = CaptureOne(current.FullPath, current.Category, previous.Length);
            if (!CryptographicOperations.FixedTimeEquals(previous.Hash, prefix.Hash))
            {
                changes.Add(new IntegrityChange(current.PrivatePathTag, current.Category, IntegrityChangeKind.ReplacedOrMutated));
            }
            else if (current.Length == previous.Length)
            {
                unchanged++;
            }
            else
            {
                appendOnly++;
            }
        }

        foreach (var current in afterFiles.Values.Where(file => !before.ContainsKey(file.FullPath)))
        {
            changes.Add(new IntegrityChange(current.PrivatePathTag, current.Category, IntegrityChangeKind.Added));
        }

        return new IntegrityReport(before.Count, afterFiles.Count, unchanged, appendOnly, changes);
    }

    private static SourceDigest CaptureOne(string path, string category, long? byteLimit)
    {
        using var stream = StreamingJsonlProbe.OpenReadShared(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        long remaining = byteLimit ?? stream.Length;
        try
        {
            while (remaining > 0)
            {
                var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read == 0) break;
                hash.AppendData(buffer, 0, read);
                remaining -= read;
            }

            return new SourceDigest(category, (byteLimit ?? stream.Length) - remaining, hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

public sealed record SourceDigest(string Category, long Length, byte[] Hash);
