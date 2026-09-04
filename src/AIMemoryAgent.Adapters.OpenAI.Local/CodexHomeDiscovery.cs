namespace AIMemoryAgent.Adapters.OpenAI.Local;

public sealed class CodexHomeDiscovery
{
    public CodexHomeLocation Discover(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Describe(explicitPath, DiscoveryOrigin.Explicit);
        }

        var fromEnvironment = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(fromEnvironment) && Directory.Exists(fromEnvironment))
        {
            return Describe(fromEnvironment, DiscoveryOrigin.CodexHomeEnvironment);
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(profile))
        {
            throw new DirectoryNotFoundException("The user profile directory could not be discovered.");
        }

        return Describe(Path.Combine(profile, ".codex"), DiscoveryOrigin.UserProfileFallback);
    }

    public CodexHomeLocation Describe(string path, DiscoveryOrigin origin)
    {
        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
        var info = new DirectoryInfo(full);
        var isReparsePoint = info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        var resolved = full;

        if (isReparsePoint)
        {
            try
            {
                resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full;
            }
            catch (IOException)
            {
                resolved = full;
            }
        }

        resolved = Path.GetFullPath(resolved);
        return new CodexHomeLocation(path, full, resolved, ToExtendedPath(resolved), isReparsePoint, origin);
    }

    internal static string ToExtendedPath(string fullPath)
    {
        if (fullPath.StartsWith("\\\\?\\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith("\\\\", StringComparison.Ordinal)
            ? "\\\\?\\UNC\\" + fullPath[2..]
            : "\\\\?\\" + fullPath;
    }
}
