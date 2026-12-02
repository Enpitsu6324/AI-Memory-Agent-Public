namespace AIMemoryAgent.MemoryCore;

public sealed record MemorySourceContext(string Source, string Label, string Title, string Excerpt)
{
    public static MemorySourceContext Unknown { get; } = new("unknown", "来源未知", "", "");
}

public sealed record VaultRevision(
    string MemoryId,
    MemoryKind Kind,
    string ProjectKey,
    MemoryStatus Status,
    MemoryRevisionOrigin Origin,
    DateTime CreatedUtc,
    string MachineId,
    string[] ParentHashes,
    string? ReplacedByMemoryId,
    MemorySourceContext Source,
    MemorySourceReference[] Evidence,
    string Statement,
    string ContentHash = "");

public sealed record VaultMemory(
    string MemoryId,
    MemoryKind Kind,
    string ProjectKey,
    VaultRevision Current,
    VaultRevision[] Revisions,
    VaultRevision[] Heads,
    VaultRevision[] ManualHeads,
    MemorySourceReference[] Evidence)
{
    public bool HasManualRevision => ManualHeads.Length != 0;
    public bool HasConflict => ManualHeads.Length > 1;
}

public sealed record VaultDiagnostic(string Path, string Code, string Explanation);
public sealed record VaultSnapshot(IReadOnlyList<VaultMemory> Memories, IReadOnlyList<VaultDiagnostic> Diagnostics);
public sealed record VaultAppendResult(VaultRevision Revision, bool Written);

public static class VaultGraph
{
    private static readonly IComparer<VaultRevision> RevisionOrder = Comparer<VaultRevision>.Create((left, right) =>
    {
        var order = left!.CreatedUtc.CompareTo(right!.CreatedUtc);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.MachineId, right.MachineId);
        return order != 0 ? order : StringComparer.Ordinal.Compare(left.ContentHash, right.ContentHash);
    });

    public static VaultMemory? Merge(IEnumerable<VaultRevision> revisions, Action<string>? invalid = null)
    {
        var first = revisions.Order(RevisionOrder).FirstOrDefault();
        if (first is null) return null;
        var byHash = new Dictionary<string, VaultRevision>(StringComparer.Ordinal);
        foreach (var revision in revisions)
        {
            if (revision.MemoryId != first.MemoryId || revision.Kind != first.Kind || revision.ProjectKey != first.ProjectKey)
            {
                invalid?.Invoke(revision.ContentHash);
                continue;
            }
            byHash.TryAdd(HexHash(revision), revision);
        }

        var children = byHash.Keys.ToDictionary(hash => hash, _ => new List<string>(), StringComparer.Ordinal);
        var parentsRemaining = new Dictionary<string, int>(StringComparer.Ordinal);
        var ready = new PriorityQueue<VaultRevision, VaultRevision>(RevisionOrder);
        foreach (var (hash, revision) in byHash)
        {
            var parents = revision.ParentHashes.Where(byHash.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
            parentsRemaining.Add(hash, parents.Length);
            foreach (var parent in parents) children[parent].Add(hash);
            if (parents.Length == 0) ready.Enqueue(revision, revision);
        }

        var ordered = new List<VaultRevision>(byHash.Count);
        while (ready.TryDequeue(out var revision, out _))
        {
            ordered.Add(revision);
            foreach (var child in children[HexHash(revision)])
            {
                if (--parentsRemaining[child] == 0) ready.Enqueue(byHash[child], byHash[child]);
            }
        }

        foreach (var (hash, counter) in parentsRemaining)
            if (counter != 0) invalid?.Invoke(byHash[hash].ContentHash);
        if (ordered.Count == 0) return null;

        var manualAncestors = new HashSet<string>(StringComparer.Ordinal);
        var manualHeads = new List<VaultRevision>();
        foreach (var revision in ordered.AsEnumerable().Reverse())
        {
            var isManualAncestor = manualAncestors.Contains(HexHash(revision));
            if (revision.Origin == MemoryRevisionOrigin.Manual && !isManualAncestor) manualHeads.Add(revision);
            if (isManualAncestor || revision.Origin == MemoryRevisionOrigin.Manual)
                manualAncestors.UnionWith(revision.ParentHashes);
        }

        var referenced = ordered.SelectMany(item => item.ParentHashes).ToHashSet(StringComparer.Ordinal);
        var heads = ordered.Where(revision => !referenced.Contains(HexHash(revision))).ToArray();
        var current = ordered.LastOrDefault(item => item.Origin == MemoryRevisionOrigin.Manual) ?? ordered[^1];
        return new VaultMemory(first.MemoryId, first.Kind, first.ProjectKey, current, ordered.ToArray(), heads,
            manualHeads.AsEnumerable().Reverse().ToArray(), UnionEvidence(ordered.SelectMany(item => item.Evidence)));
    }

    public static string HexHash(VaultRevision revision) => revision.ContentHash["sha256:".Length..];

    public static MemorySourceReference[] UnionEvidence(IEnumerable<MemorySourceReference> refs) => refs
        .GroupBy(item => (item.ConversationId, item.MessageId, item.SourceHash, item.BlockNumber))
        .OrderBy(group => group.Key.ConversationId, StringComparer.Ordinal)
        .ThenBy(group => group.Key.MessageId, StringComparer.Ordinal)
        .ThenBy(group => group.Key.SourceHash, StringComparer.Ordinal)
        .ThenBy(group => group.Key.BlockNumber)
        .Select(group => new MemorySourceReference(group.Key.ConversationId, group.Key.MessageId, group.Key.SourceHash,
            group.SelectMany(item => item.RawRefs).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            group.Key.BlockNumber))
        .ToArray();
}
