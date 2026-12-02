namespace AIMemoryAgent.RawArchive;

public sealed record RawSourceDescriptor(
    string Provider,
    string OriginalPath,
    string CanonicalPath,
    string ExtendedPath,
    string PathTag);

public sealed record SourceFileIdentity(string Value)
{
    public override string ToString() => Value;
}

public sealed record RawCheckpoint(
    int SchemaVersion,
    string Provider,
    string PathTag,
    string SourcePathOriginal,
    string SourcePathCanonical,
    string SourcePathExtended,
    string SourceFileIdentity,
    int Generation,
    long LastDurableByteOffset,
    long LastCompleteBoundary,
    long LastObservedSize,
    DateTime LastObservedMtimeUtc,
    long PendingPartialTailLength,
    string PendingPartialTailHash,
    string PendingHashAlgorithm,
    int RawManifestCount,
    DateTime UpdatedUtc);

public sealed record RawObjectManifest(
    int SchemaVersion,
    string Provider,
    string PathTag,
    string SourcePathOriginal,
    string SourcePathCanonical,
    string SourceFileIdentity,
    int Generation,
    long StartOffset,
    long EndOffset,
    long UncompressedSize,
    string RawObjectSha256,
    string ObjectRelativePath,
    string Compression,
    long CompleteLineBoundaries,
    long LastCompleteBoundary,
    DateTime CreatedUtc);

public sealed record RawCommitTransaction(
    int SchemaVersion,
    string TransactionId,
    string StagedRelativePath,
    RawObjectManifest Manifest,
    RawCheckpoint NextCheckpoint);

public sealed record RawCollectionResult(
    string PathTag,
    int Generation,
    long SourceBytesObserved,
    long RawBytesCommitted,
    int ObjectsCreated,
    int ObjectsReused,
    int ManifestsCreated,
    int TransactionsRecovered,
    bool GenerationChanged,
    RawCheckpoint Checkpoint);

public sealed record RawArchiveVerification(
    string PathTag,
    int Generation,
    long VerifiedBytes,
    int VerifiedManifests,
    string ReconstructedSha256,
    bool IsContiguous,
    bool AllObjectHashesValid);

public sealed record RawCollectionSummary(
    int SourceFilesObserved,
    long SourceBytesObserved,
    long RawBytesCommitted,
    int ObjectsCreated,
    int ObjectsReused,
    int ManifestsCreated,
    int TransactionsRecovered,
    int GenerationChanges,
    long PeakWorkingSetBytes,
    IReadOnlyList<RawCollectionResult> Files,
    IReadOnlyList<string> UnresolvedGaps,
    int InternalSessionsSkipped = 0);

public enum CommitBoundary
{
    AfterRawObjectCommit,
    AfterManifestCommit,
    AfterCheckpointCommit
}

public interface ICommitBoundaryObserver
{
    void OnBoundary(CommitBoundary boundary, RawCommitTransaction transaction);
}

internal sealed class NoOpCommitBoundaryObserver : ICommitBoundaryObserver
{
    public static NoOpCommitBoundaryObserver Instance { get; } = new();
    public void OnBoundary(CommitBoundary boundary, RawCommitTransaction transaction) { }
}
