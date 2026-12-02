using System.Security.Cryptography;
using System.Text;

namespace AIMemoryAgent.MemoryCore;

public sealed class MemoryEngine(IMemoryRepository repository, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public IReadOnlyList<VaultMemory> List() => repository.ReadAll();

    public IReadOnlyList<VaultMemory> RegisterCandidates(IEnumerable<MemoryCandidate> candidates,
        IDictionary<string, VaultMemory>? snapshot = null)
    {
        var registered = new List<VaultMemory>();
        foreach (var candidate in candidates)
        {
            Validate(candidate);
            var id = MemoryIdentity(candidate);
            var existing = ReadMemory(id, snapshot);
            var evidence = VaultGraph.UnionEvidence(candidate.Evidence);
            if (existing is not null && evidence.All(item => existing.Evidence.Any(known =>
                    known.ConversationId == item.ConversationId && known.MessageId == item.MessageId
                    && known.SourceHash == item.SourceHash && known.BlockNumber == item.BlockNumber
                    && item.RawRefs.All(raw => known.RawRefs.Contains(raw, StringComparer.Ordinal)))))
            {
                registered.Add(existing);
                continue;
            }

            var revision = Create(id, candidate.Kind, candidate.ProjectKey, MemoryStatus.Candidate, candidate.Origin,
                candidate.Statement, candidate.Source ?? MemorySourceContext.Unknown, evidence, existing);
            var written = Append(existing, revision);
            if (snapshot is not null) snapshot[id] = written;
            registered.Add(written);
        }
        return registered;
    }

    public VaultMemory Activate(string memoryId) => ChangeStatus(memoryId, MemoryStatus.Active);
    public VaultMemory Reject(string memoryId) => ChangeStatus(memoryId, MemoryStatus.Rejected);

    public VaultMemory ApplyManualOverride(string memoryId, string statement, MemoryStatus status, MemorySourceReference[]? evidence = null)
    {
        if (status == MemoryStatus.Superseded)
            throw new MemoryDomainException("MEMORY_MANUAL_SUPERSEDE_TARGET_REQUIRED", "Manual supersede requires a replacement memory.");
        if (string.IsNullOrWhiteSpace(statement))
            throw new MemoryDomainException("MEMORY_EMPTY_STATEMENT", "Memory statement cannot be empty.");

        var current = Find(memoryId);
        return Append(current, Create(memoryId, current.Kind, current.ProjectKey, status, MemoryRevisionOrigin.Manual,
            statement, current.Current.Source, evidence ?? current.Evidence, current));
    }

    public VaultMemory ResolveConflict(string memoryId, string selectedHash, IReadOnlyList<string> expectedManualHeads)
    {
        var current = Find(memoryId);
        var actual = current.ManualHeads.Select(item => item.ContentHash).ToHashSet(StringComparer.Ordinal);
        if (!current.HasConflict || !actual.SetEquals(expectedManualHeads) || !actual.Contains(selectedHash))
            throw new MemoryDomainException("MEMORY_CONFLICT_CHANGED", "并发修订已变化，请刷新后重新选择。");
        var selected = current.ManualHeads.Single(item => item.ContentHash == selectedHash);
        return Append(current, Create(memoryId, current.Kind, current.ProjectKey, selected.Status, MemoryRevisionOrigin.Manual,
            selected.Statement, selected.Source, current.Evidence, current, selected.ReplacedByMemoryId));
    }

    public (VaultMemory Superseded, VaultMemory Replacement) Supersede(string memoryId, MemoryCandidate replacement)
    {
        Validate(replacement);
        var current = Find(memoryId);
        var replacementId = MemoryIdentity(replacement);
        if (replacementId == memoryId)
            throw new MemoryDomainException("MEMORY_SUPERSEDE_SELF", "Replacement must be a distinct memory.");

        var existing = repository.ReadMemory(replacementId);
        var active = Append(existing, Create(replacementId, replacement.Kind, replacement.ProjectKey, MemoryStatus.Active,
            MemoryRevisionOrigin.Manual, replacement.Statement, replacement.Source ?? MemorySourceContext.Unknown, replacement.Evidence, existing));
        var superseded = Append(current, Create(memoryId, current.Kind, current.ProjectKey, MemoryStatus.Superseded,
            MemoryRevisionOrigin.Manual, current.Current.Statement, current.Current.Source, current.Evidence, current, replacementId));
        return (superseded, active);
    }

    public ModelSupersedeResult MarkSupersededByModel(string memoryId, string replacementId,
        IDictionary<string, VaultMemory>? snapshot = null)
    {
        var current = ReadMemory(memoryId, snapshot);
        if (current is null || memoryId == replacementId) return ModelSupersedeResult.Unchanged;
        if (current.HasManualRevision) return ModelSupersedeResult.Manual;
        if (current.Current.Status is MemoryStatus.Superseded or MemoryStatus.Rejected) return ModelSupersedeResult.Unchanged;
        var written = Append(current, Create(current.MemoryId, current.Kind, current.ProjectKey, MemoryStatus.Superseded,
            MemoryRevisionOrigin.Model, current.Current.Statement, current.Current.Source, current.Evidence, current, replacementId));
        if (snapshot is not null) snapshot[memoryId] = written;
        return ModelSupersedeResult.Changed;
    }

    /// <summary>Candidate merge drops pure process detail; manual memories are never touched.</summary>
    public bool MarkRejectedByModel(string memoryId, IDictionary<string, VaultMemory>? snapshot = null)
    {
        var current = ReadMemory(memoryId, snapshot);
        if (current is null || current.HasManualRevision || current.Current.Status != MemoryStatus.Candidate) return false;
        var written = Append(current, Create(current.MemoryId, current.Kind, current.ProjectKey, MemoryStatus.Rejected,
            MemoryRevisionOrigin.Model, current.Current.Statement, current.Current.Source, current.Evidence, current));
        if (snapshot is not null) snapshot[memoryId] = written;
        return true;
    }

    private VaultMemory ChangeStatus(string memoryId, MemoryStatus status)
    {
        var current = Find(memoryId);
        if (current.Current.Origin == MemoryRevisionOrigin.Manual && current.Current.Status == status && !current.HasConflict)
            return current;
        return Append(current, Create(memoryId, current.Kind, current.ProjectKey, status, MemoryRevisionOrigin.Manual,
            current.Current.Statement, current.Current.Source, current.Evidence, current));
    }

    private VaultMemory? ReadMemory(string id, IDictionary<string, VaultMemory>? snapshot) =>
        snapshot is null ? repository.ReadMemory(id) : snapshot.TryGetValue(id, out var memory) ? memory : null;

    private VaultMemory Find(string memoryId) => repository.ReadMemory(memoryId)
        ?? throw new MemoryDomainException("MEMORY_NOT_FOUND", "Memory does not exist.");

    private VaultMemory Append(VaultMemory? previous, VaultRevision revision)
    {
        var written = repository.Append(revision).Revision;
        return VaultGraph.Merge([.. previous?.Revisions ?? [], written])!;
    }

    private VaultRevision Create(string memoryId, MemoryKind kind, string project, MemoryStatus status,
        MemoryRevisionOrigin origin, string statement, MemorySourceContext source, MemorySourceReference[] evidence,
        VaultMemory? previous, string? replacedBy = null) =>
        new(memoryId, kind, project, status, origin, _clock.GetUtcNow().UtcDateTime, repository.MachineId,
            previous?.Heads.Select(VaultGraph.HexHash).ToArray() ?? [], replacedBy, source, evidence, statement);

    private static void Validate(MemoryCandidate candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate.Statement))
            throw new MemoryDomainException("MEMORY_EMPTY_STATEMENT", "Memory statement cannot be empty.");
        if (candidate.Evidence.Length == 0)
            throw new MemoryDomainException("MEMORY_EVIDENCE_REQUIRED", "Memory requires source evidence.");
        if (candidate.IsSensitive)
            throw new MemoryDomainException("MEMORY_SENSITIVE_REJECTED", "Sensitive candidate was rejected.");
        if (candidate.Origin is not (MemoryRevisionOrigin.RuleBased or MemoryRevisionOrigin.Model))
            throw new MemoryDomainException("MEMORY_AUTOMATIC_ORIGIN_INVALID", "Automatic candidates must use an automatic origin.");
    }

    public static string MemoryIdentity(MemoryCandidate candidate)
    {
        var normalized = string.Join(' ', candidate.Statement.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        var value = string.Join("\0", candidate.Kind, candidate.ProjectKey, normalized);
        return "mem_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..32];
    }
}
