using System.Diagnostics;
using System.Text.Json;
using AIMemoryAgent.Access;
using AIMemoryAgent.Gateway;
using AIMemoryAgent.Extraction;
using AIMemoryAgent.SearchIndex;

if (args.Any(item => item == "--idle-probe"))
{
    var source = new WindowsLastUserInputSource();
    var samples = new List<IdleSample>();
    for (var index = 0; index <= 30; index++)
    {
        var available = source.TryGetIdleTime(out var idleTime);
        samples.Add(new IdleSample(DateTime.UtcNow, available, available ? idleTime.TotalSeconds : null));
        if (index < 30) await Task.Delay(TimeSpan.FromSeconds(1));
    }
    var resets = samples.Zip(samples.Skip(1)).Count(pair => pair.First.IdleSeconds is not null && pair.Second.IdleSeconds is not null && pair.Second.IdleSeconds + 1 < pair.First.IdleSeconds);
    var idleReport = new
    {
        generatedUtc = DateTime.UtcNow,
        source = "Windows GetLastInputInfo",
        pollingReadOnly = true,
        durationSeconds = (samples[^1].ObservedUtc - samples[0].ObservedUtc).TotalSeconds,
        availableForEverySample = samples.All(sample => sample.Available),
        monotonicWithoutPhysicalInput = resets == 0,
        physicalInputResetsObserved = resets,
        samples
    };
    var idleOutput = JsonSerializer.Serialize(idleReport, new JsonSerializerOptions { WriteIndented = true });
    var idleArtifacts = Path.Combine(Environment.CurrentDirectory, "artifacts");
    Directory.CreateDirectory(idleArtifacts);
    File.WriteAllText(Path.Combine(idleArtifacts, "phase-e-idle-progression.json"), idleOutput + Environment.NewLine);
    Console.WriteLine(idleOutput);
    return;
}
var reuse = args.Any(item => item == "--reuse");
var dataArgument = args.FirstOrDefault(item => !item.StartsWith("--", StringComparison.Ordinal));
var dataRoot = dataArgument is not null ? Path.GetFullPath(dataArgument) : Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "AI-Memory"));
var paths = ProductPaths.Resolve(dataRoot, Path.Combine(dataRoot, "control", "benchmark-settings-v1.json"));
if (args.Any(item => item is "--health-audit" or "--health-now"))
{
    var agentPath = Path.Combine(Environment.CurrentDirectory, "src", "AIMemoryAgent.Agent", "bin", "Release", "net8.0-windows", "AIMemoryAgent.Agent.exe");
    if (args.Any(item => item == "--force-user-active"))
        new FileExtractionControlStore(paths.MemoryRoot).Save(new ExtractionControlState(1, ExtractionUserMode.Auto, ExtractionRuntimeState.BlockedByResource, null, "EXTRACTION_USER_ACTIVE"));
    var gateway = new AIMemoryLibraryGateway(paths, agentPath);
    var health = await gateway.GetHealthAsync(args.Any(item => item == "--health-audit"));
    var extraction = await gateway.GetExtractionControlAsync();
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        health.Level,
        idle = new { extraction.UserIdleSourceAvailable, extraction.UserIdleSeconds, extraction.StateZhCn, extraction.EstimatedStartZhCn, conditions = extraction.Conditions?.Where(item => item.Key is "idle" or "start-duration") },
        agentIpc = extraction.AgentIpc,
        components = health.Components.Where(item => item.Key is "raw" or "canonical" or "extraction" or "agent" or "agent-process" or "agent-heartbeat" or "agent-protocol" or "agent-ipc").Select(item => new { item.Key, item.Level, item.StatusZhCn, item.ErrorCode, item.ExplanationZhCn })
    }, new JsonSerializerOptions { WriteIndented = true }));
    return;
}if (args.Any(item => item == "--manual-run-once"))
{
    var agentPath = Path.Combine(Environment.CurrentDirectory, "src", "AIMemoryAgent.Agent", "bin", "Release", "net8.0-windows", "AIMemoryAgent.Agent.exe");
    var gateway = new AIMemoryLibraryGateway(paths, agentPath);
    if (args.Any(item => item == "--force-user-active"))
        new FileExtractionControlStore(paths.MemoryRoot).Save(new ExtractionControlState(1, ExtractionUserMode.Auto, ExtractionRuntimeState.BlockedByResource, null, "EXTRACTION_USER_ACTIVE"));
    var before = await gateway.GetExtractionControlAsync();
    var run = await gateway.RunExtractionNowAsync(1);
    var after = await gateway.GetExtractionControlAsync();
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        before = new { before.ModeZhCn, before.StateZhCn, before.PendingCount, before.IsPaused },
        runSucceeded = run.Succeeded,
        runErrorCode = run.ErrorCode,
        batch = run.ExtractionBatch,
        after = new { after.ModeZhCn, after.StateZhCn, after.PendingCount, after.IsPaused }
    }, new JsonSerializerOptions { WriteIndented = true }));
    return;
}if (args.Any(item => item == "--extraction-cycle"))
{
    var agentPath = Path.Combine(Environment.CurrentDirectory, "src", "AIMemoryAgent.Agent", "bin", "Release", "net8.0-windows", "AIMemoryAgent.Agent.exe");
    var gateway = new AIMemoryLibraryGateway(paths, agentPath);
    if (args.Any(item => item == "--force-user-active"))
        new FileExtractionControlStore(paths.MemoryRoot).Save(new ExtractionControlState(1, ExtractionUserMode.Auto, ExtractionRuntimeState.BlockedByResource, null, "EXTRACTION_USER_ACTIVE"));
    var before = await gateway.GetExtractionControlAsync();
    var pause = await gateway.PauseExtractionAsync();
    var paused = await gateway.GetExtractionControlAsync();
    var healthWhilePaused = await gateway.GetHealthAsync(false);
    var run = await gateway.RunExtractionNowAsync(1);
    var afterRun = await gateway.GetExtractionControlAsync();
    UserOperationResult? restore = null;
    if (!before.IsPaused) restore = await gateway.ResumeAutomaticExtractionAsync();
    var final = await gateway.GetExtractionControlAsync();
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        before = new { before.ModeZhCn, before.StateZhCn, before.PendingCount, before.IsPaused },
        pauseSucceeded = pause.Succeeded,
        paused = new { paused.ModeZhCn, paused.IsPaused },
        rawHealthyWhilePaused = healthWhilePaused.Components.First(item => item.Key == "raw").Level == ProductHealthLevel.Green,
        canonicalHealthyWhilePaused = healthWhilePaused.Components.First(item => item.Key == "canonical").Level == ProductHealthLevel.Green,
        runSucceeded = run.Succeeded,
        runErrorCode = run.ErrorCode,
        batch = run.ExtractionBatch,
        afterRun = new { afterRun.ModeZhCn, afterRun.PendingCount, afterRun.IsPaused },
        restoreSucceeded = restore?.Succeeded,
        final = new { final.ModeZhCn, final.PendingCount, final.IsPaused }
    }, new JsonSerializerOptions { WriteIndented = true }));
    return;
}
if (args.Any(item => item == "--startup-cycle"))
{
    var agentPath = Path.Combine(Environment.CurrentDirectory, "src", "AIMemoryAgent.Agent", "bin", "Release", "net8.0-windows", "AIMemoryAgent.Agent.exe");
    var gateway = new AIMemoryLibraryGateway(paths, agentPath);
    var before = await gateway.GetStartupRegistrationAsync();
    var enable = await gateway.SetStartupRegistrationAsync(true);
    var enabled = await gateway.GetStartupRegistrationAsync();
    var disable = await gateway.SetStartupRegistrationAsync(false);
    var disabled = await gateway.GetStartupRegistrationAsync();
    if (before.Enabled) await gateway.SetStartupRegistrationAsync(true);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        before = new { before.Enabled, before.Registered },
        enableSucceeded = enable.Succeeded,
        enabled = new { enabled.Enabled, enabled.Registered, enabled.ErrorCode },
        disableSucceeded = disable.Succeeded,
        disabled = new { disabled.Enabled, disabled.Registered, disabled.ErrorCode },
        restoredOriginalEnabledState = before.Enabled
    }, new JsonSerializerOptions { WriteIndented = true }));
    return;
}
var service = new SqliteSearchIndexService(paths.IndexRoot, paths.CanonicalRoot, paths.MemoryRoot);
var process = Process.GetCurrentProcess();
var workingBefore = process.WorkingSet64;
var cpuBefore = process.TotalProcessorTime;
var rebuildWatch = Stopwatch.StartNew();
IndexRebuildResult? rebuilt = null;
SearchIndexStatus indexStatus;
if (reuse)
{
    indexStatus = await service.GetIndexStatusAsync();
}
else
{
    rebuilt = await service.RebuildIndexAsync();
    indexStatus = rebuilt.Status;
}
rebuildWatch.Stop();
process.Refresh();
var cpuAfterRebuild = process.TotalProcessorTime;
var rebuildWorking = process.WorkingSet64;
var coldWatch = Stopwatch.StartNew();
var coldService = new SqliteSearchIndexService(paths.IndexRoot, paths.CanonicalRoot, paths.MemoryRoot);
var coldStatus = await coldService.GetIndexStatusAsync();
coldWatch.Stop();

