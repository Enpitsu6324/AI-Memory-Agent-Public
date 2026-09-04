namespace AIMemoryAgent.Adapters.OpenAI.Local;

public sealed class SourceInventoryReader
{
    private static readonly EnumerationOptions Options = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        ReturnSpecialDirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public SourceInventory Read(CodexHomeLocation home)
    {
        var active = ReadRollouts(Path.Combine(home.ResolvedPath, "sessions"), "active-rollout");
        var archived = ReadRollouts(Path.Combine(home.ResolvedPath, "archived_sessions"), "archived-rollout");
        var sessionIndex = ReadIfPresent(Path.Combine(home.ResolvedPath, "session_index.jsonl"), "session-index");
        var stateDatabases = Directory.Exists(home.ResolvedPath)
            ? Directory.EnumerateFiles(home.ResolvedPath, "state_*.sqlite", SearchOption.TopDirectoryOnly)
                .Select(path => ReadIfPresent(path, "state-db"))
                .Where(file => file is not null)
                .Cast<SourceFile>()
                .OrderBy(file => file.FullPath, StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];

        return new SourceInventory(home, active, archived, sessionIndex, stateDatabases);
    }

    private static IReadOnlyList<SourceFile> ReadRollouts(string root, string category)
    {
        if (!Directory.Exists(root))
        {
            return [];
        }

        return Directory.EnumerateFiles(root, "rollout-*.jsonl", Options)
            .Select(path => ReadIfPresent(path, category))
            .Where(file => file is not null)
            .Cast<SourceFile>()
            .OrderBy(file => file.FullPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static SourceFile? ReadIfPresent(string path, string category)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new SourceFile(info.FullName, category, info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
