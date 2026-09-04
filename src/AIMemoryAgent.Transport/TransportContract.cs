using AIMemoryAgent.Access;

namespace AIMemoryAgent.Transport;

public interface IMemoryTransport
{
    string Name { get; }
    ValueTask RunAsync(IMemoryAccessContractV1 access, CancellationToken cancellationToken = default);
}
