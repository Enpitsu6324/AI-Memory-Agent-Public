namespace AIMemoryAgent.Gateway;

public sealed record ProductPaths(
    string DataRoot,
    string RawRoot,
    string CanonicalRoot,
    string MemoryRoot,
    string IndexRoot,
    string ControlRoot,
    string SettingsPath)
{
    public static ProductPaths Resolve(string? explicitDataRoot = null, string? explicitSettingsPath = null)
    {
        var dataRoot = explicitDataRoot ?? Environment.GetEnvironmentVariable("AIMEMORY_DATA_ROOT") ?? FindExistingDataRoot();
        dataRoot = Path.GetFullPath(dataRoot);
        var settings = explicitSettingsPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AI Memory Agent", "settings-v1.json");
        return new ProductPaths(
            dataRoot,
            Path.Combine(dataRoot, "raw"),
            Path.Combine(dataRoot, "canonical"),
            Path.Combine(dataRoot, "memory"),
            Path.Combine(dataRoot, "index"),
            Path.Combine(dataRoot, "memory", "control"),
            Path.GetFullPath(settings));
    }

    private static string FindExistingDataRoot()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            var directory = new DirectoryInfo(start);
            while (directory is not null)
            {
                var candidate = Path.Combine(directory.FullName, "AI-Memory");
                if (Directory.Exists(candidate)) return candidate;
                directory = directory.Parent;
            }
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI Memory Agent", "data");
    }
}