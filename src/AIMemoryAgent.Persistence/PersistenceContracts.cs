namespace AIMemoryAgent.Persistence;

public readonly record struct ContentId(string Value);

public interface IRawEvidenceStore
{
    ValueTask<ContentId> StoreImmutableAsync(Stream source, CancellationToken cancellationToken = default);
}

public interface ICanonicalTextStore
{
    ValueTask<Stream?> OpenReadAsync(ContentId id, CancellationToken cancellationToken = default);
}
