namespace AIMemoryAgent.RawArchive;

public sealed class ArchiveLayout
{
    public ArchiveLayout(string root)
    {
        Root = Path.GetFullPath(root);
    }

    public string Root { get; }
    public string ObjectsRoot => Path.Combine(Root, "objects", "sha256");
    public string ManifestsRoot => Path.Combine(Root, "manifests");
    public string CheckpointsRoot => Path.Combine(Root, "checkpoints");
    public string TransactionsRoot => Path.Combine(Root, "transactions");
    public string StagingRoot => Path.Combine(Root, "staging");

    public string CheckpointPath(string pathTag) => Path.Combine(CheckpointsRoot, pathTag + ".json");
    public string TransactionDirectory(string pathTag) => Path.Combine(TransactionsRoot, pathTag);
    public string TransactionPath(string pathTag, int generation, long startOffset) =>
        Path.Combine(TransactionDirectory(pathTag), $"g{generation:D6}-{startOffset:D20}.json");
    public string ManifestDirectory(string pathTag, int generation) =>
        Path.Combine(ManifestsRoot, pathTag, $"g{generation:D6}");
    public string ManifestPath(RawObjectManifest manifest) =>
        Path.Combine(ManifestDirectory(manifest.PathTag, manifest.Generation),
            $"{manifest.StartOffset:D20}-{manifest.EndOffset:D20}-{manifest.RawObjectSha256[7..]}.json");

    public string ObjectRelativePath(string sha256) =>
        Path.Combine("objects", "sha256", sha256[7..9], sha256[7..] + ".raw");
    public string ObjectPath(string sha256) => Path.Combine(Root, ObjectRelativePath(sha256));
}