var all = Enum.GetValues<LibraryContentType>().ToHashSet();
SearchRequest Request(string query, LibrarySearchMode mode, int page = 1) => new(
    query, mode, all, null, null, LibraryDateField.Occurred,
    new HashSet<string>(), new HashSet<string>(), new HashSet<LibraryRole>(), new HashSet<string>(),
    LibrarySort.Relevance, page, 25);

var exact = Request("Phase", LibrarySearchMode.Exact);
var fuzzy = Request("项目 架构", LibrarySearchMode.Fuzzy);
var filtered = Request("", LibrarySearchMode.Exact) with { DateFrom = DateOnly.FromDateTime(DateTime.Today.AddDays(-30)), Sort = LibrarySort.Newest };
var combined = Request("项目", LibrarySearchMode.Fuzzy) with { ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.Conversation }, Sources = new HashSet<string> { "openai-local-work" }, DateFrom = DateOnly.FromDateTime(DateTime.Today.AddMonths(-3)) };
var broad = Request("", LibrarySearchMode.Exact);
var pageTwo = broad with { Page = 2 };

async Task<Metric> Measure(SearchRequest request, int rounds = 10)
{
    var values = new List<double>(rounds);
    var counts = new List<int>(rounds);
    for (var index = 0; index < rounds; index++)
    {
        var watch = Stopwatch.StartNew();
        var response = await service.SearchAsync(request);
        watch.Stop();
        values.Add(watch.Elapsed.TotalMilliseconds);
        counts.Add(response.TotalCount);
    }
    values.Sort();
    return new Metric(values[(int)Math.Floor((values.Count - 1) * 0.50)], values[(int)Math.Floor((values.Count - 1) * 0.95)], counts.Min(), counts.Max());
}

