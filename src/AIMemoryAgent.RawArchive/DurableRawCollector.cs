using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace AIMemoryAgent.RawArchive;

public sealed class DurableRawCollector
{
    public const int DefaultChunkBytes = 8 * 1024 * 1024;
    private const int BufferBytes = 64 * 1024;
    private const string PendingHashAlgorithm = "sha256-chain-v1";
    private static readonly string EmptySha256 = ToSha256(SHA256.HashData([]));

    private readonly ArchiveLayout _layout;
    private readonly WindowsFileIdentityProvider _identityProvider;
    private readonly ICommitBoundaryObserver _observer;
    private readonly int _chunkBytes;
    private readonly string _mutexName;

    public DurableRawCollector(
        string archiveRoot,
        int chunkBytes = DefaultChunkBytes,
        ICommitBoundaryObserver? observer = null,
        WindowsFileIdentityProvider? identityProvider = null)
    {
        if (chunkBytes < 64 * 1024 || chunkBytes > 64 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkBytes), "Chunk size must be between 64 KiB and 64 MiB.");
        }

        _layout = new ArchiveLayout(archiveRoot);
        _chunkBytes = chunkBytes;
        _observer = observer ?? NoOpCommitBoundaryObserver.Instance;
        _identityProvider = identityProvider ?? new WindowsFileIdentityProvider();
        _mutexName = @"Local\AIMemoryAgent.RawArchive." + StableTag(_layout.Root);
    }

    public ArchiveLayout Layout => _layout;

    public RawCheckpoint? ReadCheckpoint(string pathTag) =>
        AtomicJsonFile.Read<RawCheckpoint>(_layout.CheckpointPath(pathTag));

    public RawCollectionResult CollectFile(RawSourceDescriptor source) =>
        WithWriterLock(() => CollectFileExclusive(source));

    public RawCollectionResult? CollectFileIf(RawSourceDescriptor source, Func<Stream, bool> include) =>
        WithWriterLock<RawCollectionResult?>(() =>
        {
            using var input = OpenSource(source);
            return include(input) ? CollectFileExclusive(source, input) : null;
        });

    public RawCollectionResult CollectSnapshot(
        RawSourceDescriptor source, byte[] bytes, string sourceFileIdentity, DateTime sourceMtimeUtc)
    {
        var hash = ToSha256(SHA256.HashData(bytes));
        return WithWriterLock(() =>
        {
            var recovered = RecoverTransactions(source.PathTag);
            var previous = ReadCheckpoint(source.PathTag);
            if (previous is not null && previous.LastDurableByteOffset == bytes.LongLength)
            {
                var archived = new RawArchiveVerifier(_layout.Root)
                    .Verify(source.PathTag, previous.Generation, previous.LastDurableByteOffset);
                if (!archived.IsContiguous || !archived.AllObjectHashesValid)
                {
                    throw new InvalidDataException("Latest Raw snapshot failed integrity verification.");
                }
                if (archived.VerifiedManifests > 0 && archived.ReconstructedSha256 == hash)
                {
                    return new RawCollectionResult(source.PathTag, previous.Generation, bytes.LongLength,
                        0, 0, 0, 0, recovered, false, previous);
                }
            }

            var checkpoint = NewCheckpoint(source, sourceFileIdentity, (previous?.Generation ?? 0) + 1,
                bytes.LongLength, sourceMtimeUtc);
            using var input = new MemoryStream(bytes, writable: false);
            var staged = StageChunk(input, source, checkpoint, sourceFileIdentity, bytes.LongLength,
                sourceMtimeUtc, bytes.Length, allowEmpty: true);
            var outcome = Commit(staged.Transaction);
            return new RawCollectionResult(source.PathTag, checkpoint.Generation, bytes.LongLength, staged.Bytes,
                outcome.ObjectCreated ? 1 : 0, outcome.ObjectCreated ? 0 : 1, outcome.ManifestCreated ? 1 : 0,
                recovered, previous is not null, staged.Transaction.NextCheckpoint);
        });
    }

    private T WithWriterLock<T>(Func<T> collect)
    {
        using var mutex = new Mutex(initiallyOwned: false, _mutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(TimeSpan.FromMinutes(5));
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                throw new TimeoutException("Timed out waiting for the Raw Archive single-writer mutex.");
            }

            return collect();
        }
        finally
        {
            if (acquired)
            {
                mutex.ReleaseMutex();
            }
        }
    }

    private static FileStream OpenSource(RawSourceDescriptor source) =>
        new(source.CanonicalPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, BufferBytes, FileOptions.SequentialScan);

    private RawCollectionResult CollectFileExclusive(RawSourceDescriptor source, FileStream? opened = null)
    {
        var transactionsRecovered = RecoverTransactions(source.PathTag);
        var previous = ReadCheckpoint(source.PathTag);

        using var ownedInput = opened is null ? OpenSource(source) : null;
        var input = opened ?? ownedInput!;

        var identity = _identityProvider.Read(input.SafeFileHandle).Value;
        var observedSize = input.Length;
        var observedMtime = File.GetLastWriteTimeUtc(source.CanonicalPath);
        var generationChanged = previous is not null
            && (!string.Equals(previous.SourceFileIdentity, identity, StringComparison.Ordinal)
                || observedSize < previous.LastDurableByteOffset);

        var checkpoint = previous;
        if (checkpoint is null || generationChanged)
        {
            checkpoint = NewCheckpoint(
                source,
                identity,
                previous is null ? 1 : previous.Generation + 1,
                observedSize,
                observedMtime);
            AtomicJsonFile.WriteMutable(_layout.CheckpointPath(source.PathTag), checkpoint);
        }

        var rawBytes = 0L;
        var objectsCreated = 0;
        var objectsReused = 0;
        var manifestsCreated = 0;
        input.Position = checkpoint.LastDurableByteOffset;

        while (checkpoint.LastDurableByteOffset < observedSize)
        {
            var remaining = observedSize - checkpoint.LastDurableByteOffset;
            var staged = StageChunk(
                input,
                source,
                checkpoint,
                identity,
                observedSize,
                observedMtime,
                (int)Math.Min(_chunkBytes, remaining));

            if (staged.Bytes == 0)
            {
                break;
            }

            var outcome = Commit(staged.Transaction);
            checkpoint = staged.Transaction.NextCheckpoint;
            rawBytes += staged.Bytes;
            objectsCreated += outcome.ObjectCreated ? 1 : 0;
            objectsReused += outcome.ObjectCreated ? 0 : 1;
            manifestsCreated += outcome.ManifestCreated ? 1 : 0;
        }

        if (checkpoint.LastObservedSize != observedSize
            || checkpoint.LastObservedMtimeUtc != observedMtime)
        {
            checkpoint = checkpoint with
            {
                LastObservedSize = observedSize,
                LastObservedMtimeUtc = observedMtime,
                UpdatedUtc = DateTime.UtcNow
            };
            AtomicJsonFile.WriteMutable(_layout.CheckpointPath(source.PathTag), checkpoint);
        }

        return new RawCollectionResult(
            source.PathTag,
            checkpoint.Generation,
            observedSize,
            rawBytes,
            objectsCreated,
            objectsReused,
            manifestsCreated,
            transactionsRecovered,
            generationChanged,
            checkpoint);
    }

    private StagedChunk StageChunk(
        Stream input,
        RawSourceDescriptor source,
        RawCheckpoint checkpoint,
        string sourceFileIdentity,
        long observedSize,
        DateTime observedMtime,
        int requestedBytes,
        bool allowEmpty = false)
    {
        Directory.CreateDirectory(_layout.StagingRoot);
        var stagedPath = Path.Combine(_layout.StagingRoot, Guid.NewGuid().ToString("N") + ".raw.tmp");
        var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
        var startOffset = checkpoint.LastDurableByteOffset;
        var bytesWritten = 0;
        var completeLines = 0L;
        var lastCompleteBoundary = checkpoint.LastCompleteBoundary;

        using var objectHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var tailSegmentHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            using (var output = new FileStream(
                stagedPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                BufferBytes,
                FileOptions.WriteThrough))
            {
                while (bytesWritten < requestedBytes)
                {
                    var wanted = Math.Min(buffer.Length, requestedBytes - bytesWritten);
                    var read = input.Read(buffer, 0, wanted);
                    if (read == 0)
                    {
                        break;
                    }

                    output.Write(buffer, 0, read);
                    objectHash.AppendData(buffer, 0, read);
                    InspectLineBoundaries(
                        buffer.AsSpan(0, read),
                        startOffset + bytesWritten,
                        tailSegmentHash,
                        ref completeLines,
                        ref lastCompleteBoundary);
                    bytesWritten += read;
                }

                output.Flush(flushToDisk: true);
            }

            if (bytesWritten == 0 && !allowEmpty)
            {
                File.Delete(stagedPath);
                return new StagedChunk(0, null!);
            }

            var rawObjectHash = ToSha256(objectHash.GetHashAndReset());
            var tailHash = ToSha256(tailSegmentHash.GetHashAndReset());
            var endOffset = startOffset + bytesWritten;
            var pendingLength = completeLines > 0
                ? endOffset - lastCompleteBoundary
                : checkpoint.PendingPartialTailLength + bytesWritten;
            var pendingHash = pendingLength == 0
                ? EmptySha256
                : completeLines > 0 || checkpoint.PendingPartialTailLength == 0
                    ? tailHash
                    : ChainPendingHash(checkpoint.PendingPartialTailHash, tailHash, bytesWritten);

            var objectRelativePath = _layout.ObjectRelativePath(rawObjectHash);
            var manifest = new RawObjectManifest(
                1,
                source.Provider,
                source.PathTag,
                source.OriginalPath,
                source.CanonicalPath,
                sourceFileIdentity,
                checkpoint.Generation,
                startOffset,
                endOffset,
                bytesWritten,
                rawObjectHash,
                objectRelativePath,
                "none",
                completeLines,
                lastCompleteBoundary,
                DateTime.UtcNow);
            var nextCheckpoint = checkpoint with
            {
                SourcePathOriginal = source.OriginalPath,
                SourcePathCanonical = source.CanonicalPath,
                SourcePathExtended = source.ExtendedPath,
                LastDurableByteOffset = endOffset,
                LastCompleteBoundary = lastCompleteBoundary,
                LastObservedSize = observedSize,
                LastObservedMtimeUtc = observedMtime,
                PendingPartialTailLength = pendingLength,
                PendingPartialTailHash = pendingHash,
                PendingHashAlgorithm = PendingHashAlgorithm,
                RawManifestCount = checkpoint.RawManifestCount + 1,
                UpdatedUtc = DateTime.UtcNow
            };
            var transaction = new RawCommitTransaction(
                1,
                $"{source.PathTag}:g{checkpoint.Generation}:{startOffset}-{endOffset}",
                Path.GetRelativePath(_layout.Root, stagedPath),
                manifest,
                nextCheckpoint);
            return new StagedChunk(bytesWritten, transaction);
        }
        catch
        {
            TryDeleteMutable(stagedPath);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private CommitOutcome Commit(RawCommitTransaction transaction)
    {
        var transactionPath = _layout.TransactionPath(
            transaction.Manifest.PathTag,
            transaction.Manifest.Generation,
            transaction.Manifest.StartOffset);
        AtomicJsonFile.WriteMutable(transactionPath, transaction);
        var outcome = EnsureRawObject(transaction);
        _observer.OnBoundary(CommitBoundary.AfterRawObjectCommit, transaction);

        var manifestCreated = AtomicJsonFile.WriteImmutable(_layout.ManifestPath(transaction.Manifest), transaction.Manifest);
        _observer.OnBoundary(CommitBoundary.AfterManifestCommit, transaction);

        AtomicJsonFile.WriteMutable(_layout.CheckpointPath(transaction.Manifest.PathTag), transaction.NextCheckpoint);
        _observer.OnBoundary(CommitBoundary.AfterCheckpointCommit, transaction);

        TryDeleteMutable(transactionPath);
        return new CommitOutcome(outcome, manifestCreated);
    }

    private int RecoverTransactions(string pathTag)
    {
        var directory = _layout.TransactionDirectory(pathTag);
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        var recovered = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly)
                     .Order(StringComparer.Ordinal))
        {
            var transaction = AtomicJsonFile.Read<RawCommitTransaction>(path)
                ?? throw new InvalidDataException("Raw transaction journal is unreadable.");
            EnsureRawObject(transaction);
            AtomicJsonFile.WriteImmutable(_layout.ManifestPath(transaction.Manifest), transaction.Manifest);

            var current = ReadCheckpoint(pathTag);
            if (current is null
                || current.Generation < transaction.NextCheckpoint.Generation
                || (current.Generation == transaction.NextCheckpoint.Generation
                    && current.LastDurableByteOffset < transaction.NextCheckpoint.LastDurableByteOffset))
            {
                AtomicJsonFile.WriteMutable(_layout.CheckpointPath(pathTag), transaction.NextCheckpoint);
            }

            TryDeleteMutable(path);
            recovered++;
        }

        return recovered;
    }

    private bool EnsureRawObject(RawCommitTransaction transaction)
    {
        var finalPath = Path.Combine(_layout.Root, transaction.Manifest.ObjectRelativePath);
        var stagedPath = Path.Combine(_layout.Root, transaction.StagedRelativePath);
        if (File.Exists(finalPath))
        {
            var existing = SourcePrefixHasher.Hash(finalPath, transaction.Manifest.UncompressedSize);
            if (existing.Bytes != transaction.Manifest.UncompressedSize
                || !string.Equals(existing.Sha256, transaction.Manifest.RawObjectSha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Existing content-addressed Raw object failed hash verification.");
            }

            TryDeleteMutable(stagedPath);
            return false;
        }

        if (!File.Exists(stagedPath))
        {
            throw new InvalidDataException("Transaction has neither a committed object nor recoverable staged bytes.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        AtomicJsonFile.MoveWithRetry(stagedPath, finalPath, overwrite: false);
        File.SetAttributes(finalPath, File.GetAttributes(finalPath) | FileAttributes.ReadOnly);
        return true;
    }

    private static void InspectLineBoundaries(
        ReadOnlySpan<byte> bytes,
        long absoluteStart,
        IncrementalHash tailHash,
        ref long completeLines,
        ref long lastCompleteBoundary)
    {
        var cursor = 0;
        while (cursor < bytes.Length)
        {
            var relative = bytes[cursor..].IndexOf((byte)'\n');
            if (relative < 0)
            {
                tailHash.AppendData(bytes[cursor..]);
                return;
            }

            if (relative > 0)
            {
                tailHash.AppendData(bytes.Slice(cursor, relative));
            }

            tailHash.GetHashAndReset();
            completeLines++;
            lastCompleteBoundary = absoluteStart + cursor + relative + 1;
            cursor += relative + 1;
        }
    }

    private static RawCheckpoint NewCheckpoint(
        RawSourceDescriptor source,
        string identity,
        int generation,
        long observedSize,
        DateTime observedMtime) =>
        new(
            1,
            source.Provider,
            source.PathTag,
            source.OriginalPath,
            source.CanonicalPath,
            source.ExtendedPath,
            identity,
            generation,
            0,
            0,
            observedSize,
            observedMtime,
            0,
            EmptySha256,
            PendingHashAlgorithm,
            0,
            DateTime.UtcNow);

    private static string ChainPendingHash(string previousHash, string segmentHash, int segmentBytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Convert.FromHexString(previousHash[7..]));
        hash.AppendData(Convert.FromHexString(segmentHash[7..]));
        Span<byte> length = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(length, segmentBytes);
        hash.AppendData(length);
        return ToSha256(hash.GetHashAndReset());
    }

    private static string StableTag(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(value))))
            .ToLowerInvariant()[..24];

    private static string ToSha256(byte[] bytes) => "sha256:" + Convert.ToHexString(bytes).ToLowerInvariant();

    private static void TryDeleteMutable(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        AtomicJsonFile.DeleteWithRetry(path);
    }

    private sealed record StagedChunk(int Bytes, RawCommitTransaction Transaction);
    private sealed record CommitOutcome(bool ObjectCreated, bool ManifestCreated);
}
