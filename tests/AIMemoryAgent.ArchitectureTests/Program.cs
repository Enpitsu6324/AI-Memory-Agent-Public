using System.Xml.Linq;
using AIMemoryAgent.Testing;

var suite = new TestSuite("Architecture");
var repositoryRoot = FindRepositoryRoot(AppContext.BaseDirectory);

suite.Add("ProjectReferenceEdgesMatchFrozenLayers", () =>
{
    var allowed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
    {
        ["AIMemoryAgent.Persistence"] = [],
        ["AIMemoryAgent.MemoryCore"] = ["AIMemoryAgent.Persistence"],
        ["AIMemoryAgent.Access"] = [],
        ["AIMemoryAgent.Transport"] = ["AIMemoryAgent.Access"],
        ["AIMemoryAgent.Sync"] = ["AIMemoryAgent.Persistence"],
        ["AIMemoryAgent.Adapters.OpenAI.Local"] = [],
        ["AIMemoryAgent.RawArchive"] = ["AIMemoryAgent.Persistence"],
        ["AIMemoryAgent.Canonical"] = [],
        ["AIMemoryAgent.Adapters.OpenAI.Raw"] = ["AIMemoryAgent.Canonical", "AIMemoryAgent.RawArchive"],
        ["AIMemoryAgent.Adapters.WebExport.Raw"] = ["AIMemoryAgent.Canonical", "AIMemoryAgent.RawArchive"],
        ["AIMemoryAgent.Collector.OpenAI.Local"] =
            ["AIMemoryAgent.Adapters.OpenAI.Local", "AIMemoryAgent.RawArchive"],
        ["AIMemoryAgent.Collector.WebExport.Local"] = ["AIMemoryAgent.RawArchive"],
        ["AIMemoryAgent.Extraction"] =
            ["AIMemoryAgent.Canonical", "AIMemoryAgent.MemoryCore"],
        ["AIMemoryAgent.SearchIndex"] = ["AIMemoryAgent.Access", "AIMemoryAgent.Canonical", "AIMemoryAgent.MemoryCore"],
        ["AIMemoryAgent.Gateway"] =
            ["AIMemoryAgent.Access", "AIMemoryAgent.Adapters.OpenAI.Local", "AIMemoryAgent.Adapters.OpenAI.Raw", "AIMemoryAgent.Adapters.WebExport.Raw", "AIMemoryAgent.Canonical", "AIMemoryAgent.Collector.OpenAI.Local", "AIMemoryAgent.Collector.WebExport.Local", "AIMemoryAgent.Extraction", "AIMemoryAgent.MemoryCore", "AIMemoryAgent.RawArchive", "AIMemoryAgent.SearchIndex"],
        ["AIMemoryAgent.Library"] = ["AIMemoryAgent.Access"],
        ["AIMemoryAgent.Presentation"] = ["AIMemoryAgent.Access"],
        ["AIMemoryAgent.WinUI"] = ["AIMemoryAgent.Access", "AIMemoryAgent.Gateway", "AIMemoryAgent.Presentation"],
        ["AIMemoryAgent.Desktop"] = ["AIMemoryAgent.Access", "AIMemoryAgent.Gateway", "AIMemoryAgent.Library"],
        ["AIMemoryAgent.App"] =
            ["AIMemoryAgent.Access", "AIMemoryAgent.Adapters.OpenAI.Local", "AIMemoryAgent.Adapters.OpenAI.Raw", "AIMemoryAgent.Canonical", "AIMemoryAgent.Collector.OpenAI.Local", "AIMemoryAgent.Extraction", "AIMemoryAgent.Gateway", "AIMemoryAgent.MemoryCore", "AIMemoryAgent.RawArchive"]
    };

    foreach (var project in Directory.EnumerateFiles(Path.Combine(repositoryRoot, "src"), "*.csproj", SearchOption.AllDirectories))
    {
        var name = Path.GetFileNameWithoutExtension(project);
        Check.True(allowed.TryGetValue(name, out var permitted), $"Unclassified source project: {name}");
        var references = XDocument.Load(project).Descendants("ProjectReference")
            .Select(element => Path.GetFileNameWithoutExtension((string?)element.Attribute("Include") ?? string.Empty))
            .ToHashSet(StringComparer.Ordinal);
        Check.True(
            references.SetEquals(permitted!),
            $"{name} references [{string.Join(",", references)}], expected [{string.Join(",", permitted!)}].");
    }
});

