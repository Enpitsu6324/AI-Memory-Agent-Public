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
        RejectBlank(explicitDataRoot, nameof(explicitDataRoot));
        RejectBlank(explicitSettingsPath, nameof(explicitSettingsPath));
        var environmentRoot = Environment.GetEnvironmentVariable("AIMEMORY_DATA_ROOT");
        if (environmentRoot is not null && string.IsNullOrWhiteSpace(environmentRoot))
            throw new InvalidOperationException("AIMEMORY_DATA_ROOT cannot be blank.");
        var dataRoot = explicitDataRoot ?? environmentRoot ?? FindExistingDataRoot();
        dataRoot = Path.GetFullPath(dataRoot);
        var settings = explicitSettingsPath ?? (explicitDataRoot is not null
            ? Path.Combine(dataRoot, "settings-v1.json")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AI Memory Agent", "settings-v1.json"));
        return new ProductPaths(
            dataRoot,
            Path.Combine(dataRoot, "raw"),
            Path.Combine(dataRoot, "canonical"),
            Path.Combine(dataRoot, "memory"),
            Path.Combine(dataRoot, "index"),
            Path.Combine(dataRoot, "memory", "control"),
            Path.GetFullPath(settings));
    }

    private static void RejectBlank(string? value, string name)
    {
        if (value is not null && string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Path cannot be blank.", name);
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
