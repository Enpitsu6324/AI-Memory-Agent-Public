namespace AIMemoryAgent.MemoryCore;

public static class VaultPaths
{
    public static string Resolve(string dataRoot, string? requested)
    {
        var root = Path.GetFullPath(dataRoot);
        var configured = string.IsNullOrWhiteSpace(requested)
            ? Path.Combine(root, "vault")
            : Environment.ExpandEnvironmentVariables(requested.Trim());
        if (!Path.IsPathFullyQualified(configured)) throw new ArgumentException("Vault root must be absolute.", nameof(requested));
        var vault = Path.GetFullPath(configured);
        var hot = new[] { "raw", "canonical", "index", "memory", "control" };
        if (IsWithin(root, vault) || hot.Any(name => Overlaps(vault, Path.Combine(root, name))))
            throw new ArgumentException("Vault root overlaps device-local data.", nameof(requested));
        return vault;
    }

    public static bool Overlaps(string first, string second) => IsWithin(first, second) || IsWithin(second, first);

    private static bool IsWithin(string path, string parent) =>
        string.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(parent), StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