suite.Add("ProviderAdapterContainsNoStorageOrWriteApiDependency", () =>
{
    var adapterRoot = Path.Combine(repositoryRoot, "src", "AIMemoryAgent.Adapters.OpenAI.Local");
    var text = ReadSourceTree(adapterRoot);
    foreach (var forbidden in new[]
    {
        "AIMemoryAgent.Persistence",
        "AIMemoryAgent.MemoryCore",
        "AIMemoryAgent.Access",
        "AIMemoryAgent.Transport",
        "AIMemoryAgent.Sync",
        "AIMemoryAgent.RawArchive",
        "FileAccess.Write",
        "FileMode.Create",
        "File.WriteAll",
        "File.AppendAll"
    })
    {
        Check.False(text.Contains(forbidden, StringComparison.Ordinal), $"Forbidden adapter dependency/API: {forbidden}");
    }
});

suite.Add("RawCollectorCannotReachAccessTransportOrSync", () =>
{
    var raw = ReadSourceTree(Path.Combine(repositoryRoot, "src", "AIMemoryAgent.RawArchive"));
    var collector = ReadSourceTree(Path.Combine(repositoryRoot, "src", "AIMemoryAgent.Collector.OpenAI.Local"));
    foreach (var text in new[] { raw, collector })
    {
        foreach (var forbidden in new[]
        {
            "AIMemoryAgent.Access",
            "AIMemoryAgent.Transport",
            "AIMemoryAgent.Sync",
            "AIMemoryAgent.MemoryCore",
            "MCP",
            "RemoteModelClient",
            "HttpClient",
            "Sqlite"
        })
        {
            Check.False(text.Contains(forbidden, StringComparison.OrdinalIgnoreCase), $"Forbidden Phase B coupling: {forbidden}");
        }
    }
});

suite.Add("CanonicalTextCannotReachPhaseDLayersOrNetwork", () =>
{
    foreach (var projectName in new[] { "AIMemoryAgent.Canonical", "AIMemoryAgent.Adapters.OpenAI.Raw" })
    {
        var root = Path.Combine(repositoryRoot, "src", projectName);
        var text = ReadSourceTree(root);
        foreach (var forbidden in new[]
        {
            "AIMemoryAgent.MemoryCore", "AIMemoryAgent.Access", "AIMemoryAgent.Transport",
            "AIMemoryAgent.Sync", "HttpClient", "MCP", "Embedding", "RemoteModelClient"
        })
        {
            Check.False(text.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                $"Forbidden Phase C coupling: {projectName}:{forbidden}");
        }

        Check.False(
            XDocument.Load(Path.Combine(root, projectName + ".csproj")).Descendants("PackageReference").Any(),
            $"{projectName} introduced a package/network dependency.");
    }
});
suite.Add("PhaseDSchedulerAndResourcePolicyStayOutsideMemoryCore", () =>
{
    var coreRoot = Path.Combine(repositoryRoot, "src", "AIMemoryAgent.MemoryCore");
    var extractionRoot = Path.Combine(repositoryRoot, "src", "AIMemoryAgent.Extraction");
    var core = ReadSourceTree(coreRoot);
    var extraction = ReadSourceTree(extractionRoot);

    foreach (var forbidden in new[]
    {
        "IExtractionScheduler", "IResourcePolicy", "IWorkloadDetector",
        "System.Diagnostics.Process", "UnrealEditor", "Ollama", "llama.cpp", "CUDA", "HttpClient"
    })
    {
        Check.False(core.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
            $"Memory Core contains forbidden scheduler/resource/model coupling: {forbidden}");
    }

    foreach (var forbidden in new[]
    {
        "AIMemoryAgent.Access", "AIMemoryAgent.Transport", "AIMemoryAgent.Sync",
        "Microsoft.Data.Sqlite", "HttpClient", "Ollama", "llama.cpp", "CUDA"
    })
    {
        Check.False(extraction.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
            $"Extraction contains forbidden Phase D dependency: {forbidden}");
    }

    foreach (var projectName in new[] { "AIMemoryAgent.MemoryCore", "AIMemoryAgent.Extraction" })
    {
        var project = XDocument.Load(Path.Combine(repositoryRoot, "src", projectName, projectName + ".csproj"));
        Check.False(project.Descendants("PackageReference").Any(),
            $"{projectName} introduced a local-model, GPU, or network package.");
    }
});
suite.Add("PhaseEGuiUsesOnlyProviderNeutralAccessContract", () =>
{
    var libraryRoot = Path.Combine(repositoryRoot, "src", "AIMemoryAgent.Library");
    var text = ReadSourceTree(libraryRoot);
    foreach (var forbidden in new[]
    {
        "Microsoft.Data.Sqlite", "SqliteConnection", "AIMemoryAgent.SearchIndex", "AIMemoryAgent.Gateway",
        "File.Read", "Directory.Enumerate", "CanonicalIntegrityVerifier", "RawSnapshotReader", "HttpClient"
    })
    {
        Check.False(text.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
            $"GUI contains forbidden direct data dependency: {forbidden}");
    }
    Check.Contains("IAIMemoryLibraryGateway", text);
    Check.Contains("SearchRequest", text);
});

