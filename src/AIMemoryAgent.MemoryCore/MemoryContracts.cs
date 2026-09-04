using System.Security.Cryptography;
using System.Text;
using AIMemoryAgent.Persistence;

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
    Manual
}

public sealed record MemorySourceReference(
    string ConversationId,
    string MessageId,
    string SourceHash,
    string[] RawRefs);

public sealed record ExtractionInput(
    string WorkId,
    string ConversationId,
    string MessageId,
    string Role,
    DateTime TimestampUtc,
    string ProjectKey,
    string SourceHash,
    string[] RawRefs,
    string Body);

public sealed record MemoryCandidate(
    MemoryKind Kind,
    string Statement,
    string ProjectKey,
    double Confidence,
    int Importance,
    bool IsSensitive,
    DateTime ObservedUtc,
    MemorySourceReference[] Evidence);

public sealed record MemoryRevision(
    string RevisionId,
    int RevisionNumber,
    MemoryStatus Status,
    MemoryRevisionOrigin Origin,
    string Statement,
    DateTime CreatedUtc,
    string ContentHash,
    string? ReplacedByMemoryId,
    MemorySourceReference[] Evidence);

public sealed record MemoryDocument(
    string MemoryId,
    MemoryKind Kind,
    string ProjectKey,
    bool HasManualRevision,
    MemoryRevision[] Revisions)
{
    public MemoryRevision Current => Revisions.OrderBy(item => item.RevisionNumber).Last();
}

public interface IMemoryCandidateExtractor
{
    IReadOnlyList<MemoryCandidate> Extract(ExtractionInput input);
}

public interface IMemoryRepository
{
    IReadOnlyList<MemoryDocument> LoadAll();
    void SaveAll(IReadOnlyList<MemoryDocument> documents);
}

public sealed class MemoryDomainException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}

public sealed class MemoryEngine(IMemoryRepository repository)
{
    public IReadOnlyList<MemoryDocument> List() => repository.LoadAll();

    public IReadOnlyList<MemoryDocument> RegisterCandidates(IEnumerable<MemoryCandidate> candidates)
    {
        var documents = repository.LoadAll().ToDictionary(item => item.MemoryId, StringComparer.Ordinal);
        var created = new List<MemoryDocument>();
        foreach (var candidate in candidates)
        {
            Validate(candidate);
            var memoryId = MemoryIdentity(candidate);
            if (documents.TryGetValue(memoryId, out var existing))
            {
                created.Add(existing);
                continue;
            }

            var revision = Revision(
                memoryId,
                1,
                MemoryStatus.Candidate,
                MemoryRevisionOrigin.RuleBased,
                candidate.Statement,
                candidate.ObservedUtc,
                null,
                candidate.Evidence);
            var document = new MemoryDocument(memoryId, candidate.Kind, candidate.ProjectKey, false, [revision]);
            documents[memoryId] = document;
            created.Add(document);
        }

        repository.SaveAll(documents.Values.OrderBy(item => item.MemoryId, StringComparer.Ordinal).ToArray());
        return created;
    }

    public MemoryDocument Activate(string memoryId) =>
        ChangeStatus(memoryId, MemoryStatus.Active, MemoryRevisionOrigin.RuleBased);

    public MemoryDocument Reject(string memoryId) =>
        ChangeStatus(memoryId, MemoryStatus.Rejected, MemoryRevisionOrigin.RuleBased);

    public MemoryDocument ApplyManualOverride(
        string memoryId,
        string statement,
        MemoryStatus status,
        DateTime createdUtc,
        MemorySourceReference[]? evidence = null)
    {
        if (status == MemoryStatus.Superseded)
        {
            throw new MemoryDomainException("MEMORY_MANUAL_SUPERSEDE_TARGET_REQUIRED",
                "Manual supersede requires an explicit replacement memory.");
        }

        var documents = repository.LoadAll().ToDictionary(item => item.MemoryId, StringComparer.Ordinal);
        if (!documents.TryGetValue(memoryId, out var current))
        {
            throw new MemoryDomainException("MEMORY_NOT_FOUND", "Memory does not exist.");
        }

        var revision = Revision(
            memoryId,
            current.Revisions.Length + 1,
            status,
            MemoryRevisionOrigin.Manual,
            statement,
            createdUtc,
            null,
            evidence ?? current.Current.Evidence);
        var updated = current with
        {
            HasManualRevision = true,
            Revisions = [.. current.Revisions, revision]
        };
        documents[memoryId] = updated;
        repository.SaveAll(documents.Values.OrderBy(item => item.MemoryId, StringComparer.Ordinal).ToArray());
        return updated;
    }

