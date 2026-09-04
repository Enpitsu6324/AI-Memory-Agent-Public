using System.Buffers;
using System.Security.Cryptography;

namespace AIMemoryAgent.RawArchive;

public sealed class RawArchiveVerifier
{
    private const int BufferBytes = 128 * 1024;
    private readonly ArchiveLayout _layout;

    public RawArchiveVerifier(string archiveRoot)
    {
        _layout = new ArchiveLayout(archiveRoot);
    }

    public RawArchiveVerification Verify(string pathTag, int generation, long? expectedBytes = null)
    {
        var manifests = ReadManifests(pathTag, generation);
        using var reconstructed = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var expectedStart = 0L;
        var verifiedBytes = 0L;
        var contiguous = true;
        var hashesValid = true;

        foreach (var manifest in manifests)
        {
            if (manifest.StartOffset != expectedStart)
            {
                contiguous = false;
            }

            var objectPath = Path.Combine(_layout.Root, manifest.ObjectRelativePath);
            var objectResult = HashObject(objectPath, reconstructed);
            hashesValid &= string.Equals(objectResult.Hash, manifest.RawObjectSha256, StringComparison.Ordinal)
                && objectResult.Bytes == manifest.UncompressedSize
                && manifest.EndOffset - manifest.StartOffset == manifest.UncompressedSize;
            expectedStart = manifest.EndOffset;
            verifiedBytes += objectResult.Bytes;
        }

        if (expectedBytes is not null && verifiedBytes != expectedBytes.Value)
        {
            contiguous = false;
        }

        return new RawArchiveVerification(
            pathTag,
            generation,
            verifiedBytes,
            manifests.Count,
            ToSha256(reconstructed.GetHashAndReset()),
            contiguous,
            hashesValid);
    }

    public void Restore(string pathTag, int generation, string destination)
    {
        var manifests = ReadManifests(pathTag, generation);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        using var output = new FileStream(
            destination,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            BufferBytes,
            FileOptions.WriteThrough);

        var expectedStart = 0L;
        foreach (var manifest in manifests)
        {
            if (manifest.StartOffset != expectedStart)
            {
                throw new InvalidDataException("Raw manifests contain a gap or overlap.");
            }

            using var input = new FileStream(
                Path.Combine(_layout.Root, manifest.ObjectRelativePath),
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);
            input.CopyTo(output, BufferBytes);
            expectedStart = manifest.EndOffset;
        }

        output.Flush(flushToDisk: true);
    }

    public int CountRawObjects() =>
        Directory.Exists(_layout.ObjectsRoot)
            ? Directory.EnumerateFiles(_layout.ObjectsRoot, "*.raw", SearchOption.AllDirectories).Count()
            : 0;

    public int CountManifests() =>
        Directory.Exists(_layout.ManifestsRoot)
            ? Directory.EnumerateFiles(_layout.ManifestsRoot, "*.json", SearchOption.AllDirectories).Count()
            : 0;

    private IReadOnlyList<RawObjectManifest> ReadManifests(string pathTag, int generation)
    {
        var directory = _layout.ManifestDirectory(pathTag, generation);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        return Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
            .Select(path => AtomicJsonFile.Read<RawObjectManifest>(path)
                ?? throw new InvalidDataException("Raw manifest is unreadable."))
            .OrderBy(manifest => manifest.StartOffset)
            .ThenBy(manifest => manifest.EndOffset)
            .ToArray();
    }

    private static (long Bytes, string Hash) HashObject(string path, IncrementalHash reconstructed)
    {
        using var objectHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        var bytes = 0L;
        try
        {
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                objectHash.AppendData(buffer, 0, read);
                reconstructed.AppendData(buffer, 0, read);
                bytes += read;
            }

            return (bytes, ToSha256(objectHash.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string ToSha256(byte[] value) =>
        "sha256:" + Convert.ToHexString(value).ToLowerInvariant();
}
