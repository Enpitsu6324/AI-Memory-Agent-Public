namespace AIMemoryAgent.Gateway;

public sealed record ModelPromptRules(string Version, string Text)
{
    public static ModelPromptRules? LoadInstalled() => Read(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "plugins", "cache", "ponytail", "ponytail"));

    internal static ModelPromptRules? Read(string root)
    {
        if (!Directory.Exists(root)) return null;
        try
        {
            var latest = Directory.EnumerateDirectories(root).Select(path =>
                (Path: path, Parsed: System.Version.TryParse(Path.GetFileName(path), out var version) ? version : null))
                .Where(item => item.Parsed is not null).OrderByDescending(item => item.Parsed).FirstOrDefault();
            if (latest.Path is null) return null;
            var path = Path.Combine(latest.Path, ".agents", "rules", "ponytail.md");
            return File.Exists(path) ? new ModelPromptRules(Path.GetFileName(latest.Path), File.ReadAllText(path)) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { return null; }
    }
}
