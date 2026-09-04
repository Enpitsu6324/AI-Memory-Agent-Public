using System.Collections.ObjectModel;

namespace AIMemoryAgent.Adapters.OpenAI.Local;

public enum DiscoveryOrigin { Explicit, CodexHomeEnvironment, UserProfileFallback }

public sealed record CodexHomeLocation(
    string OriginalPath,
    string FullPath,
    string ResolvedPath,
    string ExtendedPath,
    bool IsReparsePoint,
    DiscoveryOrigin Origin)
{
    public string PrivatePathTag => Sanitization.StableTag(ResolvedPath);
}

public sealed record SourceFile(
    string FullPath,
    string Category,
    long Length,
    DateTime LastWriteUtc)
{
    public string PrivatePathTag => Sanitization.StableTag(FullPath);
}

public sealed record SourceInventory(
    CodexHomeLocation Home,
    IReadOnlyList<SourceFile> ActiveRollouts,
    IReadOnlyList<SourceFile> ArchivedRollouts,
    SourceFile? SessionIndex,
    IReadOnlyList<SourceFile> StateDatabases)
{
    public IEnumerable<SourceFile> AllFiles => ActiveRollouts
        .Concat(ArchivedRollouts)
        .Concat(SessionIndex is null ? [] : [SessionIndex])
        .Concat(StateDatabases);
}

public sealed record JsonlProbeResult(
    long CompleteLines,
    long MalformedLines,
    long OversizedLines,
    bool HasPendingPartialLine,
    long PendingPartialBytes,
    long VisibleUserMessages,
    long VisibleAssistantMessages,
    IReadOnlyDictionary<string, long> EventKinds,
    IReadOnlySet<string> TopLevelKeySets,
    string SchemaFingerprint);

public sealed record AggregateProbeResult(
    int FilesScanned,
    long BytesScanned,
    long CompleteLines,
    long MalformedLines,
    long OversizedLines,
    int FilesWithPartialEof,
    long VisibleUserMessages,
    long VisibleAssistantMessages,
    IReadOnlyDictionary<string, long> EventKinds,
    string SchemaFingerprint);

public enum IntegrityChangeKind { Unchanged, AppendOnly, Added, Removed, ReplacedOrMutated }

public sealed record IntegrityChange(string PathTag, string Category, IntegrityChangeKind Kind);

public sealed record IntegrityReport(
    int FilesBefore,
    int FilesAfter,
    int Unchanged,
    int AppendOnly,
    IReadOnlyList<IntegrityChange> UnexpectedChanges)
{
    public bool Passed => UnexpectedChanges.Count == 0;
}

public sealed record RuntimeFingerprint(
    string AdapterVersion,
    string RuntimeVersion,
    string OperatingSystem,
    IReadOnlyDictionary<string, string> ObservedClientVersions,
    string Fingerprint);

public sealed record DoctorReport(
    SourceInventory Inventory,
    AggregateProbeResult Probe,
    RuntimeFingerprint Runtime,
    IntegrityReport? Integrity,
    string Health,
    IReadOnlyList<string> Findings);

internal static class ReadOnlyCollections
{
    public static IReadOnlyDictionary<string, long> Freeze(this IDictionary<string, long> source) =>
        new ReadOnlyDictionary<string, long>(source);
}
