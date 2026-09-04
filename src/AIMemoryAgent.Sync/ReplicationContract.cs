using AIMemoryAgent.Persistence;

namespace AIMemoryAgent.Sync;

public interface IReplicationEngine
{
    ValueTask ReplicateCommittedAsync(ContentId id, CancellationToken cancellationToken = default);
}
