namespace AIMemoryAgent.Access;

public sealed record CapabilitySet(int ProtocolVersion, int CanonicalSchema, IReadOnlySet<string> Capabilities);
public sealed record MemorySearchRequest(string Query, string? ProjectKey, int Limit = 10);
public sealed record MemorySearchHit(string MemoryId, string Title, double Score);

public interface IMemoryAccessContractV1
{
    ValueTask<CapabilitySet> GetCapabilitiesAsync(CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<MemorySearchHit>> SearchMemoriesAsync(MemorySearchRequest request, CancellationToken cancellationToken = default);
}
