namespace AIMemoryAgent.MemoryCore;

public enum MemoryKind
{
    Fact,
    Preference,
    Decision,
    Event,
    ProjectState
}

public enum MemoryStatus
{
    Candidate,
    Active,
    Superseded,
    Rejected
}

public enum MemoryRevisionOrigin
{
    RuleBased,
    Manual,
    Model
}

public sealed record MemorySourceReference(
    string ConversationId,
    string MessageId,
    string SourceHash,
    string[] RawRefs,
    int? BlockNumber = null);

public sealed record ExtractionInput(
    string WorkId,
    string ConversationId,
    string MessageId,
    string Role,
    DateTime TimestampUtc,
    string ProjectKey,
    string SourceHash,
    string[] RawRefs,
    string Body,
    MemorySourceContext? Source = null);

public sealed record MemoryCandidate(
    MemoryKind Kind,
    string Statement,
    string ProjectKey,
    double Confidence,
    int Importance,
    bool IsSensitive,
    DateTime ObservedUtc,
    MemorySourceReference[] Evidence,
    MemorySourceContext? Source = null,
    MemoryRevisionOrigin Origin = MemoryRevisionOrigin.RuleBased);

public enum ModelSupersedeResult { Unchanged, Changed, Manual }

public interface IMemoryCandidateExtractor
{
    IReadOnlyList<MemoryCandidate> Extract(ExtractionInput input);
}

public interface IMemoryRepository
{
    string MachineId { get; }
    IReadOnlyList<VaultMemory> ReadAll();
    VaultMemory? ReadMemory(string memoryId) => ReadAll().FirstOrDefault(memory => memory.MemoryId == memoryId);
    VaultAppendResult Append(VaultRevision revision);
}

public sealed class MemoryDomainException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}
