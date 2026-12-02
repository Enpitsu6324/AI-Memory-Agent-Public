namespace AIMemoryAgent.Canonical;

public sealed record CanonicalMessage(
    string MessageId,
    string ConversationId,
    int Sequence,
    string Role,
    DateTime TimestampUtc,
    DateTime IngestedUtc,
    string SourceEventId,
    string SourceHash,
    string Trust,
    string SourceProvider,
    int SourceGeneration,
    long SourceByteStart,
    long SourceByteEnd,
    IReadOnlyList<string> RawRefs,
    string Body);

public sealed record CanonicalDiagnostic(
    int Sequence,
    string Kind,
    string Status,
    int SourceGeneration,
    long SourceByteStart,
    long SourceByteEnd,
    string SourceHash,
    IReadOnlyList<string> RawRefs);

public sealed record CanonicalConversation(
    string ConversationId,
    string Source,
    string SourceThreadId,
    DateTime FirstSeenUtc,
    DateTime LastSeenUtc,
    string ProjectKey,
    string MachineId,
    string Coverage,
    IReadOnlyList<CanonicalMessage> Messages,
    IReadOnlyList<CanonicalDiagnostic> Diagnostics)
{
    public const string InternalCoverage = "internal";
}

public sealed record CanonicalBuildResult(
    string RawSnapshotId,
    long RawBytes,
    int RawObjects,
    int RawManifests,
    int Conversations,
    int UserMessages,
    int AssistantMessages,
    int Diagnostics,
    long OmittedKnownEvents,
    long UnknownEvents,
    int PartialConversations,
    int DuplicateMessageIds,
    int ProvenanceFailures,
    int HiddenReasoningLeakage,
    int InternalOrchestrationLeakage,
    long OversizedEvents,
    long MalformedEvents,
    long PeakWorkingSetBytes,
    IReadOnlyList<CanonicalConversation> Items);

public enum CanonicalCommitBoundary
{
    AfterOldConversationMoved,
    AfterNewConversationCommitted
}

public interface ICanonicalCommitObserver
{
    void OnBoundary(CanonicalCommitBoundary boundary, string conversationId);
}

internal sealed class NoOpCanonicalCommitObserver : ICanonicalCommitObserver
{
    public static NoOpCanonicalCommitObserver Instance { get; } = new();
    public void OnBoundary(CanonicalCommitBoundary boundary, string conversationId) { }
}