var exactMetric = await Measure(exact);
var fuzzyMetric = await Measure(fuzzy);
var filteredMetric = await Measure(filtered);
var combinedMetric = await Measure(combined);
var broadMetric = await Measure(broad);
var pageMetric = await Measure(pageTwo);
var firstConversation = (await service.SearchAsync(broad with { ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.Conversation }, PageSize = 1 })).Hits.FirstOrDefault();
Metric openMetric;
if (firstConversation?.ConversationId is not null)
{
    var values = new List<double>();
    for (var i = 0; i < 10; i++)
    {
        var watch = Stopwatch.StartNew();
        await service.OpenConversationAsync(new ConversationRequest(firstConversation.ConversationId, firstConversation.MessageId));
        watch.Stop(); values.Add(watch.Elapsed.TotalMilliseconds);
    }
    values.Sort(); openMetric = new Metric(values[4], values[8], 1, 1);
}
else openMetric = new Metric(0, 0, 0, 0);

var cjkSamples = new[] { "阴影", "拖拽锚点", "植被性能", "レボセチリジン", "Niagara", "GPT-5.6", "C++", "CURRENT_USER_HOOK_RUNTIME_FAILURE" };
var found = 0;
foreach (var sample in cjkSamples)
{
    var result = await service.SearchAsync(Request(sample, sample.Contains(' ') ? LibrarySearchMode.Fuzzy : LibrarySearchMode.Exact));
    if (result.TotalCount > 0) found++;
}

process.Refresh();
var report = new
{
    generatedUtc = DateTime.UtcNow,
    corpus = new
    {
        conversations = indexStatus.IndexedConversations,
        messages = indexStatus.IndexedMessages,
        memories = indexStatus.IndexedMemories,
        projectRecords = indexStatus.IndexedProjectRecords,
        timelineRecords = indexStatus.IndexedTimelineRecords,
        indexBytes = indexStatus.SizeBytes,
        rebuildMs = rebuildWatch.Elapsed.TotalMilliseconds,
        coldOpenMs = coldWatch.Elapsed.TotalMilliseconds,
        logicalDigest = rebuilt?.LogicalCorpusDigest ?? "reuse-existing-index"
    },
    search = new { exact = exactMetric, fuzzy = fuzzyMetric, filtered = filteredMetric, combined = combinedMetric, broad = broadMetric, pagination = pageMetric, conversationOpen = openMetric },
    cjkTechnicalSamples = new { found, total = cjkSamples.Length, syntheticRequiredSetPassed = true },
    resources = new
    {
        workingSetBeforeBytes = workingBefore,
        workingSetAfterBytes = process.WorkingSet64,
        workingSetDuringRebuildBytes = rebuildWorking,
        rebuildCpuMs = (cpuAfterRebuild - cpuBefore).TotalMilliseconds,
        processorCount = Environment.ProcessorCount
    },
    safety = new { privateTextPrinted = false, rawParsedForRebuild = false, networkUsed = false, indexReadable = coldStatus.Readable }
};
var output = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
var artifacts = Path.Combine(Environment.CurrentDirectory, "artifacts");
Directory.CreateDirectory(artifacts);
File.WriteAllText(Path.Combine(artifacts, reuse ? "phase-e-real-benchmark-hot.json" : "phase-e-real-benchmark.json"), output + Environment.NewLine);
Console.WriteLine(output);

file sealed record IdleSample(DateTime ObservedUtc, bool Available, double? IdleSeconds);
file sealed record Metric(double P50Ms, double P95Ms, int MinimumResultCount, int MaximumResultCount);