    public (MemoryDocument Superseded, MemoryDocument Replacement) Supersede(
        string memoryId,
        MemoryCandidate replacement,
        MemoryRevisionOrigin origin)
    {
        Validate(replacement);
        var documents = repository.LoadAll().ToDictionary(item => item.MemoryId, StringComparer.Ordinal);
        if (!documents.TryGetValue(memoryId, out var current))
        {
            throw new MemoryDomainException("MEMORY_NOT_FOUND", "Memory does not exist.");
        }

        if (current.HasManualRevision && origin != MemoryRevisionOrigin.Manual)
        {
            throw new MemoryDomainException("MEMORY_MANUAL_REVISION_PROTECTED",
                "Automatic extraction cannot overwrite a manual revision.");
        }

        var replacementId = MemoryIdentity(replacement);
        if (!documents.TryGetValue(replacementId, out var replacementDocument))
        {
            var candidateRevision = Revision(
                replacementId,
                1,
                MemoryStatus.Active,
                origin,
                replacement.Statement,
                replacement.ObservedUtc,
                null,
                replacement.Evidence);
            replacementDocument = new MemoryDocument(
                replacementId,
                replacement.Kind,
                replacement.ProjectKey,
                origin == MemoryRevisionOrigin.Manual,
                [candidateRevision]);
        }
        else if (replacementDocument.Current.Status != MemoryStatus.Active)
        {
            replacementDocument = AppendStatus(replacementDocument, MemoryStatus.Active, origin, null);
        }

        var superseded = AppendStatus(current, MemoryStatus.Superseded, origin, replacementId);
        documents[memoryId] = superseded;
        documents[replacementId] = replacementDocument;
        repository.SaveAll(documents.Values.OrderBy(item => item.MemoryId, StringComparer.Ordinal).ToArray());
        return (superseded, replacementDocument);
    }

    private MemoryDocument ChangeStatus(
        string memoryId,
        MemoryStatus status,
        MemoryRevisionOrigin origin)
    {
        var documents = repository.LoadAll().ToDictionary(item => item.MemoryId, StringComparer.Ordinal);
        if (!documents.TryGetValue(memoryId, out var current))
        {
            throw new MemoryDomainException("MEMORY_NOT_FOUND", "Memory does not exist.");
        }

        if (current.HasManualRevision && origin != MemoryRevisionOrigin.Manual)
        {
            throw new MemoryDomainException("MEMORY_MANUAL_REVISION_PROTECTED",
                "Automatic extraction cannot overwrite a manual revision.");
        }

        var updated = AppendStatus(current, status, origin, null);
        documents[memoryId] = updated;
        repository.SaveAll(documents.Values.OrderBy(item => item.MemoryId, StringComparer.Ordinal).ToArray());
        return updated;
    }

    private static MemoryDocument AppendStatus(
        MemoryDocument current,
        MemoryStatus status,
        MemoryRevisionOrigin origin,
        string? replacedBy)
    {
        var revision = Revision(
            current.MemoryId,
            current.Revisions.Length + 1,
            status,
            origin,
            current.Current.Statement,
            current.Current.CreatedUtc,
            replacedBy,
            current.Current.Evidence);
        return current with
        {
            HasManualRevision = current.HasManualRevision || origin == MemoryRevisionOrigin.Manual,
            Revisions = [.. current.Revisions, revision]
        };
    }

    private static void Validate(MemoryCandidate candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate.Statement))
        {
            throw new MemoryDomainException("MEMORY_EMPTY_STATEMENT", "Memory statement cannot be empty.");
        }

        if (candidate.Evidence.Length == 0)
        {
            throw new MemoryDomainException("MEMORY_EVIDENCE_REQUIRED", "Memory requires source evidence.");
        }

        if (candidate.IsSensitive)
        {
            throw new MemoryDomainException("MEMORY_SENSITIVE_REJECTED", "Sensitive candidate was rejected.");
        }
    }

    private static string MemoryIdentity(MemoryCandidate candidate)
    {
        var first = candidate.Evidence.OrderBy(item => item.MessageId, StringComparer.Ordinal).First();
        var value = string.Join("\0",
            candidate.Kind,
            candidate.ProjectKey,
            Normalize(candidate.Statement),
            first.ConversationId,
            first.MessageId);
        return "mem_" + Hex(value)[..32];
    }

    private static MemoryRevision Revision(
        string memoryId,
        int number,
        MemoryStatus status,
        MemoryRevisionOrigin origin,
        string statement,
        DateTime createdUtc,
        string? replacedBy,
        MemorySourceReference[] evidence)
    {
        var normalizedTime = createdUtc.ToUniversalTime();
        var normalizedStatement = statement.Replace("\r\n", "\n").Replace('\r', '\n');
        var contentHash = "sha256:" + Hex(normalizedStatement);
        var evidenceKey = string.Join("|", evidence
            .OrderBy(item => item.MessageId, StringComparer.Ordinal)
            .Select(item => item.MessageId + ":" + item.SourceHash));
        var identity = string.Join("\0",
            memoryId,
            number,
            status,
            origin,
            normalizedStatement,
            normalizedTime.ToString("O"),
            replacedBy ?? string.Empty,
            evidenceKey);
        return new MemoryRevision(
            "rev_" + Hex(identity)[..32],
            number,
            status,
            origin,
            normalizedStatement,
            normalizedTime,
            contentHash,
            replacedBy,
            evidence);
    }

    private static string Normalize(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private static string Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