suite.Add("PhaseEWinUiPresentationPreservesProviderNeutralBoundary", () =>
{
    var presentationRoot = Path.Combine(repositoryRoot, "src", "AIMemoryAgent.Presentation");
    var winUiRoot = Path.Combine(repositoryRoot, "src", "AIMemoryAgent.WinUI");
    var presentation = ReadSourceTree(presentationRoot);
    var winUi = ReadSourceTree(winUiRoot);
    foreach (var forbidden in new[]
    {
        "Microsoft.Data.Sqlite", "SqliteConnection", "AIMemoryAgent.SearchIndex",
        "AIMemoryAgent.Canonical", "AIMemoryAgent.RawArchive", "RawSnapshotReader", "HttpClient"
    })
    {
        Check.False(presentation.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
            $"WinUI Presentation contains forbidden direct data dependency: {forbidden}");
        Check.False(winUi.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
            $"WinUI shell contains forbidden direct data dependency: {forbidden}");
    }
    Check.Contains("IAIMemoryLibraryGateway", presentation);
    Check.False(winUi.Contains("AIMemoryAgent.Library", StringComparison.Ordinal));
    Check.False(winUi.Contains("AIMemoryAgent.Desktop", StringComparison.Ordinal));
});
suite.Add("PhaseESearchIndexIsDisposableAndProviderNeutral", () =>
{
    var indexRoot = Path.Combine(repositoryRoot, "src", "AIMemoryAgent.SearchIndex");
    var text = ReadSourceTree(indexRoot);
    foreach (var forbidden in new[] { "AIMemoryAgent.RawArchive", "OpenAiRaw", ".codex", "HttpClient", "MCP", "Embedding" })
    {
        Check.False(text.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
            $"Search index contains forbidden source/provider coupling: {forbidden}");
    }
    Check.Contains("Microsoft.Data.Sqlite", text);
    Check.Contains("fts5", text);
});
suite.Add("TransportAndSyncRemainLifecycleIndependent", () =>
{
    var transport = File.ReadAllText(Path.Combine(repositoryRoot, "src", "AIMemoryAgent.Transport", "AIMemoryAgent.Transport.csproj"));
    var sync = File.ReadAllText(Path.Combine(repositoryRoot, "src", "AIMemoryAgent.Sync", "AIMemoryAgent.Sync.csproj"));
    Check.Contains("AIMemoryAgent.Access", transport);
    Check.False(transport.Contains("AIMemoryAgent.Persistence", StringComparison.Ordinal));
    Check.Contains("AIMemoryAgent.Persistence", sync);
    Check.False(sync.Contains("AIMemoryAgent.Access", StringComparison.Ordinal));
});

suite.Add("PhaseBHasNoNetworkDependency", () =>
{
    foreach (var projectName in new[] { "AIMemoryAgent.RawArchive", "AIMemoryAgent.Collector.OpenAI.Local" })
    {
        var project = Path.Combine(repositoryRoot, "src", projectName, projectName + ".csproj");
        var xml = XDocument.Load(project);
        Check.False(xml.Descendants("PackageReference").Any(), $"{projectName} introduced a package/network dependency.");
    }
});

return suite.Run();

static string ReadSourceTree(string root) =>
    string.Join("\n", Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories).Select(File.ReadAllText));

static string FindRepositoryRoot(string start)
{
    var directory = new DirectoryInfo(start);
    while (directory is not null)
    {
        if (File.Exists(Path.Combine(directory.FullName, "AIMemoryAgent.sln"))) return directory.FullName;
        directory = directory.Parent;
    }

    throw new DirectoryNotFoundException("Repository root not found.");
}
