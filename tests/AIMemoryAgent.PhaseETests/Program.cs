using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIMemoryAgent.Access;
using AIMemoryAgent.Canonical;
using AIMemoryAgent.Extraction;
using AIMemoryAgent.Gateway;
using AIMemoryAgent.MemoryCore;
using AIMemoryAgent.SearchIndex;
using AIMemoryAgent.Testing;
using AIMemoryAgent.WinUI;

var suite = new TestSuite("PhaseE");

suite.Add("E00a_EmptyFirstOpenIndexRecoveryUsesOnlyDisposableProjection", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var gateway = fixture.Gateway(null);
    var before = TreeDigest(fixture.TruthRoot);
    Check.False(gateway.GetIndexStatusAsync().AsTask().GetAwaiter().GetResult().Exists);
    try { gateway.SearchAsync(Request("", LibrarySearchMode.Exact)).AsTask().GetAwaiter().GetResult(); throw new InvalidOperationException("Missing index unexpectedly queried"); }
    catch (SearchIndexException exception) { Check.Equal("INDEX_MISSING", exception.Code); }
    var rebuilt = gateway.RebuildIndexAsync().AsTask().GetAwaiter().GetResult();
    Check.True(rebuilt.Status.Readable); Check.False(rebuilt.Status.NeedsRebuild);
    Check.Equal(0, gateway.SearchAsync(Request("", LibrarySearchMode.Exact)).AsTask().GetAwaiter().GetResult().TotalCount);
    Check.Equal(before, TreeDigest(fixture.TruthRoot));
});

suite.Add("E00b_ExplicitIndexRecoveryHandlesCorruptionBusyAndCancellation", () =>
{
    using var fixture = SearchFixture.Create(rebuildIndex: false);
    var rawRoot = Path.Combine(fixture.TruthRoot, "raw");
    Directory.CreateDirectory(rawRoot);
    File.WriteAllText(Path.Combine(rawRoot, "synthetic-evidence.txt"), "Synthetic raw evidence: index repair must leave this untouched.");
    var gateway = fixture.Gateway(null);
    var before = TreeDigest(fixture.TruthRoot);
    Check.False(fixture.Status().Exists);
    var first = gateway.RebuildIndexAsync().AsTask().GetAwaiter().GetResult();
    Check.Equal(7, first.Status.IndexedMessages); Check.Equal(2, first.Status.IndexedMemories);
    File.WriteAllBytes(fixture.IndexPath, new byte[128]);
    Check.Equal("INDEX_INTEGRITY_FAILED", fixture.Status().ErrorCode!);
    var recovered = gateway.RebuildIndexAsync().AsTask().GetAwaiter().GetResult();
    Check.Equal(first.LogicalCorpusDigest, recovered.LogicalCorpusDigest);
    Check.Equal(1, gateway.SearchAsync(Request("自动切换阴影开关和LOD", LibrarySearchMode.Exact)).AsTask().GetAwaiter().GetResult().TotalCount);
    var indexHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture.IndexPath)));
    using (var writer = new FileStream(Path.Combine(fixture.IndexRoot, "index-writer-v1.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
    {
        try { gateway.RebuildIndexAsync().AsTask().GetAwaiter().GetResult(); throw new InvalidOperationException("Writer lock bypassed"); }
        catch (SearchIndexException exception) { Check.Equal("INDEX_BUSY", exception.Code); }
    }
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    try { gateway.RebuildIndexAsync(cancelled.Token).AsTask().GetAwaiter().GetResult(); throw new InvalidOperationException("Cancellation ignored"); }
    catch (OperationCanceledException) { }
    Check.Equal(indexHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture.IndexPath))));
    Check.Equal(before, TreeDigest(fixture.TruthRoot));
    Check.Equal(0, Directory.GetFiles(fixture.IndexRoot, "*.rebuild*").Length);
});

// This bounded route never reaches the process/IPC tests registered below.
if (args is ["--index-recovery-only"]) return suite.Run();

suite.Add("MaintenanceSkipsBothScansUntilCanonicalChanges", () =>
{
    using var fixture = SearchFixture.Create(rebuildIndex: false);
    var gateway = fixture.Gateway();
    var first = gateway.RunMaintenanceCycleAsync(false, false).GetAwaiter().GetResult();
    Check.True(first.Succeeded);
    Check.Equal(7, first.Queued);
    Check.Equal(7, fixture.Status().IndexedMessages);

    var message = Directory.EnumerateFiles(fixture.CanonicalRoot, "000001_user.md", SearchOption.AllDirectories).First();
    var original = File.ReadAllBytes(message);
    File.AppendAllText(message, "synthetic corruption");
    var idle = gateway.RunMaintenanceCycleAsync(false, false).GetAwaiter().GetResult();
    Check.True(idle.Succeeded);
    Check.Equal(0, idle.Queued);
    try
    {
        gateway.RebuildIndexAsync().AsTask().GetAwaiter().GetResult();
        throw new InvalidOperationException("Explicit rebuild skipped Canonical integrity verification.");
    }
    catch (SearchIndexException error) { Check.Equal("INDEX_CANONICAL_INTEGRITY_FAILED", error.Code); }
    File.WriteAllBytes(message, original);

    fixture.AppendConversation("change-marker", 2);
    var changed = gateway.RunMaintenanceCycleAsync(false, false).GetAwaiter().GetResult();
    Check.True(changed.Succeeded);
    Check.Equal(2, changed.Queued);
    Check.Equal(9, fixture.Status().IndexedMessages);
});

suite.Add("MemoryCommitTriggersMaintenanceIndexRefresh", () =>
{
    using var fixture = SearchFixture.Create(rebuildIndex: false);
    var gateway = fixture.Gateway();
    Check.True(gateway.RunMaintenanceCycleAsync(false, false).GetAwaiter().GetResult().Succeeded);
    var evidence = new MemorySourceReference("conv-work", "msg-vegetation", "sha256:source-msg-vegetation",
        ["rawref:test:work:g1:0-99"]);
    var candidate = new MemoryCandidate(MemoryKind.Fact, "合成记忆变化标记", "WhaleWorkCompanion", 0.95, 8, false,
        new DateTime(2026, 8, 26, 0, 0, 0, DateTimeKind.Utc), [evidence]);
    fixture.SeedIndexFixtureMemories([candidate]);
    var changed = gateway.RunMaintenanceCycleAsync(false, false).GetAwaiter().GetResult();
    Check.True(changed.Succeeded);
    Check.Equal(0, changed.Queued);
    Check.Equal(3, fixture.Status().IndexedMemories);
});

suite.Add("MaintenanceCollectionBuildsOnlyAfterRawAdvances", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    using var source = new TemporaryDirectory();
    var sessions = Path.Combine(source.Path, "sessions", "2026", "08", "26");
    Directory.CreateDirectory(sessions);
    var rollout = Path.Combine(sessions, "rollout-synthetic.jsonl");
    const string session = """{"type":"session_meta","payload":{"id":"maintenance-synthetic"}}""";
    const string message = """{"type":"response_item","timestamp":"2026-08-26T00:00:00Z","payload":{"type":"message","role":"user","id":"first","content":[{"type":"input_text","text":"synthetic gateway message"}]}}""";
    File.WriteAllText(rollout, session + "\n" + message + "\n");
    var gateway = fixture.Gateway(null, explicitCodexHome: source.Path);
    var first = gateway.RunMaintenanceCycleAsync(true, false).GetAwaiter().GetResult();
    Check.True(first.Succeeded);
    Check.Equal(1, fixture.Status().IndexedMessages);
    var raw = Directory.EnumerateFiles(gateway.Paths.RawRoot, "*.raw", SearchOption.AllDirectories).Single();
    File.SetAttributes(raw, FileAttributes.Normal);
    File.AppendAllText(raw, "synthetic damage");
    var idle = gateway.RunMaintenanceCycleAsync(true, false).GetAwaiter().GetResult();
    Check.True(idle.Succeeded, idle.ErrorCode ?? "Unchanged Raw was rebuilt.");
    Check.Equal(0, idle.Queued);
});

suite.Add("CanonicalRuleUpgradeReplaysRawAndExcludesApprovalConversationEverywhere", () =>
{
    const string reviewId = "openai-local:approval-internal";
    const string oldBody = "合成旧版审批独有标记";
    const string metadataBody = "合成元数据审批会话";
    const string prefix = "The following is the Codex agent history whose request action you are assessing.";
    using var fixture = SearchFixture.CreateEmpty();
    using var source = new TemporaryDirectory();
    fixture.AppendConversation(reviewId, 1, prefix + "\n" + oldBody, "openai-local-work");
    fixture.AppendConversation("openai-local:approval-metadata", 1, metadataBody, "openai-local-work");
    fixture.Rebuild();
    Check.Equal(1, fixture.Search(Request(oldBody, LibrarySearchMode.Exact)).TotalCount);
    Check.Equal(1, fixture.Search(Request(metadataBody, LibrarySearchMode.Exact)).TotalCount);

    var rawRoot = Path.Combine(fixture.TruthRoot, "raw");
    var collector = new AIMemoryAgent.Collector.OpenAI.Local.OpenAiRawCollector(rawRoot);
    void Archive(string thread, string user, string assistant, string subagent = "guardian-helper")
    {
        var path = Path.Combine(source.Path, "rollout-" + thread + ".jsonl");
        var session = JsonSerializer.Serialize(new
        {
            type = "session_meta", payload = new { id = thread, source = new { subagent = new { other = subagent } } }
        });
        string Message(string role, string type, string text) => JsonSerializer.Serialize(new
        {
            timestamp = "2026-08-26T00:00:00Z", type = "response_item",
            payload = new { type = "message", role, content = new[] { new { type, text } } }
        });
        File.WriteAllLines(path, [session, Message("user", "input_text", user), Message("assistant", "output_text", assistant)]);
        collector.ReconcileFile(path);
        File.Delete(path);
    }
    Archive("approval-internal", prefix + "\n" + oldBody, "合成审批助手回复不应进入索引。");
    Archive("approval-metadata", metadataBody, "合成元数据审批回复", "gUaRdIaN");
    Archive("ordinary-projection", "普通合成纸灯对话明确要求将备用纸灯的纸罩更换成蓝色半透纸。", "普通回复。");

    var rawBefore = TreeDigest(rawRoot);
    var gateway = fixture.Gateway(null, explicitCodexHome: Path.Combine(source.Path, "unavailable"));
    var version = Path.Combine(fixture.ControlRoot, "openai-canonical-rule-version-v1.json");
    File.WriteAllText(version, "3\n");
    using var fake = new ModelFakeServer(_ => new(200, ModelFakeServer.CloudReply("""{"new":[],"old":[]}""")));
    SetSyntheticModel(gateway, fake, new ModelExtractionOptions(Enabled: true));
    try
    {
        gateway.EstimateModelExtractionAsync().GetAwaiter().GetResult();
        throw new InvalidOperationException("Old Canonical was included in the estimate.");
    }
    catch (ProductGatewayException exception) { Check.Equal("CANONICAL_RULE_UPGRADE_PENDING", exception.Code); }
    Check.Equal("CANONICAL_RULE_UPGRADE_PENDING", gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult().ErrorCode!);
    Check.Equal(0, fake.Requests.Length);

    var steps = new List<LibraryOperationProgress>();
    gateway.OperationProgressReported += steps.Add;
    var upgraded = gateway.RunMaintenanceCycleAsync(false, false).GetAwaiter().GetResult();
    Check.True(upgraded.Succeeded, upgraded.ErrorCode ?? "");
    Check.False(gateway.OpenAiCanonicalUpgradePending);
    Check.Equal("4", File.ReadAllText(version).Trim());
    Check.True(steps.Any(step => step.Key == "canonical-openai-local"
        && step.Processed == 3 && step.IsRunning && step.StepZhCn.Contains("个对话", StringComparison.Ordinal)));
    Check.True(steps.Any(step => step.Key == "index-maintenance" && !step.IsRunning && step.OutcomeZhCn == "搜索索引已更新。"));
    Check.Equal(0, gateway.SearchAsync(Request(oldBody, LibrarySearchMode.Exact)).GetAwaiter().GetResult().TotalCount);
    Check.Equal(0, gateway.SearchAsync(Request("合成审批助手回复", LibrarySearchMode.Exact)).GetAwaiter().GetResult().TotalCount);
    Check.Equal(0, gateway.SearchAsync(Request(metadataBody, LibrarySearchMode.Exact)).GetAwaiter().GetResult().TotalCount);
    Check.Equal(0, gateway.SearchAsync(Request("合成元数据审批回复", LibrarySearchMode.Exact)).GetAwaiter().GetResult().TotalCount);
    Check.Equal(1, gateway.SearchAsync(Request("普通合成纸灯对话", LibrarySearchMode.Exact)).GetAwaiter().GetResult().TotalCount);
    var canonical = new CanonicalExtractionSource(fixture.CanonicalRoot, new FilePendingExtractionQueue(fixture.MemoryRoot));
    Check.Equal("openai-local:ordinary-projection", canonical.ListModelConversations().Single().Id);
    try
    {
        canonical.ReadModelConversation(reviewId);
        throw new InvalidOperationException("Read an internal approval conversation.");
    }
    catch (ExtractionSourceException exception) { Check.Equal("EXTRACTION_INTERNAL_CONVERSATION", exception.Code); }
    var estimate = gateway.EstimateModelExtractionAsync().GetAwaiter().GetResult();
    Check.Equal(1, estimate.Conversations);
    Check.Equal(1, estimate.Segments);
    Check.True(gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult().Succeeded);
    var sent = ModelUserInput(fake.Requests.Single());
    Check.Contains("普通合成纸灯对话", sent);
    Check.False(sent.Contains(oldBody, StringComparison.Ordinal));
    Check.True(rawBefore.SequenceEqual(TreeDigest(rawRoot)));
    steps.Clear();
    Check.True(gateway.RunMaintenanceCycleAsync(false, false).GetAwaiter().GetResult().Succeeded);
    Check.False(steps.Any(step => step.Key == "canonical-openai-local"));
});









suite.Add("BackgroundMaintenanceCadenceAndCancellation", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var gateway = fixture.Gateway();
    var clock = new MaintenanceClock();
    var cycles = new List<(bool Collect, bool Extract)>();
    var daily = 0;
    var completedCycles = new List<int>();
    var worker = new BackgroundMaintenance((collect, extract, _) =>
    {
        cycles.Add((collect, extract));
        return Task.FromResult(new MaintenanceCycleResult(true, 0, 0, 0, null));
    }, gateway.GetSettingsAsync, token =>
    {
        daily++;
        return gateway.GetHealthAsync(false, token);
    }, clock);
    worker.CycleCompleted += () => completedCycles.Add(cycles.Count);
    void Tick(int seconds)
    {
        clock.Elapsed = TimeSpan.FromSeconds(seconds);
        worker.TickAsync(CancellationToken.None).GetAwaiter().GetResult();
    }
    Tick(29);
    Check.Equal(0, cycles.Count);
    Tick(30);
    Tick(44);
    Tick(45);
    Tick(60);
    Tick(359);
    Tick(360);
    Tick(600);
    Tick(601);
    Check.True(cycles.SequenceEqual(new[] { (false, true), (false, true), (true, true), (false, true), (true, false), (false, true) }));
    Check.Equal(1, daily);
    using var stop = new CancellationTokenSource();
    var running = worker.RunAsync(stop.Token);
    stop.Cancel();
    running.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
    Check.Equal(6, cycles.Count);
    Check.True(completedCycles.SequenceEqual([1, 2, 3, 4, 5, 6]));
});

suite.Add("E01_IndexRebuildCreatesDisposableCorpus", () =>
{
    using var fixture = SearchFixture.Create();
    var result = fixture.Rebuild();
    Check.True(result.Status.Readable);
    Check.Equal(5, result.Status.IndexedConversations);
    Check.Equal(7, result.Status.IndexedMessages);
    Check.Equal(2, result.Status.IndexedMemories);
});

suite.Add("E02_ExactChinesePhrase", () =>
{
    using var fixture = SearchFixture.Create();
    var result = fixture.Search(Request("自动切换阴影开关和LOD", LibrarySearchMode.Exact));
    Check.Equal(1, result.TotalCount);
});

suite.Add("E03_FuzzyChineseTerms", () =>
{
    using var fixture = SearchFixture.Create();
    var result = fixture.Search(Request("植被 阴影 LOD", LibrarySearchMode.Fuzzy));
    Check.Equal(1, result.TotalCount);
});

suite.Add("E04_JapaneseSearch", () =>
{
    using var fixture = SearchFixture.Create();
    var result = fixture.Search(Request("レボセチリジン", LibrarySearchMode.Fuzzy) with { ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.Conversation } });
    Check.Equal(1, result.TotalCount);
});

suite.Add("E05_EnglishSearch", () =>
{
    using var fixture = SearchFixture.Create();
    Check.True(fixture.Search(Request("Niagara", LibrarySearchMode.Fuzzy)).TotalCount > 0);
});

suite.Add("E06_MixedCjkEnglishSearch", () =>
{
    using var fixture = SearchFixture.Create();
    Check.Equal(1, fixture.Search(Request("拖拽 Niagara", LibrarySearchMode.Fuzzy)).TotalCount);
});

suite.Add("E07_CodeIdentifierSearch", () =>
{
    using var fixture = SearchFixture.Create();
    Check.Equal(1, fixture.Search(Request("CURRENT_USER_HOOK_RUNTIME_FAILURE", LibrarySearchMode.Fuzzy)).TotalCount);
});

suite.Add("E08_PunctuationSearch", () =>
{
    using var fixture = SearchFixture.Create();
    Check.Equal(1, fixture.Search(Request("C++", LibrarySearchMode.Exact)).TotalCount);
    Check.Equal(1, fixture.Search(Request("GPT-5.6", LibrarySearchMode.Exact)).TotalCount);
});

suite.Add("E09_ExactDateFilter", () =>
{
    using var fixture = SearchFixture.Create();
    var request = Request("植被", LibrarySearchMode.Exact) with
    {
        DateFrom = new DateOnly(2026, 8, 10),
        DateTo = new DateOnly(2026, 8, 10)
    };
    Check.Equal(1, fixture.Search(request).TotalCount);
});

suite.Add("E10_OpenEndedDateRange", () =>
{
    using var fixture = SearchFixture.Create();
    var after = fixture.Search(Request("", LibrarySearchMode.Exact) with { DateFrom = new DateOnly(2026, 8, 20) });
    var before = fixture.Search(Request("", LibrarySearchMode.Exact) with { DateTo = new DateOnly(2026, 8, 5) });
    Check.True(after.TotalCount > 0);
    Check.True(before.TotalCount > 0);
});

suite.Add("E11_DatePresets", () =>
{
    var today = new DateOnly(2026, 8, 25);
    Check.Equal((today, today), LibraryDatePresets.Resolve(LibraryDatePreset.Today, today));
    Check.Equal((new DateOnly(2026, 8, 19), today), LibraryDatePresets.Resolve(LibraryDatePreset.Last7Days, today));
    Check.Equal((new DateOnly(2026, 7, 1), new DateOnly(2026, 7, 31)),
        LibraryDatePresets.Resolve(LibraryDatePreset.LastMonth, today));
});

suite.Add("E12_SourceFilter", () =>
{
    using var fixture = SearchFixture.Create();
    var result = fixture.Search(Request("", LibrarySearchMode.Exact) with
    {
        Sources = new HashSet<string> { "Work" },
        ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.Conversation }
    });
    Check.True(result.Hits.All(hit => hit.Source == "openai-local-work"));
});

suite.Add("E13_ProjectFilter", () =>
{
    using var fixture = SearchFixture.Create();
    var result = fixture.Search(Request("", LibrarySearchMode.Exact) with
    {
        Projects = new HashSet<string> { "WhaleWorkCompanion" }
    });
    Check.True(result.TotalCount > 0);
    Check.True(result.Hits.All(hit => hit.Project == "WhaleWorkCompanion"));
});

suite.Add("E14_RoleFilter", () =>
{
    using var fixture = SearchFixture.Create();
    var result = fixture.Search(Request("", LibrarySearchMode.Exact) with
    {
        ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.Conversation },
        Roles = new HashSet<LibraryRole> { LibraryRole.User }
    });
    Check.True(result.Hits.All(hit => hit.Role == LibraryRole.User));
});

suite.Add("E15_ContentTypeFilter", () =>
{
    using var fixture = SearchFixture.Create();
    var conversations = fixture.Search(Request("", LibrarySearchMode.Exact) with
    {
        ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.Conversation }
    });
    var memories = fixture.Search(Request("", LibrarySearchMode.Exact) with
    {
        ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.LongTermMemory }
    });
    Check.True(conversations.TotalCount > 0);
    Check.Equal(2, memories.TotalCount);
});

suite.Add("E16_CombinedFiltersCompose", () =>
{
    using var fixture = SearchFixture.Create();
    var result = fixture.Search(Request("植被 阴影 LOD", LibrarySearchMode.Fuzzy) with
    {
        DateFrom = new DateOnly(2026, 8, 1),
        DateTo = new DateOnly(2026, 8, 31),
        Sources = new HashSet<string> { "Work" },
        Projects = new HashSet<string> { "WhaleWorkCompanion" },
        ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.Conversation },
        Roles = new HashSet<LibraryRole> { LibraryRole.User }
    });
    Check.Equal(1, result.TotalCount);
});

suite.Add("E17_RelevanceAndStableSort", () =>
{
    using var fixture = SearchFixture.Create();
    var first = fixture.Search(Request("重复文本", LibrarySearchMode.Exact));
    var second = fixture.Search(Request("重复文本", LibrarySearchMode.Exact));
    Check.Equal(string.Join("|", first.Hits.Select(hit => hit.DocumentId)),
        string.Join("|", second.Hits.Select(hit => hit.DocumentId)));
});

suite.Add("E18_NewestAndOldestSort", () =>
{
    using var fixture = SearchFixture.Create();
    var newest = fixture.Search(Request("重复文本", LibrarySearchMode.Exact) with { Sort = LibrarySort.Newest });
    var oldest = fixture.Search(Request("重复文本", LibrarySearchMode.Exact) with { Sort = LibrarySort.Oldest });
    Check.True(newest.Hits.First().OccurredUtc > oldest.Hits.First().OccurredUtc);
});

suite.Add("E19_FacetCountsReflectCurrentResults", () =>
{
    using var fixture = SearchFixture.Create();
    var result = fixture.Search(Request("", LibrarySearchMode.Exact) with
    {
        ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.Conversation }
    });
    Check.True(result.Facets.Sources.Sum(item => item.Count) == result.TotalCount);
    Check.True(result.Facets.Projects.Any(item => item.Key == "WhaleWorkCompanion"));
    Check.True(result.Facets.Months.Any(item => item.Key == "2026-08"));
});

suite.Add("E20_Pagination", () =>
{
    using var fixture = SearchFixture.Create();
    var first = fixture.Search(Request("", LibrarySearchMode.Exact) with { PageSize = 2, Page = 1 });
    var second = fixture.Search(Request("", LibrarySearchMode.Exact) with { PageSize = 2, Page = 2 });
    Check.Equal(2, first.Hits.Count);
    Check.Equal(2, second.Hits.Count);
    Check.False(first.Hits.Select(hit => hit.DocumentId).Intersect(second.Hits.Select(hit => hit.DocumentId)).Any());
});

suite.Add("E21_NoResultState", () =>
{
    using var fixture = SearchFixture.Create();
    var result = fixture.Search(Request("绝对不存在的内容-9F3E", LibrarySearchMode.Exact));
    Check.Equal(0, result.TotalCount);
    Check.Equal(0, result.Hits.Count);
});

suite.Add("E22_QuotesAndSpecialSyntaxAreData", () =>
{
    using var fixture = SearchFixture.Create();
    Check.Equal(0, fixture.Search(Request("\" OR * NOT (", LibrarySearchMode.Fuzzy)).TotalCount);
});

suite.Add("E23_SqlLookingContentCannotExecute", () =>
{
    using var fixture = SearchFixture.Create();
    var result = fixture.Search(Request("' OR 1=1; DROP TABLE documents; --", LibrarySearchMode.Exact));
    Check.Equal(0, result.TotalCount);
    Check.True(fixture.Status().Readable);
});

suite.Add("E24_LargeMessageBody", () =>
{
    using var fixture = SearchFixture.Create(includeLarge: true);
    Check.Equal(1, fixture.Search(Request("大消息末尾标记", LibrarySearchMode.Exact)).TotalCount);
});

suite.Add("E25_DuplicateTextDistinctMessages", () =>
{
    using var fixture = SearchFixture.Create();
    Check.Equal(2, fixture.Search(Request("重复文本", LibrarySearchMode.Exact)).TotalCount);
});

suite.Add("E26_SameTextDifferentDates", () =>
{
    using var fixture = SearchFixture.Create();
    var august = fixture.Search(Request("重复文本", LibrarySearchMode.Exact) with
    {
        DateFrom = new DateOnly(2026, 8, 1),
        DateTo = new DateOnly(2026, 8, 31)
    });
    Check.Equal(1, august.TotalCount);
});

suite.Add("E27_SameTitleDifferentProjects", () =>
{
    using var fixture = SearchFixture.Create();
    var a = fixture.Search(Request("相同标题", LibrarySearchMode.Exact) with
    {
        Projects = new HashSet<string> { "ProjectA" }
    });
    var b = fixture.Search(Request("相同标题", LibrarySearchMode.Exact) with
    {
        Projects = new HashSet<string> { "ProjectB" }
    });
    Check.True(a.TotalCount > 0);
    Check.True(b.TotalCount > 0);
});

suite.Add("E28_ConversationReaderFocusAndContext", () =>
{
    using var fixture = SearchFixture.Create();
    var hit = fixture.Search(Request("Niagara", LibrarySearchMode.Exact)).Hits.Single();
    var view = fixture.Open(hit, "Niagara", LibrarySearchMode.Exact);
    Check.Equal(hit.MessageId!, view.FocusMessageId!);
    Check.True(view.Messages.Single(message => message.MessageId == hit.MessageId).IsFocus);
    Check.True(view.Messages.Count >= 2);
});

suite.Add("E29_ConversationReaderRelatedMemory", () =>
{
    using var fixture = SearchFixture.Create();
    var hit = fixture.Search(Request("植被", LibrarySearchMode.Exact)).Hits.Single();
    var view = fixture.Open(hit, "植被", LibrarySearchMode.Exact);
    Check.Equal(1, view.RelatedMemories.Count);
});

suite.Add("E30_ConversationReaderProvenance", () =>
{
    using var fixture = SearchFixture.Create();
    var hit = fixture.Search(Request("植被", LibrarySearchMode.Exact)).Hits.Single();
    var message = fixture.Open(hit, "植被", LibrarySearchMode.Exact).Messages.Single(item => item.IsFocus);
    Check.True(message.SourceHash.StartsWith("sha256:", StringComparison.Ordinal));
    Check.True(message.RawReferences.Single().StartsWith("rawref:", StringComparison.Ordinal));
});

suite.Add("E31_IncrementalReconcileDoesNotRebuildUnchanged", () =>
{
    using var fixture = SearchFixture.Create();
    var result = fixture.Reconcile();
    Check.Equal(0, result.Added);
    Check.Equal(0, result.Updated);
    Check.True(result.Unchanged > 0);
});

suite.Add("E32_DeleteAndRebuildLogicalCorpusIsIdentical", () =>
{
    using var fixture = SearchFixture.Create();
    var first = fixture.Rebuild();
    File.Delete(fixture.IndexPath);
    var second = fixture.Rebuild();
    Check.Equal(first.LogicalCorpusDigest, second.LogicalCorpusDigest);
    Check.True(second.Status.Readable);
});

suite.Add("E33_CorruptDetectExplainRebuildRecover", () =>
{
    using var fixture = SearchFixture.Create();
    using (var stream = new FileStream(fixture.IndexPath, FileMode.Open, FileAccess.Write, FileShare.None))
    {
        stream.Write(new byte[128]);
        stream.Flush(true);
    }
    var corrupt = fixture.Status();
    Check.False(corrupt.Readable);
    Check.Equal("INDEX_INTEGRITY_FAILED", corrupt.ErrorCode!);
    Check.Contains("重新建立", corrupt.StatusTextZhCn);
    Check.True(fixture.Rebuild().Status.Readable);
});

suite.Add("E34_RebuildDoesNotMutateCanonicalOrMemory", () =>
{
    using var fixture = SearchFixture.Create();
    var before = TreeDigest(fixture.TruthRoot);
    fixture.Rebuild();
    Check.Equal(before, TreeDigest(fixture.TruthRoot));
});

suite.Add("E35_SemanticCapabilityIsHidden", () =>
{
    using var fixture = SearchFixture.Create();
    var capability = fixture.Service.GetSearchCapabilitiesAsync().AsTask().GetAwaiter().GetResult();
    Check.False(capability.SemanticSearchAvailable);
    Check.False(capability.SearchModes.Contains(LibrarySearchMode.SemanticReserved));
});

suite.Add("E36_CrossProcessRunLeaseIsExclusive", () =>
{
    using var temp = new TemporaryDirectory();
    var firstQueue = new FilePendingExtractionQueue(temp.Path);
    var secondQueue = new FilePendingExtractionQueue(temp.Path);
    using var first = firstQueue.TryAcquireRunLease();
    Check.True(first is not null);
    Check.True(secondQueue.TryAcquireRunLease() is null);
    first!.Dispose();
    using var next = secondQueue.TryAcquireRunLease();
    Check.True(next is not null);
});

suite.Add("E37_IdleResourcePolicyYieldsToUser", () =>
{
    var settings = new ProductSettings(3, "C:\\data", false, ExtractionPolicyMode.IdleOnly, 25, 15, [], StartConditionDurationSeconds: 0);
    var policy = new UserPriorityResourcePolicy(() => settings);
    var idle = new ExtractionResourceSnapshot(10, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue, false, false, 100, new HashSet<string>(), 600, 20);
    Check.True(policy.Evaluate(idle).MayRun);
    Check.Equal("EXTRACTION_USER_ACTIVE", policy.Evaluate(idle with { UserActive = true, UserIdleSeconds = 0 }).ErrorCode!);
    Check.Equal("EXTRACTION_CPU_BUSY", policy.Evaluate(idle with { CpuUtilization = 80 }).ErrorCode!);
    Check.Equal("EXTRACTION_MEMORY_BUSY", policy.Evaluate(idle with { AvailableRamBytes = 512 * 1024 * 1024 }).ErrorCode!);
    Check.Equal("EXTRACTION_HEAVY_PROCESS", policy.Evaluate(idle with { WorkloadTags = new HashSet<string> { "editor" } }).ErrorCode!);
    settings = settings with { ExtractionPolicy = ExtractionPolicyMode.ManualOnly };
    Check.Equal("EXTRACTION_MANUAL_ONLY", policy.Evaluate(idle).ErrorCode!);
});

suite.Add("E38_GatewayPreservesStructuredSearchSemantics", () =>
{
    using var fixture = SearchFixture.Create();
    var gateway = fixture.Gateway();
    var result = gateway.SearchAsync(Request("植被 阴影 LOD", LibrarySearchMode.Fuzzy) with
    {
        Sources = new HashSet<string> { "Work" },
        Projects = new HashSet<string> { "WhaleWorkCompanion" },
        ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.Conversation }
    }).AsTask().GetAwaiter().GetResult();
    Check.Equal(1, result.TotalCount);
});

suite.Add("E39_HealthIsChineseAndUsesStableCodes", () =>
{
    using var fixture = SearchFixture.Create();
    var gateway = fixture.Gateway();
    var health = gateway.GetHealthAsync(false).AsTask().GetAwaiter().GetResult();
    Check.True(health.Components.Any(item => item.Key == "index" && item.StatusZhCn == "正常"));


    Check.True(health.Components.All(item => !string.IsNullOrWhiteSpace(item.NameZhCn)));

});


suite.Add("E41_SettingsRejectDataRootSwitch", () =>
{
    using var fixture = SearchFixture.Create();
    var gateway = fixture.Gateway();
    var current = gateway.GetSettingsAsync().AsTask().GetAwaiter().GetResult();
    var result = gateway.SaveSettingsAsync(current with { DataRoot = Path.Combine(fixture.TruthRoot, "other") }).AsTask().GetAwaiter().GetResult();
    Check.False(result.Succeeded);
    Check.Equal("SETTINGS_DATA_ROOT_INVALID", result.ErrorCode!);
});
suite.Add("E42_SourceAndContentTypeFacetsAreSeparated", () =>
{
    using var fixture = SearchFixture.Create();
    var memories = fixture.Search(Request("", LibrarySearchMode.Exact) with { ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.LongTermMemory } });
    Check.Equal(2, memories.TotalCount);
    Check.True(memories.Hits.All(hit => hit.Source is "openai-local-work" or "ChatGPT"));
    Check.False(memories.Facets.Sources.Any(item => item.Key == "memory" || item.DisplayName == "长期记忆"));
});

suite.Add("E43_MemoryAndTimelineAreDistinct", () =>
{
    using var fixture = SearchFixture.Create();
    var memories = fixture.Search(Request("", LibrarySearchMode.Exact) with { ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.LongTermMemory } });
    var timeline = fixture.Search(Request("", LibrarySearchMode.Exact) with { ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.Timeline } });
    Check.Equal(2, memories.TotalCount);
    Check.Equal(1, timeline.TotalCount);
    Check.True(timeline.Hits.Single().Source == "ChatGPT");
    Check.False(memories.Hits.Select(item => item.DocumentId).Intersect(timeline.Hits.Select(item => item.DocumentId)).Any());
});

suite.Add("E44_UnlimitedDateClearsBothBounds", () =>
{
    var unlimited = LibraryDatePresets.Resolve(LibraryDatePreset.None, new DateOnly(2026, 8, 25));
    Check.True(unlimited.From is null && unlimited.To is null);
    using var fixture = SearchFixture.Create();
    var all = fixture.Search(Request("", LibrarySearchMode.Exact));
    var bounded = fixture.Search(Request("", LibrarySearchMode.Exact) with { DateFrom = new DateOnly(2026,8,20), DateTo = new DateOnly(2026,8,20) });
    Check.True(all.TotalCount > bounded.TotalCount);
});

suite.Add("E45_ResultSnippetHighlightsExactAndFuzzyLexicalHits", () =>
{
    using var fixture = SearchFixture.Create();
    Check.Contains("【植被】", fixture.Search(Request("植被", LibrarySearchMode.Exact)).Hits.Single().Snippet);
    var fuzzy = fixture.Search(Request("植被 阴影", LibrarySearchMode.Fuzzy)).Hits.Single().Snippet;
    Check.Contains("【植被】", fuzzy); Check.Contains("【阴影】", fuzzy);
});

suite.Add("E46_TimelineOpensReadableRecordAndSource", () =>
{
    using var fixture = SearchFixture.Create();
    var hit = fixture.Search(Request("", LibrarySearchMode.Exact) with { ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.Timeline } }).Hits.Single();
    var record = fixture.Service.OpenRecordAsync(new RecordRequest(hit.DocumentId)).AsTask().GetAwaiter().GetResult();
    Check.Equal(LibraryContentType.Timeline, record.ContentType);
    Check.True(record.Body.Length > 0); Check.True(record.ConversationId is not null); Check.True(record.FocusMessageId is not null);
    var conversation = fixture.Service.OpenConversationAsync(new ConversationRequest(record.ConversationId!, record.FocusMessageId)).AsTask().GetAwaiter().GetResult();
    Check.True(conversation.Messages.Any(message => message.IsFocus));
});

suite.Add("E47_ConversationReaderIsWindowed", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(260);
    var view = fixture.Service.OpenConversationAsync(new ConversationRequest("conv-long", "msg-long-130", "needle", LibrarySearchMode.Exact, null, 61)).AsTask().GetAwaiter().GetResult();
    Check.Equal(61, view.Messages.Count); Check.Equal(260, view.TotalMessages); Check.True(view.HasEarlierMessages); Check.True(view.HasLaterMessages);
});

suite.Add("E48_CanonicalReadWriteLockPreventsTransientIntegrityView", () =>
{
    using var temp = new TemporaryDirectory();
    Directory.CreateDirectory(temp.Path);
    using var read = CanonicalCorpusLock.AcquireRead(temp.Path);
    var entered = false;
    var writer = Task.Run(() => { using var held = CanonicalCorpusLock.AcquireWrite(temp.Path); entered = true; });
    Thread.Sleep(100); Check.False(entered);
    read.Dispose(); writer.GetAwaiter().GetResult(); Check.True(entered);
});

suite.Add("E49_GatewayCoverageDoesNotClaimCompleteChatGPTHistory", () =>
{
    using var fixture = SearchFixture.Create();
    var components = fixture.Gateway().GetHealthAsync(false).AsTask().GetAwaiter().GetResult().Components;
    Check.Equal("本地 Work / Codex", components.Single(item => item.Key == "source-openai-local").NameZhCn);
    var web = components.Single(item => item.Key == "source-web-export");
    Check.Equal("未配置", web.StatusZhCn);
    Check.Contains("仅收录已导出的可见对话", web.ExplanationZhCn);
});

suite.Add("MixedCodexAndWebCollectionSharesRawAndSearch", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    using var codex = new TemporaryDirectory();
    using var web = new TemporaryDirectory();
    var sessions = Directory.CreateDirectory(Path.Combine(codex.Path, "sessions"));
    var rollout = Path.Combine(sessions.FullName, "rollout-r1.jsonl");
    const string session = """{"type":"session_meta","payload":{"id":"r1-codex"}}""";
    const string message = """{"type":"response_item","timestamp":"2026-08-26T00:00:00Z","payload":{"type":"message","role":"user","id":"first","content":[{"type":"input_text","text":"合成馆藏 Codex"}]}}""";
    File.WriteAllText(rollout, session + "\n" + message + "\n");
    File.WriteAllText(Path.Combine(web.Path, "claude-r1.md"),
        "# Synthetic\n- **Visible messages:** 1\n\n### 👤 User\n\n*2026-08-26T00:01:00Z*\n\n合成馆藏 Claude\n");
    var gateway = fixture.Gateway(null, explicitCodexHome: codex.Path);
    var settings = gateway.GetSettingsAsync().GetAwaiter().GetResult();
    Check.True(gateway.SaveSettingsAsync(settings with { WebExportDirectory = web.Path }).GetAwaiter().GetResult().Succeeded);
    Check.True(gateway.RunMaintenanceCycleAsync(true, false).GetAwaiter().GetResult().Succeeded);
    var result = fixture.Search(Request("合成馆藏", LibrarySearchMode.Exact));
    Check.Equal(2, result.TotalCount);
    Check.Equal("本地 Work / Codex", result.Facets.Sources.Single(item => item.Key == "openai-local-work").DisplayName);
    Check.Equal("Claude 网页", result.Facets.Sources.Single(item => item.Key == "web-export-claude").DisplayName);
    var raw = new AIMemoryAgent.RawArchive.RawSnapshotReader(gateway.Paths.RawRoot).Pin();
    Check.True(raw.Sources.Select(item => item.Provider).ToHashSet().SetEquals(["openai-local-v1", "web-export-md-v1"]));
    var coverage = gateway.GetHealthAsync().GetAwaiter().GetResult().Components.Where(item => item.Key.StartsWith("source-")).ToArray();
    Check.Equal(2, coverage.Length);
    Check.True(coverage.All(item => item.StatusZhCn == "已收录"));

    File.AppendAllText(rollout, message.Replace("\"first\"", "\"second\"", StringComparison.Ordinal) + "\n");
    Check.True(gateway.RunMaintenanceCycleAsync(true, false).GetAwaiter().GetResult().Succeeded);
    using var maintenance = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture.ControlRoot, "maintenance-status-v1.json")));
    Check.Equal(1, maintenance.RootElement.GetProperty("CanonicalConversations").GetInt32());
    Check.Equal(3, fixture.Search(Request("合成馆藏", LibrarySearchMode.Exact)).TotalCount);
});

suite.Add("CollectionAndCanonicalProgressReportBothSourcesAndRebuild", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    using var codex = new TemporaryDirectory();
    using var web = new TemporaryDirectory();
    var sessions = Directory.CreateDirectory(Path.Combine(codex.Path, "sessions")).FullName;
    var rollout = Path.Combine(sessions, "rollout-progress.jsonl");
    const string message = """{"type":"response_item","timestamp":"2026-08-26T00:00:00Z","payload":{"type":"message","role":"user","id":"first","content":[{"type":"input_text","text":"合成收录进度对话"}]}}""";
    File.WriteAllText(rollout, """{"type":"session_meta","payload":{"id":"progress-codex"}}""" + "\n" + message + "\n");
    File.WriteAllText(Path.Combine(sessions, "rollout-progress-review.jsonl"),
        """{"type":"session_meta","payload":{"id":"progress-review","source":{"subagent":{"other":"guardian"}}}}""" + "\n");
    foreach (var name in new[] { "claude-progress", "gemini-progress" })
        File.WriteAllText(Path.Combine(web.Path, name + ".md"),
            "# 合成对话\n- **Visible messages:** 1\n\n### 👤 User\n\n*2026-08-26T00:01:00Z*\n\n进度测试专用聊天。\n");

    var gateway = fixture.Gateway(null, explicitCodexHome: codex.Path);
    var settings = gateway.GetSettingsAsync().GetAwaiter().GetResult();
    Check.True(gateway.SaveSettingsAsync(settings with { WebExportDirectory = web.Path }).GetAwaiter().GetResult().Succeeded);
    var steps = new List<LibraryOperationProgress>();
    gateway.OperationProgressReported += steps.Add;
    Check.True(gateway.RunMaintenanceCycleAsync(true, false).GetAwaiter().GetResult().Succeeded);
    Check.True(Counts("collect-openai-local").SequenceEqual([(0, 2), (1, 2), (2, 2)]));
    Check.True(steps.Any(step => step.Key == "collect-openai-local" && step.IsRunning
        && step.StepZhCn.Contains("已跳过 1 个内部会话", StringComparison.Ordinal)));
    Check.Contains("已跳过 1 个内部会话", steps.Last(step => step.Key == "collect-openai-local").OutcomeZhCn!);
    Check.True(Counts("collect-web-export").SequenceEqual([(0, 2), (1, 2), (2, 2)]));
    Check.True(Counts("canonical-web-export", "个对话").SequenceEqual([(0, 2), (1, 2), (2, 2)]));
    var initial = steps.Last(step => step.Key == "canonical-web-export");
    Check.Contains("首次数据升级", initial.NameZhCn);
    Check.True(initial.Elapsed.HasValue);

    steps.Clear();
    File.AppendAllText(rollout, message.Replace("\"first\"", "\"second\"", StringComparison.Ordinal) + "\n");
    Check.True(gateway.RunMaintenanceCycleAsync(true, false).GetAwaiter().GetResult().Succeeded);
    Check.True(Counts("canonical-openai-local", "个对话").SequenceEqual([(0, 1), (1, 1)]));
    Check.Contains("重建标准对话", steps.Last(step => step.Key == "canonical-openai-local").NameZhCn);

    IEnumerable<(int, int)> Counts(string key, string text = "") => steps
        .Where(step => step.Key == key && step.IsRunning && step.Total.HasValue && step.StepZhCn.Contains(text, StringComparison.Ordinal))
        .Select(step => (step.Processed!.Value, step.Total!.Value));
});

suite.Add("IndexRebuildReportsCompletedInputsAndCancelsBeforeReplacing", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    fixture.AppendConversation("index-progress-a", 2, "合成索引对话一");
    fixture.AppendConversation("index-progress-b", 3, "合成索引对话二");
    var gateway = fixture.Gateway();
    var steps = new List<(int, int)>();
    Check.Equal(5, gateway.RebuildIndexAsync(progress: (processed, total) => steps.Add((processed, total)))
        .GetAwaiter().GetResult().Status.IndexedMessages);
    Check.True(steps.SequenceEqual([(0, 2), (1, 2), (2, 2)]));
    Check.True(gateway.GetOperationProgress().Single(value => value.Key == LibraryOperationProgress.IndexRebuild).Elapsed.HasValue);

    fixture.AppendConversation("index-progress-c", 1, "合成新增索引对话");
    using var cancel = new CancellationTokenSource();
    try
    {
        gateway.RebuildIndexAsync(cancel.Token, (processed, _) => { if (processed == 1) cancel.Cancel(); }).GetAwaiter().GetResult();
        throw new InvalidOperationException("Expected cancelled index rebuild.");
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    Check.Equal(5, gateway.GetIndexStatusAsync().GetAwaiter().GetResult().IndexedMessages);
});

suite.Add("WebExportDefaultUsesAbsoluteDownloadsChild", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var store = new ProductSettingsStore(fixture.SettingsPath, fixture.TruthRoot);
    var path = store.Load().WebExportDirectory!;
    Check.True(Path.IsPathFullyQualified(path));
    Check.Equal("AI_Chats", Path.GetFileName(path));
    Check.False(File.Exists(fixture.SettingsPath));
});

suite.Add("EmptyWebExportDirectoryIsSavedAndSkipped", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var gateway = fixture.Gateway();
    var settings = gateway.GetSettingsAsync().GetAwaiter().GetResult();
    Check.True(gateway.SaveSettingsAsync(settings with { WebExportDirectory = " " }).GetAwaiter().GetResult().Succeeded);
    var restarted = fixture.Gateway();
    Check.Equal("", restarted.GetSettingsAsync().GetAwaiter().GetResult().WebExportDirectory!);
    Check.True(restarted.RunMaintenanceCycleAsync(true, false).GetAwaiter().GetResult().Succeeded);
    var web = restarted.GetHealthAsync().GetAwaiter().GetResult().Components.Single(item => item.Key == "source-web-export");
    Check.Equal("未配置", web.StatusZhCn);
    Check.True(web.ErrorCode is null);
});

suite.Add("MissingWebExportDirectoryIsSkippedWithoutError", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var gateway = fixture.Gateway();
    var path = Path.Combine(fixture.TruthRoot, "missing-web-source");
    var settings = gateway.GetSettingsAsync().GetAwaiter().GetResult();
    Check.True(gateway.SaveSettingsAsync(settings with { WebExportDirectory = path }).GetAwaiter().GetResult().Succeeded);
    Check.True(gateway.RunMaintenanceCycleAsync(true, false).GetAwaiter().GetResult().Succeeded);
    var web = gateway.GetHealthAsync().GetAwaiter().GetResult().Components.Single(item => item.Key == "source-web-export");
    Check.Equal("目录不存在", web.StatusZhCn);
    Check.True(web.ErrorCode is null);
    Check.False(Directory.Exists(path));
});

suite.Add("Schema3SettingsMigrateWithoutLosingValues", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var options = new JsonSerializerOptions { WriteIndented = true };
    var store = new ProductSettingsStore(fixture.SettingsPath, fixture.TruthRoot)
    {
        DefaultWebExportDirectoryOverride = Path.Combine(fixture.TruthRoot, "synthetic-downloads", "AI_Chats")
    };
    var legacy = store.Load() with { SchemaVersion = 3, UserIdleMinutes = 17, ActiveUserBatchSize = 4,
        WebExportDirectory = null, CloseToTray = null };
    var serialized = JsonSerializer.Serialize(legacy, options);
    var hash = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized))).ToLowerInvariant();
    var envelope = JsonSerializer.Serialize(new { SchemaVersion = 3, Settings = legacy, ContentHash = hash }, options);
    File.WriteAllText(fixture.SettingsPath, envelope);
    var migrated = store.Load();
    Check.Equal(ProductSettingsDefaults.CurrentSchemaVersion, migrated.SchemaVersion);
    Check.Equal(17, migrated.UserIdleMinutes);
    Check.Equal(4, migrated.ActiveUserBatchSize);
    Check.Equal(store.DefaultWebExportDirectoryOverride!, migrated.WebExportDirectory!);
    Check.Equal(envelope, File.ReadAllText(fixture.SettingsPath));
});

suite.Add("CloseToTrayDefaultsOnForSchema4AndPersistsExplicitExit", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var store = new ProductSettingsStore(fixture.SettingsPath, fixture.TruthRoot) { DefaultWebExportDirectoryOverride = "" };
    var options = new JsonSerializerOptions { WriteIndented = true };
    var legacy = store.Load() with { SchemaVersion = 4, CloseToTray = null,
        WebExportDirectory = Path.Combine(fixture.TruthRoot, "synthetic-export") };
    var hash = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(legacy, options)))).ToLowerInvariant();
    File.WriteAllText(fixture.SettingsPath, JsonSerializer.Serialize(new { SchemaVersion = 4, Settings = legacy, ContentHash = hash }, options));
    var settings = store.Load();
    Check.Equal(ProductSettingsDefaults.CurrentSchemaVersion, settings.SchemaVersion);
    Check.True(settings.CloseToTray == true);
    Check.Equal(legacy.WebExportDirectory!, settings.WebExportDirectory!);
    store.Save(settings with { CloseToTray = false });
    Check.True(store.Load().CloseToTray == false);
});
suite.Add("E50_ConversationWindowCentersFirstMiddleLastHits", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(260);
    foreach (var sequence in new[] { 1, 130, 260 })
    {
        var id = $"msg-long-{sequence}";
        var view = fixture.Service.OpenConversationAsync(new ConversationRequest("conv-long", id, "needle", LibrarySearchMode.Exact, null, 61)).AsTask().GetAwaiter().GetResult();
        Check.True(view.Messages.Any(message => message.MessageId == id && message.IsFocus && message.IsMatch));
        Check.True(view.Messages.Count <= 61);
        if (sequence == 1) Check.False(view.HasEarlierMessages);
        if (sequence == 260) Check.False(view.HasLaterMessages);
    }
});

suite.Add("E51_PreviousNextNavigateActualMatchesAcrossWindows", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(260);
    var next = fixture.Service.FindConversationMatchAsync(new ConversationMatchRequest("conv-long","msg-long-1","needle",LibrarySearchMode.Exact,ConversationMatchDirection.Next)).AsTask().GetAwaiter().GetResult();
    Check.Equal("msg-long-130", next!.MessageId); Check.Equal(130, next.Sequence);
    var last = fixture.Service.FindConversationMatchAsync(new ConversationMatchRequest("conv-long",next.MessageId,"needle",LibrarySearchMode.Exact,ConversationMatchDirection.Next)).AsTask().GetAwaiter().GetResult();
    Check.Equal("msg-long-260", last!.MessageId);
    var previous = fixture.Service.FindConversationMatchAsync(new ConversationMatchRequest("conv-long",last.MessageId,"needle",LibrarySearchMode.Exact,ConversationMatchDirection.Previous)).AsTask().GetAwaiter().GetResult();
    Check.Equal("msg-long-130", previous!.MessageId);
    Check.True(fixture.Service.FindConversationMatchAsync(new ConversationMatchRequest("conv-long","msg-long-1","needle",LibrarySearchMode.Exact,ConversationMatchDirection.Previous)).AsTask().GetAwaiter().GetResult() is null);
});

suite.Add("E52_DeferredAndPausedExtractionStayHealthy", () =>
{
    using var fixture = SearchFixture.Create();
    Directory.CreateDirectory(Path.Combine(fixture.TruthRoot,"raw"));
    var control = new FileExtractionControlStore(fixture.MemoryRoot);
    control.Save(new ExtractionControlState(1,ExtractionUserMode.Auto,ExtractionRuntimeState.BlockedByResource,null,"EXTRACTION_USER_ACTIVE"));
    var gateway = fixture.Gateway();
    var waiting = gateway.GetHealthAsync(false).AsTask().GetAwaiter().GetResult().Components.Single(item=>item.Key=="extraction");
    Check.Equal(ProductHealthLevel.Green,waiting.Level); Check.Equal("等待条件满足",waiting.StatusZhCn); Check.True(waiting.ErrorCode is null); Check.Contains("正在使用电脑",waiting.ExplanationZhCn);
    control.Save(new ExtractionControlState(1,ExtractionUserMode.Paused,ExtractionRuntimeState.Idle,null,null));
    var paused = gateway.GetHealthAsync(false).AsTask().GetAwaiter().GetResult().Components.Single(item=>item.Key=="extraction");
    Check.Equal(ProductHealthLevel.Green,paused.Level); Check.True(paused.ErrorCode is null);
});

suite.Add("E53_RealExtractionFailureStillNeedsAttention", () =>
{
    using var fixture = SearchFixture.Create();
    Directory.CreateDirectory(Path.Combine(fixture.TruthRoot,"raw"));
    var control = new FileExtractionControlStore(fixture.MemoryRoot);
    control.Save(new ExtractionControlState(1,ExtractionUserMode.Auto,ExtractionRuntimeState.Error,null,"EXTRACTION_INTERNAL_ERROR"));
    var gateway = fixture.Gateway();
    var extraction = gateway.GetHealthAsync(false).AsTask().GetAwaiter().GetResult().Components.Single(item=>item.Key=="extraction");
    Check.Equal(ProductHealthLevel.Yellow,extraction.Level); Check.Equal("EXTRACTION_INTERNAL_ERROR",extraction.ErrorCode!); Check.True(extraction.ExplanationZhCn.Any(character=>character>127));
});

suite.Add("E54_VirtualizedReaderRoutesWheelAndAwaitsContainers", () =>
{
    var root = FindRepositoryRoot(AppContext.BaseDirectory);
    var source = File.ReadAllText(Path.Combine(root,"src","AIMemoryAgent.Library","ConversationWindow.cs"));
    Check.Contains("VirtualizationMode.Recycling",source); Check.Contains("PreviewMouseWheelEvent",source); Check.Contains("viewer.LineDown()",source);
    Check.Contains("ScrollIntoView",source); Check.Contains("DispatcherPriority.Loaded",source);
    Check.Contains("FindConversationMatchAsync",source);
});


suite.Add("InProcessManualCompletesAcrossBoundedBatches", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(100);
    var gateway = fixture.Gateway();
    var settings = gateway.GetSettingsAsync().AsTask().GetAwaiter().GetResult() with { ManualRunItemBudget = 60, ExtractionBatchSize = 25 };
    Check.True(gateway.SaveSettingsAsync(settings).AsTask().GetAwaiter().GetResult().Succeeded);
    var updates = new List<ExtractionBatchView>();
    var result = gateway.RunExtractionNowAsync(25, new InlineProgress<ExtractionBatchView>(updates.Add)).AsTask().GetAwaiter().GetResult();
    Check.True(result.Succeeded); Check.True(result.ExtractionBatch is not null);
    var batch = result.ExtractionBatch!;
    Check.Equal(60,batch.Leased); Check.Equal(60,batch.Scanned); Check.Equal(0,batch.CandidateCreated);
    Check.Equal(0,batch.MemoryUpdated); Check.Equal(60,batch.Omitted); Check.Equal(40,batch.PendingAfter);
    Check.True(updates.Count >= 3); Check.True(updates.Zip(updates.Skip(1)).All(pair => pair.First.Scanned <= pair.Second.Scanned));
    Check.Contains("已检查 60 条",result.ExplanationZhCn);
});
suite.Add("E57_CanonicalIntegrityFailureCountAndSafeRecovery", () =>
{
    using var fixture = SearchFixture.Create();
    var target = Directory.EnumerateFiles(Path.Combine(fixture.CanonicalRoot, "conversations"), "*.md", SearchOption.AllDirectories).First();
    var original = File.ReadAllBytes(target);
    try
    {
        File.AppendAllText(target, "corruption-probe", new UTF8Encoding(false));
        var failed = fixture.Gateway().GetHealthAsync(true).AsTask().GetAwaiter().GetResult().Components.Single(item => item.Key == "canonical");
        Check.Equal(ProductHealthLevel.Red, failed.Level); Check.Equal("CANONICAL_INTEGRITY_FAILED", failed.ErrorCode!); Check.Contains("1 个对象", failed.StatusZhCn);
    }
    finally { File.WriteAllBytes(target, original); }
    var recovered = fixture.Gateway().GetHealthAsync(true).AsTask().GetAwaiter().GetResult().Components.Single(item => item.Key == "canonical");
    Check.Equal(ProductHealthLevel.Green, recovered.Level); Check.True(recovered.ErrorCode is null); Check.Contains("全量完整性校验通过", recovered.StatusZhCn);
});suite.Add("E58_EndToEndUiTimingStopsAfterRender", () =>
{
    var root = FindRepositoryRoot(AppContext.BaseDirectory);
    var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Library", "MainWindow.cs"));
    var idle = main.IndexOf("DispatcherPriority.ContextIdle", StringComparison.Ordinal);
    var searchStop = main.IndexOf("uiWatch.Stop()", idle, StringComparison.Ordinal);
    Check.True(idle >= 0 && searchStop > idle); Check.Contains("界面可用", main);
    var reader = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Library", "ConversationWindow.cs"));
    var rendered = reader.IndexOf("await RenderAndFocusAsync()", StringComparison.Ordinal);
    var ready = reader.IndexOf("ReaderReady?.Invoke", rendered, StringComparison.Ordinal);
    Check.True(rendered >= 0 && ready > rendered);
});

suite.Add("E59_GuiControlIoIsDispatchedOffUiThread", () =>
{
    var root = FindRepositoryRoot(AppContext.BaseDirectory);
    var source = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Gateway", "AIMemoryLibraryGateway.cs"));
    foreach (var core in new[] { "GetHealthCoreAsync", "GetExtractionControlCoreAsync", "GetSettingsCoreAsync", "PauseExtractionCoreAsync", "ResumeAutomaticExtractionCoreAsync" })
        Check.Contains($"Task.Run(async () => await {core}", source);
});

suite.Add("E60_ResultsListRoutesWheelWithoutOuterScrollViewer", () =>
{
    var root = FindRepositoryRoot(AppContext.BaseDirectory);
    var source = File.ReadAllText(Path.Combine(root,"src","AIMemoryAgent.Library","MainWindow.cs"));
    Check.Contains("RouteResultsMouseWheel",source); Check.Contains("PreviewMouseWheelEvent",source);
    Check.Contains("VirtualizationMode.Recycling",source); Check.Contains("ScrollViewer.SetCanContentScroll(_results, true)",source);
    Check.Contains("viewer.LineDown()",source);
    Check.False(source.Contains("var resultScroll = new ScrollViewer",StringComparison.Ordinal));
});

suite.Add("E61_IdlePresetsPersistenceAndConditionStatus", () =>
{
    using var fixture = SearchFixture.Create();
    var gateway = fixture.Gateway();
    var current = gateway.GetSettingsAsync().AsTask().GetAwaiter().GetResult();
    var conservative = ProductSettingsDefaults.ApplyIntensity(current, ExtractionIntensity.Conservative);
    Check.Equal(10,conservative.UserIdleMinutes); Check.Equal(25,conservative.CpuStartThresholdPercent);
    var balanced = ProductSettingsDefaults.ApplyIntensity(current, ExtractionIntensity.Balanced);
    Check.Equal(5,balanced.UserIdleMinutes); Check.Equal(35,balanced.CpuStartThresholdPercent);
    var aggressive = ProductSettingsDefaults.ApplyIntensity(current, ExtractionIntensity.Aggressive);
    Check.Equal(2,aggressive.UserIdleMinutes); Check.Equal(50,aggressive.CpuStartThresholdPercent);
    var custom = current with { ExtractionIntensity=ExtractionIntensity.Custom, UserIdleMinutes=7, CpuStartThresholdPercent=31, CpuPauseThresholdPercent=57, HeavyProcessNames=new[]{"CustomRenderer.exe"}, ManualRunItemBudget=75 };
    Check.True(gateway.SaveSettingsAsync(custom).AsTask().GetAwaiter().GetResult().Succeeded);
    var restarted = fixture.Gateway();
    var loaded = restarted.GetSettingsAsync().AsTask().GetAwaiter().GetResult();
    Check.Equal(ProductSettingsDefaults.CurrentSchemaVersion,loaded.SchemaVersion); Check.Equal(7,loaded.UserIdleMinutes); Check.Equal(31,loaded.CpuStartThresholdPercent); Check.Equal(75,loaded.ManualRunItemBudget);
    Check.Equal("CustomRenderer",loaded.HeavyProcessNames.Single());
    var status = restarted.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    foreach(var key in new[]{"idle","cpu","start-duration","available-memory","memory-pressure","heavy-process"}) Check.True(status.Conditions!.Any(item=>item.Key==key));
});

suite.Add("E62_StartPauseHysteresisAndSoftGates", () =>
{
    var now = new DateTime(2026,8,26,0,0,0,DateTimeKind.Utc);
    var settings = new ProductSettings(3,"C:\\data",false,ExtractionPolicyMode.IdleOnly,25,15,[],ExtractionIntensity.Custom,5,35,55,30,10,2,85,true,250);
    var policy = new UserPriorityResourcePolicy(()=>settings,()=>now);
    var ready = new ExtractionResourceSnapshot(20,8L*1024*1024*1024,false,0,long.MaxValue,false,false,100,new HashSet<string>(),600,30);
    Check.Equal("EXTRACTION_START_STABILIZING",policy.Evaluate(ready).ErrorCode!);
    now=now.AddSeconds(30); Check.True(policy.Evaluate(ready).MayRun);
    Check.True(policy.EvaluateWhileRunning(ready with { CpuUtilization=60 }).MayRun);
    now=now.AddSeconds(10); Check.Equal("EXTRACTION_CPU_BUSY",policy.EvaluateWhileRunning(ready with { CpuUtilization=60 }).ErrorCode!);
    Check.Equal("EXTRACTION_USER_ACTIVE",policy.Evaluate(ready with { UserActive=true, UserIdleSeconds=0 }).ErrorCode!);
    Check.Equal("EXTRACTION_MEMORY_BUSY",policy.Evaluate(ready with { AvailableRamBytes=1L*1024*1024*1024 }).ErrorCode!);
    Check.Equal("EXTRACTION_HEAVY_PROCESS",policy.Evaluate(ready with { WorkloadTags=new HashSet<string>{"UnrealEditor"} }).ErrorCode!);
});

suite.Add("E65_SettingsSchemaV1MigratesWithoutLosingChoices", () =>
{
    using var fixture = SearchFixture.Create();
    var legacy = new { SchemaVersion=1, DataRoot=fixture.TruthRoot, StartupEnabled=true, ExtractionPolicy=ExtractionPolicyMode.ManualOnly, ExtractionBatchSize=17, ExtractionPauseSeconds=42, HeavyProcessNames=new[]{"LegacyRender.exe"} };
    var options = new JsonSerializerOptions { WriteIndented=true };
    var serialized = JsonSerializer.Serialize(legacy,options);
    var hash = "sha256:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized))).ToLowerInvariant();
    var envelope = new { SchemaVersion=1, Settings=legacy, ContentHash=hash };
    File.WriteAllText(fixture.SettingsPath,JsonSerializer.Serialize(envelope,options)+Environment.NewLine,new UTF8Encoding(false));
    var migrated = fixture.Gateway().GetSettingsAsync().AsTask().GetAwaiter().GetResult();
    Check.Equal(ProductSettingsDefaults.CurrentSchemaVersion,migrated.SchemaVersion); Check.True(migrated.StartupEnabled); Check.Equal(ExtractionPolicyMode.ManualOnly,migrated.ExtractionPolicy);
    Check.Equal(17,migrated.ExtractionBatchSize); Check.Equal(42,migrated.ExtractionPauseSeconds); Check.Equal("LegacyRender",migrated.HeavyProcessNames.Single());
    Check.Equal(ExtractionIntensity.Balanced,migrated.ExtractionIntensity); Check.Equal(5,migrated.UserIdleMinutes);
});
suite.Add("InProcessManualCancelsAtDurableBatchBoundary", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(100);
    var gateway = fixture.Gateway();
    var settings = gateway.GetSettingsAsync().AsTask().GetAwaiter().GetResult() with { ManualRunItemBudget = 100, ExtractionBatchSize = 25 };
    Check.True(gateway.SaveSettingsAsync(settings).AsTask().GetAwaiter().GetResult().Succeeded);
    var stopRequested = false;
    var progress = new InlineProgress<ExtractionBatchView>(batch =>
    {
        if (!stopRequested && batch.Scanned >= 25)
        {
            stopRequested = true;
            Check.True(gateway.StopExtractionNowAsync().AsTask().GetAwaiter().GetResult().Succeeded);
        }
    });
    var result = gateway.RunExtractionNowAsync(25, progress).AsTask().GetAwaiter().GetResult();
    Check.True(result.Succeeded); Check.Equal("手动整理已停止",result.TitleZhCn);
    Check.Equal(25,result.ExtractionBatch!.Scanned); Check.Equal(75,result.ExtractionBatch.PendingAfter);
    var state = gateway.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    Check.True(state.CanRunNow); Check.Equal("自动整理",state.ModeZhCn);
});
suite.Add("E63_CorruptSettingsFallsBackWithoutDeletingEvidence", () =>
{
    using var fixture = SearchFixture.Create();
    var gateway = fixture.Gateway();
    var settings = gateway.GetSettingsAsync().AsTask().GetAwaiter().GetResult();
    Check.True(gateway.SaveSettingsAsync(settings).AsTask().GetAwaiter().GetResult().Succeeded);
    File.WriteAllText(fixture.SettingsPath,"{corrupt",new UTF8Encoding(false));
    var fallback = fixture.Gateway();
    var loaded = fallback.GetSettingsAsync().AsTask().GetAwaiter().GetResult();
    Check.Equal(ExtractionIntensity.Balanced,loaded.ExtractionIntensity); Check.True(File.Exists(fixture.SettingsPath));
    var component = fallback.GetHealthAsync(false).AsTask().GetAwaiter().GetResult().Components.Single(item=>item.Key=="settings");
    Check.Equal(ProductHealthLevel.Yellow,component.Level); Check.Contains("安全默认值",component.StatusZhCn);
});

suite.Add("E66_WindowsIdleTickArithmeticHandlesSignBoundaryAndWrap", () =>
{
    Check.Equal((uint)8192, WindowsLastUserInputSource.ElapsedMilliseconds(0x80001000u, 0x7ffff000u));
    Check.Equal((uint)5000, WindowsLastUserInputSource.ElapsedMilliseconds(1000u, uint.MaxValue - 3999u));
});

suite.Add("E67_IdleProgressPollingPhysicalResetAndRestart", () =>
{
    var now = new DateTime(2026, 8, 26, 0, 0, 0, DateTimeKind.Utc);
    var source = new FakeLastUserInputSource();
    var settings = new ProductSettings(3, "C:\\data", false, ExtractionPolicyMode.IdleOnly, 25, 15, [], ExtractionIntensity.Custom, 5, 35, 55, 30, 10, 2, 85, false, 250);
    var detector = new WindowsWorkloadDetector(() => settings, source, () => now);
    ExtractionResourceSnapshot snapshot = detector.Observe(10);
    for (var second = 1; second <= 10; second++)
    {
        source.IdleTime = TimeSpan.FromSeconds(second);
        now = now.AddSeconds(1);
        snapshot = detector.Observe(10);
        Check.True(snapshot.UserIdleSeconds >= second);
        _ = new UserPriorityResourcePolicy(() => settings, () => now).Describe(snapshot);
    }
    Check.True(snapshot.UserIdleSeconds >= 10);

    source.IdleTime = TimeSpan.Zero;
    now = now.AddSeconds(1);
    snapshot = detector.Observe(10);
    Check.True(snapshot.UserIdleSeconds < 1);

    source.IdleTime = TimeSpan.FromSeconds(2);
    var restarted = new WindowsWorkloadDetector(() => settings, source, () => now);
    snapshot = restarted.Observe(10);
    Check.True(snapshot.UserIdleSeconds >= 2 && snapshot.UserIdleSeconds < 3);
});

suite.Add("E68_IdleSourceFailureIsExplicitAndFailsClosed", () =>
{
    var settings = new ProductSettings(3, "C:\\data", false, ExtractionPolicyMode.IdleOnly, 25, 15, [], ExtractionIntensity.Custom, 5, 35, 55, 30, 10, 2, 85, false, 250);
    var detector = new WindowsWorkloadDetector(() => settings, new FakeLastUserInputSource { Available = false });
    var snapshot = detector.Observe(0);
    Check.False(snapshot.UserIdleSourceAvailable);
    var policy = new UserPriorityResourcePolicy(() => settings);
    Check.Equal("EXTRACTION_IDLE_SOURCE_UNAVAILABLE", policy.Evaluate(snapshot).ErrorCode!);
    var idle = policy.Describe(snapshot).Conditions.Single(item => item.Key == "idle");
    Check.Equal("无法读取", idle.CurrentZhCn); Check.False(idle.Satisfied);
});

suite.Add("E69_IdleThresholdStartsStabilityAndBecomesEligible", () =>
{
    var now = new DateTime(2026, 8, 26, 0, 0, 0, DateTimeKind.Utc);
    var settings = new ProductSettings(3, "C:\\data", false, ExtractionPolicyMode.IdleOnly, 25, 15, [], ExtractionIntensity.Custom, 5, 35, 55, 30, 10, 2, 85, false, 250);
    var policy = new UserPriorityResourcePolicy(() => settings, () => now);
    var snapshot = new ExtractionResourceSnapshot(20, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue, true, false, 10, new HashSet<string>(), 299, 30, true);
    Check.Equal("EXTRACTION_USER_ACTIVE", policy.Evaluate(snapshot).ErrorCode!);
    snapshot = snapshot with { UserActive = false, UserIdleSeconds = 300 };
    Check.Equal("EXTRACTION_START_STABILIZING", policy.Evaluate(snapshot).ErrorCode!);
    now = now.AddSeconds(29); Check.Equal("EXTRACTION_START_STABILIZING", policy.Evaluate(snapshot).ErrorCode!);
    now = now.AddSeconds(1); Check.True(policy.Evaluate(snapshot).MayRun);
});

suite.Add("E70_SettingsChangeRecalculatesStabilityWithoutChangingIdle", () =>
{
    var now = new DateTime(2026, 8, 26, 0, 0, 0, DateTimeKind.Utc);
    var settings = new ProductSettings(3, "C:\\data", false, ExtractionPolicyMode.IdleOnly, 25, 15, [], ExtractionIntensity.Custom, 5, 35, 55, 30, 10, 2, 85, false, 250);
    var policy = new UserPriorityResourcePolicy(() => settings, () => now);
    var snapshot = new ExtractionResourceSnapshot(20, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue, false, false, 10, new HashSet<string>(), 600, 30, true);
    Check.Equal("EXTRACTION_START_STABILIZING", policy.Evaluate(snapshot).ErrorCode!);
    now = now.AddSeconds(30); Check.True(policy.Evaluate(snapshot).MayRun);
    settings = settings with { CpuStartThresholdPercent = 34 };
    Check.Equal("EXTRACTION_START_STABILIZING", policy.Evaluate(snapshot).ErrorCode!);
    Check.Equal(600d, snapshot.UserIdleSeconds);
    now = now.AddSeconds(30); Check.True(policy.Evaluate(snapshot).MayRun);
});

suite.Add("E71_HealthPageRefreshesIdleReadOnlyAndRecordsThirtySeconds", () =>
{
    var root = FindRepositoryRoot(AppContext.BaseDirectory);
    var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Library", "MainWindow.cs"));
    Check.Contains("DispatcherTimer", main); Check.Contains("TimeSpan.FromSeconds(1)", main);
    Check.Contains("RefreshHealthConditionsAsync", main); Check.Contains("GetExtractionControlAsync(cancellation.Token)", main);
    Check.Contains("30 秒无输入观察已完成", main); Check.Contains("每秒只读刷新", main);
    Check.Contains("StopHealthAutoRefresh", main); Check.False(main.Contains("MarkUserActive", StringComparison.Ordinal));
    var gateway = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Gateway", "AIMemoryLibraryGateway.cs"));
    Check.False(gateway.Contains("MarkUserActive", StringComparison.Ordinal));
});
suite.Add("E72_SharedStabilityTimerAdvancesAndRestartClearsStaleValue", () =>
{
    using var fixture = SearchFixture.Create();
    var store = new FileExtractionControlStore(fixture.MemoryRoot);
    var started = new DateTime(2026, 8, 26, 0, 0, 0, DateTimeKind.Utc);
    store.Save(new ExtractionControlState(1, ExtractionUserMode.Auto, ExtractionRuntimeState.BlockedByResource, null, "EXTRACTION_START_STABILIZING", started));
    var now = started.AddSeconds(10);
    var settings = new ProductSettings(3, fixture.TruthRoot, false, ExtractionPolicyMode.IdleOnly, 25, 15, [], ExtractionIntensity.Custom, 5, 35, 55, 30, 10, 2, 85, false, 250);
    var policy = new UserPriorityResourcePolicy(() => settings, () => now);
    var ready = new ExtractionResourceSnapshot(20, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue, false, false, 10, new HashSet<string>(), 600, 30, true);
    var tenSeconds = policy.Describe(ready, store.Load().StartConditionSinceUtc).Conditions.Single(item => item.Key == "start-duration");
    Check.Contains("10", tenSeconds.CurrentZhCn); Check.False(tenSeconds.Satisfied);
    now = started.AddSeconds(30);
    Check.True(policy.Describe(ready, store.Load().StartConditionSinceUtc).Conditions.Single(item => item.Key == "start-duration").Satisfied);

    _ = fixture.Gateway();
    Check.Equal(started, store.Load().StartConditionSinceUtc!.Value);
    _ = fixture.Gateway(resetAutoStabilityOnStartup: true);
    Check.True(store.Load().StartConditionSinceUtc is null);
});

suite.Add("E73_LegacyControlStateHashRemainsReadable", () =>
{
    using var temp = new TemporaryDirectory();
    var memoryRoot = Path.Combine(temp.Path, "memory");
    var controlRoot = Path.Combine(memoryRoot, "control");
    Directory.CreateDirectory(controlRoot);
    const string stateJson = "{\"schemaVersion\":1,\"userMode\":0,\"runtimeState\":0,\"activeWorkId\":null,\"errorCode\":null}";
    var hash = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stateJson))).ToLowerInvariant();
    var envelope = "{\"schemaVersion\":1,\"state\":" + stateJson + ",\"contentHash\":\"" + hash + "\"}";
    File.WriteAllText(Path.Combine(controlRoot, "extraction-state-v1.json"), envelope, new UTF8Encoding(false));
    var loaded = new FileExtractionControlStore(memoryRoot).Load();
    Check.Equal(ExtractionRuntimeState.Idle, loaded.RuntimeState); Check.True(loaded.StartConditionSinceUtc is null);
});
suite.Add("E74_LightLoadModeAllowsActiveUserUnderLowLoad", () =>
{
    var settings = new ProductSettings(3, "C:\\data", false, ExtractionPolicyMode.LightLoad, 25, 15, [],
        ExtractionIntensity.Custom, 5, 35, 55, 0, 0, 2, 85, false, 250, 7);
    var policy = new UserPriorityResourcePolicy(() => settings);
    var active = new ExtractionResourceSnapshot(20, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue,
        true, false, 100, new HashSet<string>(), 0, 0, true);
    var decision = policy.Evaluate(active);
    Check.True(decision.MayRun); Check.Contains("使用电脑", decision.ChineseReason);
    var status = policy.Describe(active);
    Check.True(status.Conditions.Single(item => item.Key == "idle").Satisfied);
    Check.Contains("较小批次", status.Conditions.Single(item => item.Key == "idle").ExplanationZhCn);
});

suite.Add("E75_LightLoadInputDoesNotContinuouslyBlock", () =>
{
    var now = new DateTime(2026, 8, 26, 0, 0, 0, DateTimeKind.Utc);
    var settings = new ProductSettings(3, "C:\\data", false, ExtractionPolicyMode.LightLoad, 25, 15, [],
        ExtractionIntensity.Custom, 5, 35, 55, 10, 0, 2, 85, false, 250, 5);
    var policy = new UserPriorityResourcePolicy(() => settings, () => now);
    var active = new ExtractionResourceSnapshot(10, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue,
        true, false, 10, new HashSet<string>(), 0, 0, true);
    Check.Equal("EXTRACTION_START_STABILIZING", policy.Evaluate(active).ErrorCode!);
    for (var second = 1; second <= 10; second++)
    {
        now = now.AddSeconds(1);
        Check.False(policy.Evaluate(active with { UserIdleSeconds = 0 }).ErrorCode == "EXTRACTION_USER_ACTIVE");
    }
    Check.True(policy.Evaluate(active).MayRun);
});

suite.Add("E76_HeavyWorkloadPausesLightLoadMode", () =>
{
    var settings = new ProductSettings(3, "C:\\data", false, ExtractionPolicyMode.LightLoad, 25, 15, ["UnrealEditor"],
        ExtractionIntensity.Custom, 5, 35, 55, 0, 0, 2, 85, true, 250, 5);
    var policy = new UserPriorityResourcePolicy(() => settings);
    var snapshot = new ExtractionResourceSnapshot(10, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue,
        true, false, 10, new HashSet<string> { "UnrealEditor" }, 0, 0, true);
    Check.Equal("EXTRACTION_HEAVY_PROCESS", policy.Evaluate(snapshot).ErrorCode!);
    Check.Equal("EXTRACTION_HEAVY_PROCESS", policy.EvaluateWhileRunning(snapshot).ErrorCode!);
    Check.Contains("UnrealEditor", policy.Describe(snapshot).Conditions.Single(item => item.Key == "heavy-process").CurrentZhCn);
});

suite.Add("E77_IdleOnlyAndManualOnlyRetainStrictSemantics", () =>
{
    var settings = new ProductSettings(3, "C:\\data", false, ExtractionPolicyMode.IdleOnly, 25, 15, [],
        ExtractionIntensity.Custom, 5, 35, 55, 0, 0, 2, 85, false, 250, 5);
    var active = new ExtractionResourceSnapshot(10, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue,
        true, false, 10, new HashSet<string>(), 0, 0, true);
    var policy = new UserPriorityResourcePolicy(() => settings);
    Check.Equal("EXTRACTION_USER_ACTIVE", policy.Evaluate(active).ErrorCode!);
    settings = settings with { ExtractionPolicy = ExtractionPolicyMode.ManualOnly };
    Check.Equal("EXTRACTION_MANUAL_ONLY", policy.Evaluate(active with { UserActive = false, UserIdleSeconds = 600 }).ErrorCode!);
});

suite.Add("E78_AdaptiveBatchPlannerBoundsActiveUserWork", () =>
{
    var settings = new ProductSettings(3, "C:\\data", false, ExtractionPolicyMode.LightLoad, 25, 15, [],
        ExtractionIntensity.Custom, 5, 35, 55, 0, 0, 2, 85, false, 250, 7);
    var active = new ExtractionResourceSnapshot(10, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue,
        true, false, 10, new HashSet<string>(), 0, 0, true);
    var activePlan = AdaptiveExtractionPlanner.Select(settings, active);
    Check.Equal(7, activePlan.MaximumItems); Check.True(activePlan.UseLowProcessPriority);
    var idlePlan = AdaptiveExtractionPlanner.Select(settings, active with { UserActive = false, UserIdleSeconds = 600 });
    Check.Equal(25, idlePlan.MaximumItems); Check.False(idlePlan.UseLowProcessPriority);
});

suite.Add("E79_LightLoadModeAndBatchPersistAcrossRestart", () =>
{
    using var fixture = SearchFixture.Create();
    var gateway = fixture.Gateway();
    var settings = gateway.GetSettingsAsync().AsTask().GetAwaiter().GetResult();
    Check.Equal(ExtractionPolicyMode.LightLoad, settings.ExtractionPolicy); Check.Equal(5, settings.ActiveUserBatchSize);
    var changed = settings with { ExtractionPolicy = ExtractionPolicyMode.LightLoad, ActiveUserBatchSize = 7, ExtractionBatchSize = 31 };
    Check.True(gateway.SaveSettingsAsync(changed).AsTask().GetAwaiter().GetResult().Succeeded);
    var restarted = fixture.Gateway().GetSettingsAsync().AsTask().GetAwaiter().GetResult();
    Check.Equal(ProductSettingsDefaults.CurrentSchemaVersion, restarted.SchemaVersion); Check.Equal(ExtractionPolicyMode.LightLoad, restarted.ExtractionPolicy);
    Check.Equal(7, restarted.ActiveUserBatchSize); Check.Equal(31, restarted.ExtractionBatchSize);
});

suite.Add("E80_SettingsSchemaV2MigratesAutomaticModeToLightLoad", () =>
{
    using var fixture = SearchFixture.Create();
    var legacy = new
    {
        SchemaVersion = 2, DataRoot = fixture.TruthRoot, StartupEnabled = true,
        ExtractionPolicy = ExtractionPolicyMode.IdleOnly, ExtractionBatchSize = 21, ExtractionPauseSeconds = 19,
        HeavyProcessNames = new[] { "LegacyHeavy.exe" }, ExtractionIntensity = ExtractionIntensity.Custom,
        UserIdleMinutes = 8, CpuStartThresholdPercent = 32, CpuPauseThresholdPercent = 60,
        StartConditionDurationSeconds = 12, PauseConditionDurationSeconds = 7,
        MinimumAvailableMemoryGb = 3.0, MaximumMemoryPressurePercent = 80,
        DetectHeavyProcesses = true, ManualRunItemBudget = 125
    };
    var options = new JsonSerializerOptions { WriteIndented = true };
    var serialized = JsonSerializer.Serialize(legacy, options);
    var hash = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized))).ToLowerInvariant();
    var envelope = new { SchemaVersion = 2, Settings = legacy, ContentHash = hash };
    File.WriteAllText(fixture.SettingsPath, JsonSerializer.Serialize(envelope, options) + Environment.NewLine, new UTF8Encoding(false));
    var migrated = fixture.Gateway().GetSettingsAsync().AsTask().GetAwaiter().GetResult();
    Check.Equal(ProductSettingsDefaults.CurrentSchemaVersion, migrated.SchemaVersion); Check.Equal(ExtractionPolicyMode.LightLoad, migrated.ExtractionPolicy);
    Check.Equal(21, migrated.ExtractionBatchSize); Check.Equal(5, migrated.ActiveUserBatchSize);
    Check.Equal(8, migrated.UserIdleMinutes); Check.Equal(125, migrated.ManualRunItemBudget);
});

suite.Add("E81_AutoMaintenanceUsesBoundedActiveBatch", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(30);
    var activeSnapshot = new ExtractionResourceSnapshot(10, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue,
        true, false, 30, new HashSet<string>(), 0, 0, true);
    var gateway = fixture.Gateway(new FixedWorkloadDetector(activeSnapshot));
    var settings = gateway.GetSettingsAsync().AsTask().GetAwaiter().GetResult() with
    {
        ExtractionPolicy = ExtractionPolicyMode.LightLoad,
        ExtractionIntensity = ExtractionIntensity.Custom,
        ActiveUserBatchSize = 5,
        ExtractionBatchSize = 25,
        StartConditionDurationSeconds = 0,
        PauseConditionDurationSeconds = 0,
        CpuStartThresholdPercent = 95,
        CpuPauseThresholdPercent = 100,
        MinimumAvailableMemoryGb = 0.25,
        MaximumMemoryPressurePercent = 99,
        DetectHeavyProcesses = false
    };
    Check.True(gateway.SaveSettingsAsync(settings).AsTask().GetAwaiter().GetResult().Succeeded);
    var cycle = gateway.RunMaintenanceCycleAsync(false, true).GetAwaiter().GetResult();
    Check.True(cycle.Succeeded); Check.Equal(5, cycle.Processed);
    var control = gateway.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    Check.Equal(25, control.PendingCount);
});

suite.Add("E82_GuiExposesThreeChineseModesAndAdaptiveBatches", () =>
{
    var root = FindRepositoryRoot(AppContext.BaseDirectory);
    var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Library", "MainWindow.cs"));
    foreach (var text in new[] { "轻负载时自动整理（默认）", "仅系统空闲时整理", "仅手动整理", "使用电脑时每批检查条数", "系统空闲时每批检查条数" })
        Check.Contains(text, main);
    Check.Contains("ExtractionPolicy = selectedPolicy", main); Check.Contains("ActiveUserBatchSize = activeBatchValue", main);
    var gateway = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Gateway", "AIMemoryLibraryGateway.cs"));
    Check.Contains("AdaptiveExtractionPlanner.Select(settings, snapshot)", gateway);
    Check.False(gateway.Contains("ProcessPriorityClass.BelowNormal", StringComparison.Ordinal));
});

suite.Add("E83_MemoryCoreHasNoWindowsWorkloadPolicyDependency", () =>
{
    var root = FindRepositoryRoot(AppContext.BaseDirectory);
    var project = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.MemoryCore", "AIMemoryAgent.MemoryCore.csproj"));
    Check.False(project.Contains("AIMemoryAgent.Gateway", StringComparison.Ordinal));
    foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "src", "AIMemoryAgent.MemoryCore"), "*.cs", SearchOption.AllDirectories))
    {
        var source = File.ReadAllText(path);
        Check.False(source.Contains("WindowsWorkloadDetector", StringComparison.Ordinal));
        Check.False(source.Contains("ExtractionPolicyMode", StringComparison.Ordinal));
    }
});
suite.Add("E84_ManualRunPauseModeKeepsStopControl", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(120);
    var detector = new FixedWorkloadDetector(new ExtractionResourceSnapshot(5, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue, true, false, 120, new HashSet<string>(), 0, 0, true));
    var gateway = fixture.Gateway(detector, candidateExtractor: new SlowNoCandidateExtractor(5));
    var settings = gateway.GetSettingsAsync().AsTask().GetAwaiter().GetResult() with { ManualRunItemBudget = 100, ExtractionBatchSize = 25 };
    Check.True(gateway.SaveSettingsAsync(settings).AsTask().GetAwaiter().GetResult().Succeeded);
    var client = gateway;
    var runTask = client.RunExtractionNowAsync(25).AsTask();
    Check.True(WaitUntil(() => client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun?.Scanned >= 25));
    Check.True(client.PauseExtractionAsync().AsTask().GetAwaiter().GetResult().Succeeded);
    var paused = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    Check.True(paused.IsPaused); Check.True(paused.CanStopManual); Check.True(paused.ManualRun!.IsActive);
    Check.True(client.StopExtractionNowAsync().AsTask().GetAwaiter().GetResult().Succeeded);
    var result = runTask.GetAwaiter().GetResult();
    Check.True(result.Succeeded); Check.Equal("手动整理已停止", result.TitleZhCn);
    var terminal = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    Check.True(terminal.IsPaused); Check.False(terminal.CanStopManual); Check.False(terminal.ManualRun!.IsActive);
});



suite.Add("E86_ManualTargetFrozenWhileNewPendingIsCountedSeparately", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(100);
    var detector = new FixedWorkloadDetector(new ExtractionResourceSnapshot(5, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue, true, false, 100, new HashSet<string>(), 0, 0, true));
    var gateway = fixture.Gateway(detector, candidateExtractor: new SlowNoCandidateExtractor(12));
    var settings = gateway.GetSettingsAsync().AsTask().GetAwaiter().GetResult() with { ManualRunItemBudget = 100, ExtractionBatchSize = 25 };
    gateway.SaveSettingsAsync(settings).AsTask().GetAwaiter().GetResult();
    var client = gateway;
    var runTask = client.RunExtractionNowAsync(25).AsTask();
    Check.True(WaitUntil(() => client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun?.Scanned >= 25));
    var frozen = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun!.TargetAtStart;
    fixture.AppendConversation("conv-during-run", 20);
    gateway.RunMaintenanceCycleAsync(false, false).GetAwaiter().GetResult();
    Check.True(WaitUntil(() => client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun?.DuringRunAdded >= 20));
    var after = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun!;
    Check.Equal(frozen, after.TargetAtStart); Check.True(after.DuringRunAdded >= 20);
    runTask.GetAwaiter().GetResult();
});

suite.Add("E87_ManualProgressIsMonotonicAndCrossesThreeBatches", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(90);
    var detector = new FixedWorkloadDetector(new ExtractionResourceSnapshot(5, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue, true, false, 90, new HashSet<string>(), 0, 0, true));
    var gateway = fixture.Gateway(detector, candidateExtractor: new SlowNoCandidateExtractor(4));
    var settings = gateway.GetSettingsAsync().AsTask().GetAwaiter().GetResult() with { ManualRunItemBudget = 75, ExtractionBatchSize = 25 };
    gateway.SaveSettingsAsync(settings).AsTask().GetAwaiter().GetResult();
    var client = gateway;
    var runTask = client.RunExtractionNowAsync(25).AsTask();
    var samples = new List<int>();
    while (!runTask.IsCompleted)
    {
        var value = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun?.DurableCompleted ?? 0;
        samples.Add(value); Thread.Sleep(15);
    }
    var result = runTask.GetAwaiter().GetResult();
    Check.True(samples.Zip(samples.Skip(1)).All(pair => pair.First <= pair.Second));
    Check.Equal(75, result.ExtractionBatch!.Scanned); Check.Equal(75, result.ExtractionBatch.DurableCompleted);
    Check.True(client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun!.CurrentBatch >= 3);
});

suite.Add("E88_RealtimeRefreshUsesLightControlPathOnly", () =>
{
    var root = FindRepositoryRoot(AppContext.BaseDirectory);
    var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Library", "MainWindow.cs"));
    var start = main.IndexOf("private async Task RefreshHealthConditionsAsync", StringComparison.Ordinal);
    var end = main.IndexOf("private void RenderExtractionConditions", start, StringComparison.Ordinal);
    var refresh = main[start..end];
    Check.Contains("GetExtractionControlAsync", refresh); Check.False(refresh.Contains("GetHealthAsync", StringComparison.Ordinal));
    Check.Contains("TimeSpan.FromSeconds(1)", main); Check.Contains("停止本轮整理", main); Check.Contains("ProgressBar", main);
    var policy = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Gateway", "WindowsResourcePolicy.cs"));
    Check.Contains("TimeSpan.FromSeconds(5)", policy);
});

suite.Add("E89_GuiSeparatesManualAndAutomaticSemantics", () =>
{
    var root = FindRepositoryRoot(AppContext.BaseDirectory);
    var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Library", "MainWindow.cs"));
    foreach (var text in new[] { "手动整理：", "自动整理模式：", "暂停自动整理", "停止本轮整理", "期间新增待整理", "待整理：{control.PendingCount:N0} 条（实时）" }) Check.Contains(text, main);
    Check.Contains("control.CanStopManual", main); Check.Contains("ExtractionModeProjection.UserModeZhCn(control)", main);
    Check.False(main.Contains("自动整理：正在立即整理", StringComparison.Ordinal));
});

suite.Add("E90_RealtimeControlPollingIsBounded", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(300);
    var detector = new FixedWorkloadDetector(new ExtractionResourceSnapshot(5, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue, true, false, 300, new HashSet<string>(), 0, 0, true));
    var client = fixture.Gateway(detector);
    var watch = System.Diagnostics.Stopwatch.StartNew();
    for (var index = 0; index < 100; index++) _ = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    watch.Stop();
    Check.True(watch.Elapsed < TimeSpan.FromSeconds(3));
});

suite.Add("E91_ControlStoreAtomicUpdatePreservesManualRuntime", () =>
{
    using var temp = new TemporaryDirectory();
    var first = new FileExtractionControlStore(temp.Path);
    var second = new FileExtractionControlStore(temp.Path);
    first.Save(new ExtractionControlState(1, ExtractionUserMode.Auto, ExtractionRuntimeState.RunningManual, "work", null));
    second.Update(state => state with { UserMode = ExtractionUserMode.Paused });
    first.Update(state => state with { ActiveWorkId = "work-2" });
    var final = second.Load();
    Check.Equal(ExtractionUserMode.Paused, final.UserMode); Check.Equal(ExtractionRuntimeState.RunningManual, final.RuntimeState);
    Check.Equal("work-2", final.ActiveWorkId!);
});






















suite.Add("E104_AutoCyclePublishesDurableCountersWithoutGlobalPercentage", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(12);
    var activeSnapshot = new ExtractionResourceSnapshot(10, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue,
        true, false, 12, new HashSet<string>(), 0, 0, true);
    var gateway = fixture.Gateway(new FixedWorkloadDetector(activeSnapshot));
    var settings = gateway.GetSettingsAsync().AsTask().GetAwaiter().GetResult() with
    {
        ExtractionPolicy = ExtractionPolicyMode.LightLoad,
        ExtractionIntensity = ExtractionIntensity.Custom,
        ActiveUserBatchSize = 5,
        ExtractionBatchSize = 25,
        StartConditionDurationSeconds = 0,
        PauseConditionDurationSeconds = 0,
        CpuStartThresholdPercent = 95,
        CpuPauseThresholdPercent = 100,
        MinimumAvailableMemoryGb = 0.25,
        MaximumMemoryPressurePercent = 99,
        DetectHeavyProcesses = false
    };
    Check.True(gateway.SaveSettingsAsync(settings).AsTask().GetAwaiter().GetResult().Succeeded);

    var cycle = gateway.RunMaintenanceCycleAsync(false, true).GetAwaiter().GetResult();
    var control = gateway.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    var auto = control.AutoProgress ?? throw new InvalidOperationException("Auto progress missing.");

    Check.True(cycle.Succeeded);
    Check.Equal(5, cycle.Processed);
    Check.Equal(5, auto.DurableCompleted);
    Check.Equal(5, auto.Scanned);
    Check.Equal(12, auto.PendingAtStart);
    Check.Equal(7, auto.PendingAfter);
    Check.Equal(7, control.PendingCount);
    Check.False(auto.IsActive);
});















suite.Add("E114_StartupHealthReportsAuthoritativeStateAndMismatch", () =>
{
    using var fixture = SearchFixture.Create();
    var registrar = new StubStartupRegistrar(new(false, false, "无法读取", "STARTUP_QUERY_FAILED",
        StartupRegistrationState.Unknown, false));
    var gateway = fixture.Gateway(null, startupRegistrar: registrar);
    var unknown = gateway.GetHealthAsync().AsTask().GetAwaiter().GetResult().Components.Single(item => item.Key == "startup");
    Check.Equal(ProductHealthLevel.Yellow, unknown.Level);
    Check.Equal("STARTUP_QUERY_FAILED", unknown.ErrorCode!);

    registrar.View = new(true, true, "已由系统策略启用", "STARTUP_ENABLED_BY_POLICY",
        StartupRegistrationState.EnabledByPolicy, false);
    var forced = gateway.GetHealthAsync().AsTask().GetAwaiter().GetResult().Components.Single(item => item.Key == "startup");
    Check.Equal(ProductHealthLevel.Yellow, forced.Level);
    Check.Equal("STARTUP_ENABLED_BY_POLICY", forced.ErrorCode!);
    Check.Contains("系统策略启用", forced.ExplanationZhCn);

    var settings = gateway.GetSettingsAsync().AsTask().GetAwaiter().GetResult();
    Check.True(gateway.SaveSettingsAsync(settings with { StartupEnabled = true }).AsTask().GetAwaiter().GetResult().Succeeded);
    var aligned = gateway.GetHealthAsync().AsTask().GetAwaiter().GetResult().Components.Single(item => item.Key == "startup");
    Check.Equal(ProductHealthLevel.Green, aligned.Level);
    Check.True(aligned.ErrorCode is null);

    registrar.View = new(false, false, "未启用", null, StartupRegistrationState.Disabled);
    var missing = gateway.GetHealthAsync().AsTask().GetAwaiter().GetResult().Components.Single(item => item.Key == "startup");
    Check.Equal("STARTUP_MISSING", missing.ErrorCode!);

    registrar.View = new(false, true, "已被用户禁用", "STARTUP_DISABLED_BY_USER",
        StartupRegistrationState.DisabledByUser, false);
    var disabled = gateway.GetHealthAsync().AsTask().GetAwaiter().GetResult().Components.Single(item => item.Key == "startup");
    Check.Equal(ProductHealthLevel.Yellow, disabled.Level);
    Check.Equal("STARTUP_DISABLED_BY_USER", disabled.ErrorCode!);
    Check.Contains("系统设置中禁用", disabled.ExplanationZhCn);
});





suite.Add("RunRegistrationReadsStartupApprovedAndPreservesSystemDisable", () =>
{
    using var temp = new TemporaryDirectory();
    var executable = Path.Combine(temp.Path, "Synthetic application.exe");
    File.WriteAllText(executable, "synthetic executable path");
    string? command = null;
    byte[]? approval = null;
    var writes = 0;
    var registrar = new RunStartupRegistrar(executable, true, () => command, () => approval,
        value => { command = value; writes++; });
    Check.False(registrar.QueryAsync().GetAwaiter().GetResult().Registered);
    Check.True(registrar.ApplyAsync(true).GetAwaiter().GetResult().Enabled);
    Check.Equal($"\"{executable}\" --minimized", command!);
    approval = [2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    Check.True(registrar.QueryAsync().GetAwaiter().GetResult().Enabled);
    approval[0] = 3;
    var disabled = registrar.QueryAsync().GetAwaiter().GetResult();
    Check.Equal(StartupRegistrationState.DisabledByUser, disabled.State);
    Check.Equal("已被系统禁用", disabled.StatusZhCn);
    Check.True(disabled.Registered);
    Check.False(disabled.Enabled);
    Check.False(registrar.ApplyAsync(true).GetAwaiter().GetResult().CanChange);
    Check.False(registrar.ApplyAsync(false).GetAwaiter().GetResult().CanChange);
    Check.Equal(1, writes);
});

suite.Add("NonDefaultLaunchCannotWriteRunRegistry", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var executable = Path.Combine(fixture.TruthRoot, "synthetic.exe");
    Directory.CreateDirectory(fixture.TruthRoot);
    File.WriteAllText(executable, "synthetic executable path");
    Check.True(RunStartupRegistrar.CanWriteForLaunch([], null));
    Check.True(RunStartupRegistrar.CanWriteForLaunch(["--minimized"], null));
    Check.False(RunStartupRegistrar.CanWriteForLaunch(["--codex-home", fixture.TruthRoot], null));
    foreach (var launch in new[] { (Args: new[] { "--data-root", fixture.TruthRoot }, EnvironmentRoot: (string?)null),
        (Args: Array.Empty<string>(), EnvironmentRoot: fixture.TruthRoot) })
    {
        var writes = 0;
        var registrar = new RunStartupRegistrar(executable, RunStartupRegistrar.CanWriteForLaunch(launch.Args, launch.EnvironmentRoot),
            () => null, () => null, _ => writes++);
        var gateway = fixture.Gateway(null, startupRegistrar: registrar);
        var result = gateway.SetStartupRegistrationAsync(true).GetAwaiter().GetResult();
        Check.False(result.Succeeded);
        Check.Equal("STARTUP_CUSTOM_LAUNCH_READ_ONLY", result.ErrorCode!);
        Check.Equal(0, writes);
    }
});

suite.Add("DataRootPrecedenceDoesNotUsePackageLocalState", () =>
{
    using var temp = new TemporaryDirectory();
    var envRoot = Path.Combine(temp.Path, "environment-root");
    var explicitRoot = Path.Combine(temp.Path, "explicit-root");
    var previous = Environment.GetEnvironmentVariable("AIMEMORY_DATA_ROOT");
    try
    {
        Environment.SetEnvironmentVariable("AIMEMORY_DATA_ROOT", envRoot);
        Check.Equal(envRoot, ProductPaths.Resolve().DataRoot);
        var resolved = ProductPaths.Resolve(explicitRoot, Path.Combine(temp.Path, "synthetic-settings.json"));
        Check.Equal(explicitRoot, resolved.DataRoot);
        Check.Equal(Path.Combine(explicitRoot, "raw"), resolved.RawRoot);
        Check.Equal(Path.Combine(explicitRoot, "memory", "control"), resolved.ControlRoot);
        Check.True(typeof(ProductPaths).GetMethod("TryGetPackagedLocalRoot") is null);
    }
    finally { Environment.SetEnvironmentVariable("AIMEMORY_DATA_ROOT", previous); }
});

suite.Add("ExplicitDataRootKeepsSettingsAndDefaultSourcesLocal", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var paths = ProductPaths.Resolve(fixture.TruthRoot);
    Check.Equal(Path.Combine(fixture.TruthRoot, "settings-v1.json"), paths.SettingsPath);

    var store = new ProductSettingsStore(paths.SettingsPath, paths.DataRoot);
    var defaults = store.Load();
    Check.Equal("", defaults.WebExportDirectory!);
    Check.Equal(fixture.VaultRoot, defaults.VaultRoot!);
    var syntheticWeb = Path.Combine(fixture.TruthRoot, "synthetic-web");
    store.Save(defaults with { WebExportDirectory = syntheticWeb });
    Check.True(File.Exists(paths.SettingsPath));
    Check.Equal(syntheticWeb, new ProductSettingsStore(paths.SettingsPath, paths.DataRoot).Load().WebExportDirectory!);

    var registrar = RunStartupRegistrar.ForLaunch(Path.Combine(fixture.TruthRoot, "synthetic.exe"),
        ["--data-root", fixture.TruthRoot], null);
    var startup = registrar.QueryAsync().GetAwaiter().GetResult();
    Check.False(startup.Registered);
    Check.False(startup.CanChange);
    Check.Equal("STARTUP_CUSTOM_LAUNCH_READ_ONLY", startup.ErrorCode!);
});

suite.Add("E115_BlankProductRootsFailBeforeResolvingCurrentDirectory", () =>
{
    Rejects<ArgumentException>(() => ProductPaths.Resolve(" "));
    Rejects<ArgumentException>(() => ProductPaths.Resolve(explicitSettingsPath: "\t"));

    var previous = Environment.GetEnvironmentVariable("AIMEMORY_DATA_ROOT");
    try
    {
        Environment.SetEnvironmentVariable("AIMEMORY_DATA_ROOT", "   ");
        Rejects<InvalidOperationException>(() => ProductPaths.Resolve());
    }
    finally { Environment.SetEnvironmentVariable("AIMEMORY_DATA_ROOT", previous); }
});

suite.Add("VaultSettingsDefaultLegacySchemaAndRejectLocalHotData", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var gateway = fixture.Gateway();
    var defaults = gateway.GetSettingsAsync().GetAwaiter().GetResult();
    Check.Equal(fixture.VaultRoot, defaults.VaultRoot!);

    var legacy = defaults with { SchemaVersion = 5, VaultRoot = null, WebExportDirectory = "", CloseToTray = false };
    var options = new JsonSerializerOptions { WriteIndented = true };
    var payload = JsonSerializer.Serialize(legacy, options);
    var hash = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    Directory.CreateDirectory(Path.GetDirectoryName(fixture.SettingsPath)!);
    File.WriteAllText(fixture.SettingsPath, JsonSerializer.Serialize(new { legacy.SchemaVersion, Settings = legacy, ContentHash = hash }, options));
    var upgraded = fixture.Gateway().GetSettingsAsync().GetAwaiter().GetResult();
    Check.Equal(ProductSettingsDefaults.CurrentSchemaVersion, upgraded.SchemaVersion);
    Check.Equal("", upgraded.WebExportDirectory!);
    Check.Equal(false, upgraded.CloseToTray!.Value);
    Check.Equal(fixture.VaultRoot, upgraded.VaultRoot!);
    var blocked = gateway.SaveSettingsAsync(defaults with { VaultRoot = Path.Combine(fixture.MemoryRoot, "other") }).GetAwaiter().GetResult();
    Check.False(blocked.Succeeded);
});

suite.Add("VaultExtractionWritesSourceContextToSelectedRoot", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    using var vaultFolder = new TemporaryDirectory();
    fixture.AppendConversation("vault-extract", 1, "我偏好在合成样本中使用蓝色提示框");
    var gateway = fixture.Gateway();
    var settings = gateway.GetSettingsAsync().GetAwaiter().GetResult();
    Check.True(gateway.SaveSettingsAsync(settings with { VaultRoot = vaultFolder.Path }).GetAwaiter().GetResult().Succeeded);
    Check.True(gateway.RunMaintenanceCycleAsync(false, false).GetAwaiter().GetResult().Succeeded);
    Check.True(gateway.RunExtractionNowAsync(10).GetAwaiter().GetResult().Succeeded);
    var store = new VaultMemoryStore(vaultFolder.Path, fixture.ControlRoot);
    var memory = store.ReadAll().Single();
    Check.Equal("Work", memory.Current.Source.Source);
    Check.Equal("本地 Work / Codex", memory.Current.Source.Label);
    Check.Contains("蓝色提示框", memory.Current.Source.Title);
    Check.Contains("蓝色提示框", memory.Current.Source.Excerpt);
    Check.False(Directory.Exists(fixture.VaultRoot));
    Check.Equal(vaultFolder.Path, fixture.Gateway().GetSettingsAsync().GetAwaiter().GetResult().VaultRoot!);
});

suite.Add("VaultRemoteChangesBecomeSearchableAndManualConflictCanMerge", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    using var otherControl = new TemporaryDirectory();
    var clock = new MutableModelClock(DateTimeOffset.UtcNow);
    var gateway = fixture.Gateway(null, vaultClock: clock);
    Check.True(gateway.RunMaintenanceCycleAsync(false, false).GetAwaiter().GetResult().Succeeded);
    var remote = new VaultMemoryStore(fixture.VaultRoot, otherControl.Path);
    var source = new MemorySourceContext("web-export-gemini", "Gemini 网页", "远端合成标题", "原话片段");
    var reference = new MemorySourceReference("web-gemini:synthetic", "msg-remote",
        "sha256:synthetic", ["rawref:test:remote:g1:0-99"]);
    var candidate = new MemoryCandidate(MemoryKind.Preference, "多机合成记忆", "none", 0.9, 8, false,
        DateTime.UtcNow, [reference], source);
    var id = MemoryEngine.MemoryIdentity(candidate);
    var left = remote.Append(new VaultRevision(id, candidate.Kind, "none", MemoryStatus.Active, MemoryRevisionOrigin.Manual,
        candidate.ObservedUtc, remote.MachineId, [], null, source, [reference], "多机合成记忆甲")).Revision;
    var right = remote.Append(left with { MachineId = "01234567000000000000000000000000", Statement = "多机合成记忆乙" }).Revision;
    Check.True(CorpusChangeMarker.Read(fixture.ControlRoot, "memory") is null);
    clock.Now = clock.Now.AddSeconds(60);
    Check.True(gateway.RunMaintenanceCycleAsync(false, false).GetAwaiter().GetResult().Succeeded);
    var hit = fixture.Search(Request("多机合成记忆", LibrarySearchMode.Exact)).Hits.Single();
    var request = new RecordRequest(hit.DocumentId);
    var record = gateway.OpenRecordAsync(request).GetAwaiter().GetResult();
    Check.Equal(new VaultSourceView(source.Label, source.Title, source.Excerpt, true), record.VaultSource!);
    Check.True(record.ConversationId is null);
    Check.Equal(2, record.ConflictChoices!.Count);
    var merged = gateway.ResolveMemoryConflictAsync(new MemoryConflictRequest(id, left.ContentHash,
        record.ConflictChoices.Select(choice => choice.ContentHash).ToArray())).GetAwaiter().GetResult();
    Check.True(merged.Succeeded);
    var current = remote.ReadMemory(id)!.Current;
    Check.True(current.ParentHashes.ToHashSet().SetEquals(new[] { VaultGraph.HexHash(left), VaultGraph.HexHash(right) }));
    var opened = gateway.OpenRecordAsync(request).GetAwaiter().GetResult();
    Check.Equal(left.Statement, opened.Body);
    Check.Equal(0, opened.ConflictChoices!.Count);
    Check.True(gateway.RunMaintenanceCycleAsync(false, false).GetAwaiter().GetResult().Succeeded);
    Check.Equal(1, fixture.Search(Request(left.Statement, LibrarySearchMode.Exact)).TotalCount);
});

suite.Add("VaultGatewayMigrationUsesCurrentDataRootAndReportsPendingSwap", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    using var destination = new TemporaryDirectory();
    var gateway = fixture.Gateway();
    var swap = Path.Combine(fixture.ControlRoot, "memory-swap-v1.json");
    var vault = Path.Combine(destination.Path, "vault");
    File.WriteAllText(swap, "synthetic pending swap");
    var blocked = gateway.MigrateMemoryAsync(vault).GetAwaiter().GetResult();
    Check.False(blocked.Succeeded);
    Check.Equal("MEMORY_V1_SWAP_PENDING", blocked.ErrorCode!);
    Check.Equal("synthetic pending swap", File.ReadAllText(swap));
    Check.False(Directory.Exists(vault));
    File.Delete(swap);
    var steps = new List<LibraryOperationProgress>();
    gateway.OperationProgressReported += steps.Add;
    var empty = gateway.MigrateMemoryAsync(vault).GetAwaiter().GetResult();
    Check.True(empty.Succeeded);
    Check.Contains("记忆 0 条", empty.ExplanationZhCn);
    Check.True(steps.Any(value => value.Key == LibraryOperationProgress.MemoryMigration && value.IsRunning && value.Total == 0));
    Check.True(steps[^1].Elapsed.HasValue);
    Check.Equal(fixture.VaultRoot, gateway.GetSettingsAsync().GetAwaiter().GetResult().VaultRoot!);
});

suite.Add("VaultSwitchReconcilesEmptyAndOriginalIndexBeforeSaveReturns", () =>
{
    using var fixture = SearchFixture.Create();
    var gateway = fixture.Gateway();
    var original = gateway.GetSettingsAsync().GetAwaiter().GetResult();
    var emptyRoot = Directory.CreateDirectory(Path.Combine(fixture.TruthRoot, "vault_test")).FullName;
    var request = Request("", LibrarySearchMode.Exact) with { ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.LongTermMemory } };
    var before = gateway.SearchAsync(request).GetAwaiter().GetResult();
    Check.Equal(2, before.TotalCount);

    var switched = gateway.SaveSettingsAsync(original with { VaultRoot = emptyRoot }).GetAwaiter().GetResult();
    Check.True(switched.Succeeded, switched.ErrorCode ?? switched.ExplanationZhCn);
    Check.Equal(0, gateway.SearchAsync(request).GetAwaiter().GetResult().TotalCount);
    Check.Equal(0, gateway.GetIndexStatusAsync().GetAwaiter().GetResult().IndexedMemories);

    var restored = gateway.SaveSettingsAsync(original).GetAwaiter().GetResult();
    Check.True(restored.Succeeded, restored.ErrorCode ?? restored.ExplanationZhCn);
    var after = gateway.SearchAsync(request).GetAwaiter().GetResult();
    Check.True(before.Hits.Select(hit => hit.DocumentId).SequenceEqual(after.Hits.Select(hit => hit.DocumentId)));
    Check.Equal(2, gateway.GetIndexStatusAsync().GetAwaiter().GetResult().IndexedMemories);
    Check.Equal(after.Hits[0].MemoryId!,
        gateway.OpenRecordAsync(new RecordRequest(after.Hits[0].DocumentId)).GetAwaiter().GetResult().MemoryId!);

    using var held = File.Open(Path.Combine(fixture.IndexRoot, "index-writer-v1.lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    var blocked = gateway.SaveSettingsAsync(original with { VaultRoot = emptyRoot }).GetAwaiter().GetResult();
    Check.False(blocked.Succeeded);
    Check.Equal("INDEX_BUSY", blocked.ErrorCode!);
    Check.Equal(original.VaultRoot!, gateway.GetSettingsAsync().GetAwaiter().GetResult().VaultRoot!);
    Check.Equal(2, gateway.SearchAsync(request).GetAwaiter().GetResult().TotalCount);
});

suite.Add("CodexConversationAndVaultMemoryShareSourceFacet", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    const string codexSource = "openai-local-work";
    fixture.AppendConversation("vault-source-facet", 1, "我偏好用合成竹灯验证来源筛选", codexSource);
    var gateway = fixture.Gateway();
    Check.True(gateway.RunExtractionNowAsync(10).GetAwaiter().GetResult().Succeeded);
    gateway.ReconcileIndexAsync().GetAwaiter().GetResult();
    var request = Request("合成竹灯", LibrarySearchMode.Exact);
    var result = gateway.SearchAsync(request).GetAwaiter().GetResult();
    Check.Equal(2, result.TotalCount);
    var facet = result.Facets.Sources.Single();
    Check.Equal(codexSource, facet.Key);
    Check.Equal("本地 Work / Codex", facet.DisplayName);
    Check.Equal(2, facet.Count);

    var store = new VaultMemoryStore(fixture.VaultRoot, fixture.ControlRoot);
    Check.Equal(codexSource, store.ReadAll().Single().Current.Source.Source);
    using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.IndexPath};Pooling=False"))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE documents SET source='openai-local' WHERE record_origin='memory';";
        Check.Equal(1, command.ExecuteNonQuery());
    }
    var historical = gateway.SearchAsync(request with { Sources = new HashSet<string> { codexSource } }).GetAwaiter().GetResult();
    Check.Equal(2, historical.TotalCount);
    Check.True(historical.Hits.All(hit => hit.Source == codexSource));
    Check.Equal(2, historical.Facets.Sources.Single().Count);
});

suite.Add("VaultSwitchWaitsForActiveExtraction", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    fixture.AppendConversation("vault-switch-wait", 1, "我偏好用合成风筝验证等待");
    using var started = new ManualResetEventSlim();
    using var allowFinish = new ManualResetEventSlim();
    var gateway = fixture.Gateway(null, candidateExtractor: new BlockingCandidateExtractor(started, allowFinish));
    var stages = new List<LibraryOperationProgress>();
    gateway.OperationProgressReported += value => { if (value.Key == LibraryOperationProgress.VaultSwitch) stages.Add(value); };
    var settings = gateway.GetSettingsAsync().GetAwaiter().GetResult();
    var target = Path.Combine(fixture.TruthRoot, "vault_test");
    var run = gateway.RunExtractionNowAsync(10).AsTask();
    Task<UserOperationResult>? save = null;
    try
    {
        Check.True(started.Wait(TimeSpan.FromSeconds(5)), "整理未进入合成阻塞点。");
        save = gateway.SaveSettingsAsync(settings with { VaultRoot = target }).AsTask();
        Check.False(save.Wait(TimeSpan.FromMilliseconds(250)), "切库在整理结束前已返回。");
        var waiting = gateway.GetOperationProgress().Single(value => value.Key == LibraryOperationProgress.VaultSwitch);
        Check.True(waiting.CanCancel && waiting.Total is null);
        Check.Contains("正在等待后台维护", waiting.StepZhCn);
    }
    finally
    {
        allowFinish.Set();
        Check.True(run.GetAwaiter().GetResult().Succeeded);
    }
    var switched = save!.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    Check.True(switched.Succeeded, switched.ErrorCode ?? switched.ExplanationZhCn);
    Check.Equal(target, gateway.GetSettingsAsync().GetAwaiter().GetResult().VaultRoot!);
    Check.Equal(1, new VaultMemoryStore(fixture.VaultRoot, fixture.ControlRoot).ReadAll().Count);
    Check.Equal(0, gateway.GetIndexStatusAsync().GetAwaiter().GetResult().IndexedMemories);
    Check.True(stages.Any(value => value.StepZhCn.Contains("正在重建", StringComparison.Ordinal) && !value.CanCancel));
    Check.True(stages.Where(value => value.IsRunning && value.Total.HasValue)
        .Select(value => (value.Processed, value.Total)).SequenceEqual([(0, 1), (1, 1)]));
    Check.True(stages[^1].Elapsed.HasValue);
});

suite.Add("ModelRecallUsesOrBm25AndRecentlyRejectedAcrossProjects", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var vault = new VaultMemoryStore(fixture.VaultRoot, fixture.ControlRoot);
    var engine = new MemoryEngine(vault);
    var source = new MemorySourceReference("synthetic-recall", "synthetic-m", "sha256:synthetic", []);
    var created = engine.RegisterCandidates([
        new MemoryCandidate(MemoryKind.Fact, "合成纸灯蓝色", "none", 0.9, 0, false, DateTime.UtcNow, [source]),
        new MemoryCandidate(MemoryKind.Fact, "copper wires", "elsewhere", 0.9, 0, false, DateTime.UtcNow, [source]),
        new MemoryCandidate(MemoryKind.Fact, "separate rejected cactus", "none", 0.9, 0, false, DateTime.UtcNow, [source])
    ]);
    engine.Reject(created[2].MemoryId);
    fixture.Rebuild();
    var recalled = fixture.Service.RecallMemoryIdsAsync("请记录合成纸灯的用法 copper unreachable").GetAwaiter().GetResult();
    Check.Equal(3, recalled.Count);
    Check.True(recalled.Take(2).ToHashSet().SetEquals(created.Take(2).Select(item => item.MemoryId)));
    Check.Equal(created[2].MemoryId, recalled[2]);
});


suite.Add("ModelResponsesAndLocalSchemaFallbackUseSeparateProtocols", () =>
{
    const string valid = """{"new":[],"old":[]}""";
    using var cloud = new ModelFakeServer(_ => new(200, ModelFakeServer.CloudReply(valid)));
    using var client = new System.Net.Http.HttpClient();
    var prompt = new ModelPrompt("固定提示", "合成新增内容");
    var responses = new OpenAiResponsesAdapter(client, new Uri(cloud.Address, "v1/responses"), "synthetic", "high", 300);
    var cloudReply = responses.SendAsync(prompt, "fake-r4-1234", default).GetAwaiter().GetResult();
    Check.Equal(ModelReplyKind.Completed, cloudReply.Reply.Kind);
    Check.Equal(new ModelUsage(50, 17, 23), cloudReply.Usage!);
    var sent = cloud.Requests.Single();
    Check.Equal("/v1/responses", sent.Path);
    Check.Equal("Bearer fake-r4-1234", sent.Authorization!);
    using (var json = JsonDocument.Parse(sent.Body))
    {
        var root = json.RootElement;
        Check.Equal("developer", root.GetProperty("input")[0].GetProperty("role").GetString()!);
        Check.Equal("固定提示", root.GetProperty("input")[0].GetProperty("content").GetString()!);
        Check.Equal("high", root.GetProperty("reasoning").GetProperty("effort").GetString()!);
        Check.Equal(300, root.GetProperty("max_output_tokens").GetInt32());
        var format = root.GetProperty("text").GetProperty("format");
        Check.True(format.GetProperty("strict").GetBoolean());
        Check.False(format.GetProperty("schema").GetProperty("additionalProperties").GetBoolean());
    }

    using var local = new ModelFakeServer(request =>
    {
        using var json = JsonDocument.Parse(request.Body);
        var format = json.RootElement.GetProperty("response_format").GetProperty("type").GetString();
        if (format == "json_schema") return new(400, """{"error":"invalid format: json schema is unsupported"}""");
        return new(200, JsonSerializer.Serialize(new
        {
            choices = new[] { new { finish_reason = "stop", message = new { content = "<think>草稿</think>\n```json\n" + valid + "\n```" } } }
        }));
    });
    var chat = new LocalChatAdapter(client, new Uri(local.Address, "v1/chat/completions"), "synthetic", 300);
    var localReply = chat.SendAsync(prompt, default).GetAwaiter().GetResult();
    Check.Equal(valid, localReply.Reply.Output!);
    Check.Equal(2, local.Requests.Length);
    Check.True(local.Requests.All(request => request.Path == "/v1/chat/completions" && request.Authorization is null
        && !request.Body.Contains("reasoning", StringComparison.Ordinal)));
});

suite.Add("ModelKeyIsEncryptedMaskedSeparatedAndClearable", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    using var isolated = SearchFixture.CreateEmpty();
    const string key = "fake-model-secret-synthetic-1234";
    var gateway = fixture.Gateway();
    Check.True(gateway.SetCloudApiKeyAsync(key).GetAwaiter().GetResult().Succeeded);
    Check.Equal(new CloudApiKeyStatus(true, "1234"), gateway.GetCloudApiKeyStatusAsync().GetAwaiter().GetResult());
    Check.False(isolated.Gateway().GetCloudApiKeyStatusAsync().GetAwaiter().GetResult().Configured);
    var settings = gateway.GetSettingsAsync().GetAwaiter().GetResult();
    Check.True(gateway.SaveSettingsAsync(settings).GetAwaiter().GetResult().Succeeded);
    var secretPath = Path.Combine(Path.GetDirectoryName(fixture.SettingsPath)!, "api-secret-v1.bin");
    Check.True(File.Exists(secretPath));
    Check.Equal(key, new ModelApiSecretStore(fixture.SettingsPath).Read()!);
    var literal = Encoding.UTF8.GetBytes(key);
    foreach (var root in new[] { fixture.TruthRoot, fixture.IndexRoot })
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            Check.Equal(-1, File.ReadAllBytes(path).AsSpan().IndexOf(literal));
    Check.True(gateway.ClearCloudApiKeyAsync().GetAwaiter().GetResult().Succeeded);
    Check.False(File.Exists(secretPath));
    Check.False(gateway.GetCloudApiKeyStatusAsync().GetAwaiter().GetResult().Configured);
});


suite.Add("ModelBudgetSerializesRequestsChargesUsageAndFailsClosed", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    using var server = new ModelFakeServer(_ => new(200, ModelFakeServer.CloudReply("invalid json")));
    using var client = new System.Net.Http.HttpClient();
    var ledger = new ModelCostLedger(fixture.ControlRoot);
    var prices = new CloudTokenPrices();
    var prompt = new ModelPrompt("合成系统指令", "合成内容");
    const int outputLimit = 200;
    var limit = ModelCostLedger.EstimateCost(prompt, outputLimit, prices);
    Check.Equal(0m, ledger.Read(limit).Spent);
    Check.False(File.Exists(Path.Combine(fixture.ControlRoot, "model-usage-v1.json")));
    var adapter = new OpenAiResponsesAdapter(client, new Uri(server.Address, "v1/responses"), "synthetic", "high", outputLimit);
    var cloud = ModelCalls.Cloud(ledger, adapter, "fake-ledger-1234", outputLimit, prices, limit);

    var replies = Task.WhenAll(cloud.CompleteAsync(prompt, default), cloud.CompleteAsync(prompt, default)).GetAwaiter().GetResult();
    Check.Equal(1, server.Requests.Length);
    Check.Equal(1, replies.Count(reply => reply.Code == "MODEL_BUDGET"));
    Check.Equal("invalid json", replies.Single(reply => reply.Kind == ModelReplyKind.Completed).Output!);
    Check.Equal((50 - 17) * 2m / 1_000_000 + 17 * .1m / 1_000_000 + 23 * 10m / 1_000_000, ledger.Read(limit).Spent);
    Check.Equal((272_001 - 10) * 4m / 1_000_000 + 10 * .2m / 1_000_000 + 3 * 15m / 1_000_000,
        ModelCostLedger.Cost(new ModelUsage(272_001, 10, 3), prices));

    File.WriteAllText(Path.Combine(fixture.ControlRoot, "model-usage-v1.json"), """{"version":1,"totals":{},"hash":"fake"}""");
    Check.Equal("MODEL_LEDGER_INVALID", cloud.CompleteAsync(prompt, default).GetAwaiter().GetResult().Code!);
    Check.Equal("MODEL_LEDGER_INVALID", ledger.Read(limit).ErrorCode!);
    Check.Equal(1, server.Requests.Length);
});

suite.Add("ModelBudgetFallbackUsesLocalSegmentAndHonorsAvoidance", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    using var cloudServer = new ModelFakeServer(_ => new(200, ModelFakeServer.CloudReply("""{"new":[],"old":[]}""")));
    using var localServer = new ModelFakeServer(_ => new(200, JsonSerializer.Serialize(new
    {
        choices = new[] { new { finish_reason = "stop", message = new { content = """{"new":[],"old":[]}""" } } }
    })));
    using var client = new System.Net.Http.HttpClient();
    var cloud = ModelCalls.Cloud(new ModelCostLedger(fixture.ControlRoot),
        new OpenAiResponsesAdapter(client, new Uri(cloudServer.Address, "v1/responses"), "cloud", "high", 200),
        "fake-budget-1234", 200, new CloudTokenPrices(), 0);
    var local = ModelCalls.Local(new LocalChatAdapter(client, new Uri(localServer.Address, "v1/chat/completions"), "local", 200));
    var baseSegment = new ModelSegment(new ModelConversation(new ModelConversationInfo("s", "none", "synthetic", DateTime.UtcNow),
        MemorySourceContext.Unknown, []), 0, 0, [], 0, 50000, false);
    var full = new PreparedModelSegment(baseSegment, new ModelPrompt("prompt", "full"), []);
    var small = new PreparedModelSegment(baseSegment with { TokenLimit = 6000 }, new ModelPrompt("prompt", "replanned"), []);
    var blocked = ModelCalls.CompleteAsync(cloud, full, local, _ => ValueTask.FromResult(small), () => false, default).GetAwaiter().GetResult();
    Check.Equal("MODEL_LOCAL_RESOURCE_WAIT", blocked.Reply.Code!);
    Check.Equal(0, localServer.Requests.Length);
    var allowed = ModelCalls.CompleteAsync(cloud, full, local, _ => ValueTask.FromResult(small), () => true, default).GetAwaiter().GetResult();
    Check.Equal(ModelReplyKind.Completed, allowed.Reply.Kind);
    Check.Equal(6000, allowed.Segment.Segment.TokenLimit);
    Check.Contains("replanned", localServer.Requests.Single().Body);
    Check.Equal(0, cloudServer.Requests.Length);
});

suite.Add("ModelRetriesRateLimitAndServerErrorsWithoutContentFailure", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var calls = 0;
    using var server = new ModelFakeServer(_ => (++calls) switch
    {
        1 => new ModelFakeResponse(429, "{}", 0),
        2 => new ModelFakeResponse(503, "{}", 0),
        _ => new ModelFakeResponse(200, ModelFakeServer.CloudReply("""{"new":[],"old":[]}"""))
    });
    using var client = new System.Net.Http.HttpClient();
    var ledger = new ModelCostLedger(fixture.ControlRoot);
    var cloud = ModelCalls.Cloud(ledger, new OpenAiResponsesAdapter(client, new Uri(server.Address, "v1/responses"),
        "synthetic", "high", 200), "fake-retry-1234", 200, new CloudTokenPrices(), 45);
    var reply = cloud.CompleteAsync(new ModelPrompt("test", "synthetic"), default).GetAwaiter().GetResult();
    Check.Equal(ModelReplyKind.Completed, reply.Kind);
    Check.Equal(3, server.Requests.Length);
    Check.Equal(ModelCostLedger.Cost(new ModelUsage(50, 17, 23), new CloudTokenPrices()), ledger.Read(45).Spent);
});


suite.Add("ModelSettingsMigrateAndEstimateDoesNotSendOrWrite", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    using var server = new ModelFakeServer(_ => new(200, ModelFakeServer.CloudReply("""{"new":[],"old":[]}""")));
    fixture.AppendConversation("model-estimate", 1, "这是一段只用于测算的合成益智灯对话，计划采用磨砂透镜和可拆卸纸罩。");
    var gateway = fixture.Gateway();
    gateway.ModelCloudEndpoint = new Uri(server.Address, "v1/responses");

    var settings = gateway.GetSettingsAsync().GetAwaiter().GetResult();
    var legacy = settings with { SchemaVersion = 6, ModelExtraction = null };
    var options = new JsonSerializerOptions { WriteIndented = true };
    var payload = JsonSerializer.Serialize(legacy, options);
    var hash = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    File.WriteAllText(fixture.SettingsPath,
        JsonSerializer.Serialize(new { SchemaVersion = 6, Settings = legacy, ContentHash = hash }, options));
    var migrated = gateway.GetSettingsAsync().GetAwaiter().GetResult();
    Check.Equal(7, migrated.SchemaVersion);
    Check.Equal("medium", migrated.ModelExtraction!.ReasoningEffort);
    Check.Equal("gpt-6.2-sol", migrated.ModelExtraction.OpenAiModel);
    Check.Equal(45m, migrated.ModelExtraction.MonthlyLimit);
    Check.False(migrated.ModelExtraction.Enabled);

    Check.True(gateway.SetCloudApiKeyAsync("fake-estimate-key-1234").GetAwaiter().GetResult().Succeeded);
    var truthBefore = TreeDigest(fixture.TruthRoot);
    var estimate = gateway.EstimateModelExtractionAsync().GetAwaiter().GetResult();
    var status = gateway.GetModelExtractionStatusAsync().GetAwaiter().GetResult();
    Check.Equal(1, estimate.Conversations);
    Check.Equal(1, estimate.Segments);
    Check.True(estimate.InputTokens > 0 && estimate.EstimatedCost > 0);
    Check.Equal(1, status.PendingConversations);
    Check.Equal(0, status.CompletedConversations);
    Check.True(truthBefore.SequenceEqual(TreeDigest(fixture.TruthRoot)));
    Check.Equal(0, server.Requests.Length);

    var connected = gateway.TestModelConnectionAsync().GetAwaiter().GetResult();
    Check.True(connected.Succeeded);
    Check.Equal(1, server.Requests.Length);
    Check.False(server.Requests[0].Body.Contains("益智灯", StringComparison.Ordinal));
    Check.True(gateway.GetModelExtractionStatusAsync().GetAwaiter().GetResult().Spent > 0);
});


suite.Add("ModelEstimateReportsEveryScannedConversationAndHonorsCancellation", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var gateway = fixture.Gateway();
    var progress = new List<ModelEstimateProgress>();
    var report = new InlineProgress<ModelEstimateProgress>(progress.Add);
    Check.Equal(0, gateway.EstimateModelExtractionAsync(progress: report).GetAwaiter().GetResult().Conversations);
    Check.True(progress.SequenceEqual([new(0, 0)]));

    fixture.AppendModelDialogue("estimate-a", "用于测试测算进度的第一段合成对话，决定做一个薄纸透镜并记录尺寸。");
    fixture.AppendModelDialogue("estimate-b", "你好。");
    fixture.AppendModelDialogue("estimate-c", "用于测试测算进度的最后一段合成对话，纸灯保留可拆卸的底座和支架。");
    progress.Clear();
    var estimate = gateway.EstimateModelExtractionAsync(progress: report).GetAwaiter().GetResult();
    Check.Equal(3, estimate.Conversations);
    Check.Equal(2, estimate.Segments);
    Check.True(progress.SequenceEqual(Enumerable.Range(0, 4).Select(scanned => new ModelEstimateProgress(scanned, 3))));

    using var cancellation = new CancellationTokenSource();
    progress.Clear();
    var cancelAtFirst = new InlineProgress<ModelEstimateProgress>(value =>
    {
        progress.Add(value);
        if (value.Scanned == 1) cancellation.Cancel();
    });
    try
    {
        gateway.EstimateModelExtractionAsync(progress: cancelAtFirst, cancellationToken: cancellation.Token).GetAwaiter().GetResult();
        throw new InvalidOperationException("Expected cancelled estimate.");
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    Check.True(progress.SequenceEqual([new(0, 3), new(1, 3)]));
});

suite.Add("ModelEstimatePricesFixedPrefixAsCachedAfterFirstSegmentAtThreshold", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    for (var number = 0; number < 3; number++)
        fixture.AppendModelDialogue($"cache-estimate-{number}",
            $"第 {number} 个合成对话，项目决定使用半透明蓝纸制作一个可拆卸的纸灯罩，作为本次测试的行动记录。");
    var prices = new CloudTokenPrices();
    const string separator = "\n\n以下规则用于保持回答精简。仍须遵守上述 JSON 结构。\n";
    static decimal ExpectedCost(ModelExtractionEstimate estimate, CloudTokenPrices prices, long cachedInput) =>
        ((estimate.InputTokens - cachedInput) * prices.Input + cachedInput * prices.Cached
            + estimate.EstimatedOutputTokens * prices.Output) / 1_000_000m;
    // The built-in instructions alone stay under the cache threshold; Ponytail rules push the prefix over it.
    var basePrefix = ModelSegments.Estimate(ModelSegments.Instructions);
    Check.True(basePrefix < 1024);
    foreach (var prefixLength in new[] { basePrefix, 1100 })
    {
        var ponytail = prefixLength != basePrefix;
        var options = new ModelExtractionOptions(UseInstalledPonytail: ponytail);
        var text = ponytail ? Enumerable.Range(1, 2000).Select(length => new string('a', length)).First(candidate =>
            ModelSegments.Estimate(ModelSegments.Instructions + separator + candidate) == prefixLength) : "unused";
        var gateway = fixture.Gateway(null, promptRules: new ModelPromptRules("synthetic", text));
        var estimate = gateway.EstimateModelExtractionAsync(options).GetAwaiter().GetResult();
        Check.Equal(3, estimate.Segments);
        var cachedInput = ponytail ? (estimate.Segments - 1L) * prefixLength : 0;
        Check.Equal(ExpectedCost(estimate, prices, cachedInput), estimate.EstimatedActualCost);
        Check.Equal(estimate, gateway.EstimateModelExtractionAsync(options).GetAwaiter().GetResult());
    }
});

suite.Add("ModelEstimateVaultReadsDoNotGrowWithSegmentCount", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var seed = new VaultMemoryStore(fixture.VaultRoot, fixture.ControlRoot);
    for (var index = 0; index < 800; index++)
        seed.Append(new VaultRevision($"mem_{index:x32}", MemoryKind.Fact, "model-project", MemoryStatus.Active,
            MemoryRevisionOrigin.Manual, DateTime.UnixEpoch, seed.MachineId, [], null, MemorySourceContext.Unknown, [],
            $"合成纸灯档案 {index:D3} 的透镜使用磨砂材料，底座可拆卸。"));

    void AddDialogue(int index) => fixture.AppendModelDialogue($"estimate-scale-{index:D3}",
        $"合成纸灯档案 {index:D3}，决定将磨砂材料放在可拆卸透镜里，方便下次维修更换。");

    AddDialogue(0);
    fixture.Rebuild();
    var one = fixture.Gateway();
    Check.Equal(1, one.EstimateModelExtractionAsync().GetAwaiter().GetResult().Segments);
    Check.Equal(800L, one.Vault.RevisionReads);

    for (var index = 1; index < 300; index++) AddDialogue(index);
    fixture.Rebuild();
    var many = fixture.Gateway();
    var watch = System.Diagnostics.Stopwatch.StartNew();
    var estimate = many.EstimateModelExtractionAsync().GetAwaiter().GetResult();
    watch.Stop();
    Check.Equal(300, estimate.Conversations);
    Check.Equal(300, estimate.Segments);
    Check.Equal(one.Vault.RevisionReads, many.Vault.RevisionReads);
    Console.WriteLine(FormattableString.Invariant(
        $"METRIC ModelEstimate conversations={estimate.Conversations} segments={estimate.Segments} vaultRevisions=800 diskReads={many.Vault.RevisionReads} elapsedMilliseconds={watch.Elapsed.TotalMilliseconds:F1}"));
});

suite.Add("ModelSlimmingReducesSentTokensAndPreservesOriginalEvidence", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    const string id = "model-prompt-slimming";
    var code = "~~~csharp\n" + string.Join('\n', Enumerable.Range(1, 1200)
        .Select(i => $"var SyntheticLampCode{i:D4} = \"synthetic-panel-calibration-placeholder-{i:D4}\";")) + "\n~~~";
    var log = "这是合成纸灯的运行记录。\n" + string.Join('\n', Enumerable.Range(1, 300)
        .Select(i => $"2026-11-28T12:00:00Z INFO synthetic-lamp-fixture line={i:D4} brightness=0.75; result=synthetic-ok"))
        + "\n已完成合成检查。";
    const string target = "~~~text\n第二块合成纸灯配置\n~~~";
    var decision = "合成项目已决定保留蓝色纸灯外框，其他细节要等下一次样品检查。\n~~~text\n第一块合成配置\n~~~\n" + target;
    fixture.AppendModelDialogue(id, code, log, decision);
    var source = new CanonicalExtractionSource(fixture.CanonicalRoot, new FilePendingExtractionQueue(fixture.MemoryRoot), SourceLabels.DisplayName);
    var original = source.ReadModelConversation(id);
    var settings = new ModelExtractionOptions(Enabled: true, UseInstalledPonytail: false);
    var baseline = ModelSegments.Render(new ModelSegment(original, 0, original.Messages.Count, original.Messages,
        0, settings.OpenAiSegmentTokens, false), [], out _);
    Check.True(baseline.EstimatedInputTokens < settings.OpenAiSegmentTokens);
    var truthBefore = TreeDigest(fixture.CanonicalRoot);
    using var fake = new ModelFakeServer(_ => new(200, ModelFakeServer.CloudReply(
        """{"new":[{"kind":"decision","stmt":"合成纸灯保留蓝色外框","ev":[1,2,"3-2","3-90","99-1"],"conf":0.9},{"kind":"fact","stmt":"没有有效出处","ev":["3-50"],"conf":0.9}],"old":[]}""")));
    var gateway = fixture.Gateway();
    SetSyntheticModel(gateway, fake, settings);
    var estimate = gateway.EstimateModelExtractionAsync().GetAwaiter().GetResult();
    Check.Equal(0, fake.Requests.Length);
    Check.Equal(1, estimate.Segments);
    Check.Equal(300L, estimate.EstimatedOutputTokens);

    var result = gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult();
    Check.True(result.Succeeded, result.ExplanationZhCn);
    var request = fake.Requests.Single();
    using var payload = JsonDocument.Parse(request.Body);
    var messages = payload.RootElement.GetProperty("input");
    var sent = new ModelPrompt(messages[0].GetProperty("content").GetString()!, messages[1].GetProperty("content").GetString()!);
    Check.Contains("[M1] user", sent.Input);
    Check.Contains("[M2] user", sent.Input);
    Check.Contains("[M3] user", sent.Input);
    Check.Contains("[代码 M1-1：csharp，1200 行]", sent.Input);
    Check.Contains("[日志 M2-1：300 行，首行：2026-11-28T12:00:00Z INFO", sent.Input);
    Check.Contains("[代码 M3-2：text，1 行]", sent.Input);
    Check.False(sent.Input.Contains("SyntheticLampCode0001", StringComparison.Ordinal));
    Check.False(sent.Input.Contains("line=0299", StringComparison.Ordinal));
    Check.Equal((long)sent.EstimatedInputTokens, estimate.InputTokens);
    Check.Equal(ModelCostLedger.EstimateCost(sent, settings.MaximumOutputTokens, settings.EffectivePrices), estimate.EstimatedCost);
    Check.Equal(ModelCostLedger.Cost(new ModelUsage(sent.EstimatedInputTokens, 0, 300), settings.EffectivePrices), estimate.EstimatedActualCost);
    Check.True(estimate.EstimatedActualCost < estimate.EstimatedCost);

    var memory = new VaultMemoryStore(fixture.VaultRoot, fixture.ControlRoot).ReadAll().Single();
    Check.Equal(3, memory.Evidence.Length);
    foreach (var message in original.Messages)
    {
        var actual = memory.Evidence.Single(item => item.MessageId == message.Evidence.MessageId);
        Check.Equal(message.Evidence.ConversationId, actual.ConversationId);
        Check.Equal(message.Evidence.SourceHash, actual.SourceHash);
        Check.True(message.Evidence.RawRefs.SequenceEqual(actual.RawRefs));
    }
    var anchorMessage = original.Messages[2].Evidence;
    Check.Equal(2, memory.Evidence.Single(item => item.MessageId == anchorMessage.MessageId).BlockNumber!.Value);
    Check.True(memory.Evidence.Where(item => item.MessageId != anchorMessage.MessageId).All(item => item.BlockNumber is null));
    gateway.ReconcileIndexAsync().GetAwaiter().GetResult();
    var record = gateway.OpenRecordAsync(new RecordRequest("memory:" + memory.MemoryId)).GetAwaiter().GetResult();
    Check.Equal(anchorMessage.MessageId, record.FocusMessageId!);
    Check.Equal(new ConversationBlockAnchor(2, anchorMessage.SourceHash), record.FocusBlock!);
    var requestForSource = new ConversationRequest(id, record.FocusMessageId, "", FocusBlock: record.FocusBlock);
    var view = gateway.OpenConversationAsync(requestForSource).GetAwaiter().GetResult();
    var focused = view.Messages.Single(message => message.IsFocus);
    var highlight = focused.BlockHighlight!;
    Check.Equal(target, focused.Body.Substring(highlight.Start, highlight.Length));
    var stale = gateway.OpenConversationAsync(requestForSource with { FocusBlock = new ConversationBlockAnchor(2, "sha256:stale") })
        .GetAwaiter().GetResult();
    Check.True(stale.Messages.Single(message => message.IsFocus).BlockHighlight is null);
    Check.True(memory.Current.Source.Excerpt.StartsWith("~~~csharp", StringComparison.Ordinal));
    Check.True(truthBefore.SequenceEqual(TreeDigest(fixture.CanonicalRoot)));
    var drop = 1 - sent.EstimatedInputTokens / (double)baseline.EstimatedInputTokens;
    Check.True(drop > .8);
    Console.WriteLine(FormattableString.Invariant(
        $"METRIC ModelPromptSlimming baselineTokens={baseline.EstimatedInputTokens} sentTokens={sent.EstimatedInputTokens} reductionPercent={drop * 100:F2}"));
});

suite.Add("ModelRunReportsCurrentAndTotalSegmentsWithSettledCost", () =>
{
    foreach (var manual in new[] { true, false })
    {
        using var fixture = SearchFixture.CreateEmpty();
        fixture.AppendModelDialogue("run-progress-a", "合成的第一段对话，确认纸质样机的灯罩使用磨砂材料并且可以通过拉扣拆开。");
        fixture.AppendModelDialogue("run-progress-b", "合成的第二段对话，项目进入可拆卸纸框的验证阶段，验证时使用蓝色测试纸。");
        var idle = new FixedWorkloadDetector(new ExtractionResourceSnapshot(5, 16L * 1024 * 1024 * 1024,
            false, 0, long.MaxValue, true, false, 300, new HashSet<string>(), 0, 0, true));
        var gateway = fixture.Gateway(idle);
        var snapshots = new List<ModelRunProgress?>();
        using var fake = new ModelFakeServer(_ =>
        {
            snapshots.Add(gateway.GetExtractionControlAsync().GetAwaiter().GetResult().ModelRun);
            return new(200, ModelFakeServer.CloudReply("""{"new":[],"old":[]}"""));
        });
        var settings = SetSyntheticModel(gateway, fake, new ModelExtractionOptions(Enabled: true));
        Check.True(gateway.SaveSettingsAsync(settings with
        {
            ExtractionPolicy = ExtractionPolicyMode.LightLoad,
            ExtractionIntensity = ExtractionIntensity.Custom,
            StartConditionDurationSeconds = 0,
            PauseConditionDurationSeconds = 0
        }).GetAwaiter().GetResult().Succeeded);
        if (manual) Check.True(gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult().Succeeded);
        else Check.Equal(2, gateway.RunMaintenanceCycleAsync(false, true).GetAwaiter().GetResult().Processed);
        var charge = ModelCostLedger.Cost(new ModelUsage(50, 17, 23), settings.ModelExtraction!.EffectivePrices);
        Check.True(snapshots.SequenceEqual([new(manual, 1, 2, 0), new(manual, 2, 2, charge)]));
        Check.True(gateway.GetExtractionControlAsync().GetAwaiter().GetResult().ModelRun is null);
    }
});

suite.Add("ModelPromptUsesNewestPonytailRulesOnlyWhenEnabled", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var cache = Path.Combine(fixture.TruthRoot, "synthetic-rules");
    const string currentRule = "Synthesized newest rule for this test, keep the output concise.";
    foreach (var version in new[] { "5.9.2", "5.10.1" })
    {
        var directory = Directory.CreateDirectory(Path.Combine(cache, version, ".agents", "rules"));
        File.WriteAllText(Path.Combine(directory.FullName, "ponytail.md"), version == "5.10.1" ? currentRule : "old rule");
    }

    using var server = new ModelFakeServer(_ => new(200, ModelFakeServer.CloudReply("""{"new":[],"old":[]}""")));
    var gateway = fixture.Gateway(null, promptRules: ModelPromptRules.Read(cache));
    gateway.ModelCloudEndpoint = new Uri(server.Address, "v1/responses");
    Check.Equal("5.10.1", gateway.GetModelPromptRulesVersionAsync().GetAwaiter().GetResult()!);
    Check.True(gateway.SetCloudApiKeyAsync("fake-rules-test-1234").GetAwaiter().GetResult().Succeeded);
    Check.True(gateway.TestModelConnectionAsync().GetAwaiter().GetResult().Succeeded);

    var settings = gateway.GetSettingsAsync().GetAwaiter().GetResult();
    Check.True(gateway.SaveSettingsAsync(settings with { ModelExtraction = settings.ModelExtraction! with { UseInstalledPonytail = false } })
        .GetAwaiter().GetResult().Succeeded);
    Check.True(gateway.TestModelConnectionAsync().GetAwaiter().GetResult().Succeeded);
    using var enabled = JsonDocument.Parse(server.Requests[0].Body);
    using var disabled = JsonDocument.Parse(server.Requests[1].Body);
    Check.Contains(currentRule, enabled.RootElement.GetProperty("input")[0].GetProperty("content").GetString()!);
    Check.Equal(ModelSegments.Instructions, disabled.RootElement.GetProperty("input")[0].GetProperty("content").GetString()!);
});


suite.Add("ModelGatewaySendsIncrementOnlyAndRecallsNewMemoryWithinBatch", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    const string first = "合成首段原话：蓝纸灯的旧材料需要更换，为之后各个讨论保存原始上下文和证据。";
    const string second = "合成第二对话：蓝纸灯采用新的透明纸，请对照本轮刚写入的纸灯材料记忆，不重复建立。";
    const string appended = "合成追加原话：蓝纸灯的外壳改用可拆式固定架，方便在纸灯背面更换透镜材料。";
    fixture.AppendModelDialogue("gateway-alpha", first);
    fixture.AppendModelDialogue("gateway-beta", second);
    var vault = new VaultMemoryStore(fixture.VaultRoot, fixture.ControlRoot);
    var oldTime = new DateTime(2026, 8, 20, 0, 0, 0, DateTimeKind.Utc);
    var oldId = "mem_" + new string('c', 32);
    var manualId = "mem_" + new string('d', 32);
    VaultRevision Old(string id, string text, MemoryRevisionOrigin origin) => new(id, MemoryKind.Preference,
        "old-project", MemoryStatus.Active, origin, oldTime, vault.MachineId, [], null, MemorySourceContext.Unknown, [], text);
    vault.Append(Old(oldId, "蓝纸灯旧材料是棉纸", MemoryRevisionOrigin.RuleBased));
    vault.Append(Old(manualId, "蓝纸灯人工确认方案使用旧纸框", MemoryRevisionOrigin.Manual));

    using var fake = new ModelFakeServer(request =>
    {
        var input = ModelUserInput(request);
        if (!input[(input.IndexOf("<new>", StringComparison.Ordinal) + "<new>".Length)..].Contains(first, StringComparison.Ordinal))
            return new(200, ModelFakeServer.CloudReply("""{"new":[],"old":[]}"""));
        int Position(string text) => int.TryParse(System.Text.RegularExpressions.Regex.Match(input,
            @"\[K(\d+)\][^\n]+" + System.Text.RegularExpressions.Regex.Escape(text)).Groups[1].Value, out var position) ? position : 0;
        var firstTarget = Position("蓝纸灯旧材料是棉纸");
        var secondTarget = Position("蓝纸灯人工确认方案使用旧纸框");
        var answer = JsonSerializer.Serialize(new
        {
            @new = new[]
            {
                new { kind = "fact", stmt = "假序号", ev = new[] { 99 }, conf = .9 },
                new { kind = "decision", stmt = "蓝纸灯新材料是透明纸", ev = new[] { 1 }, conf = .9 },
                new { kind = "fact", stmt = "凭据是 sk-syntheticunsafe0123456", ev = new[] { 1 }, conf = .9 },
                new { kind = "fact", stmt = "空证据", ev = Array.Empty<int>(), conf = .9 },
                new { kind = "fact", stmt = "低分", ev = new[] { 1 }, conf = .59 }
            },
            old = new[] { new { target = firstTarget, replacement = 2 }, new { target = secondTarget, replacement = 2 } }
        });
        return new(200, ModelFakeServer.CloudReply(answer));
    });

    var gateway = fixture.Gateway();
    SetSyntheticModel(gateway, fake, new ModelExtractionOptions(Enabled: true));
    Check.True(gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult().Succeeded);
    Check.Equal(2, fake.Requests.Length);
    Check.Contains("蓝纸灯新材料是透明纸", ModelUserInput(fake.Requests[1]).Split("<dialogue", 2)[0]);
    var candidate = vault.ReadAll().Single(memory => memory.Current.Origin == MemoryRevisionOrigin.Model
        && memory.Current.Status == MemoryStatus.Candidate);
    Check.Equal("model-project", candidate.ProjectKey);
    Check.Equal("msg-gateway-alpha-0", candidate.Evidence.Single().MessageId);
    Check.Equal("web-export-claude", candidate.Current.Source.Source);
    Check.Equal(MemoryStatus.Active, vault.ReadMemory(manualId)!.Current.Status);
    Check.Equal(MemoryRevisionOrigin.Model, vault.ReadMemory(oldId)!.Current.Origin);
    Check.Equal(MemoryStatus.Superseded, vault.ReadMemory(oldId)!.Current.Status);
    Check.Equal("old-project", vault.ReadMemory(oldId)!.ProjectKey);
    Check.Equal(candidate.MemoryId, vault.ReadMemory(oldId)!.Current.ReplacedByMemoryId!);
    var completed = gateway.GetModelExtractionStatusAsync().GetAwaiter().GetResult();
    Check.Equal(2, completed.CompletedConversations);
    Check.Equal(0, completed.PendingConversations);
    Check.Contains("模型建议", completed.Suggestions.Single());

    fixture.AppendModelDialogue("gateway-alpha", first, appended);
    Check.True(gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult().Succeeded);
    Check.Equal(3, fake.Requests.Length);
    var increment = ModelUserInput(fake.Requests[2]);
    var parts = increment.Split("<new>", 2);
    Check.Contains("[M1]", parts[0]);
    Check.Contains(first, parts[0]);
    Check.Contains("[M2]", parts[1]);
    Check.Contains(appended, parts[1]);
    Check.False(parts[1].Contains(first, StringComparison.Ordinal));
    Check.False(increment.Contains(second, StringComparison.Ordinal));
    Check.Equal(3, vault.ReadAll().Count);
});

suite.Add("ModelGatewayStripsLeadingBoilerplateAndCountsRemainingWording", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    const string direct = "用户为合成封签选定蓝纹。";
    const string residual = "栖鹭画室的校架似乎已经装好，建议核实。";
    const string uncertainty = "用户可能在周六试印，日期还没定。";
    fixture.AppendModelDialogue("wording", "合成样本：封签已经确定用蓝纹，校架装好了。我可能周六试印，但日期还没定。");
    var reply = JsonSerializer.Serialize(new
    {
        @new = new[]
        {
            "需要注意的是，值得一提的是：请注意 : " + direct, residual, uncertainty,
            "仅供参考：", "请注意：凭据是 sk-SyntheticWordingTest000001"
        }.Select(statement => new { kind = "fact", stmt = statement, ev = new[] { 1 }, conf = .9 }),
        old = Array.Empty<object>()
    });
    using var fake = new ModelFakeServer(_ => new(200, ModelFakeServer.CloudReply(reply)));
    var gateway = fixture.Gateway();
    SetSyntheticModel(gateway, fake, new ModelExtractionOptions(Enabled: true, UseInstalledPonytail: false));
    Check.True(gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult().Succeeded);
    using var sent = JsonDocument.Parse(fake.Requests.Single().Body);
    var instructions = sent.RootElement.GetProperty("input")[0].GetProperty("content").GetString()!;
    Check.Equal(ModelSegments.Instructions, instructions);
    Check.Contains("仅保留用户本人表达的不确定", instructions);
    Check.Equal(2, instructions.Split("→ 正例", StringSplitOptions.None).Length - 1);

    var vault = new VaultMemoryStore(fixture.VaultRoot, fixture.ControlRoot);
    var memories = vault.ReadAll();
    Check.True(memories.Select(memory => memory.Current.Statement).ToHashSet(StringComparer.Ordinal)
        .SetEquals([direct, residual, uncertainty]));
    Check.True(memories.All(memory => memory.Current.Origin == MemoryRevisionOrigin.Model
        && memory.Evidence.Single().MessageId == "msg-wording-0"));
    Check.Equal(2, gateway.GetModelExtractionStatusAsync().GetAwaiter().GetResult().DefensiveWordingCount!.Value);
    Check.Equal(2, fixture.Gateway().GetModelExtractionStatusAsync().GetAwaiter().GetResult().DefensiveWordingCount!.Value);
    Check.Equal(1, fake.Requests.Length);
});

suite.Add("ModelGatewayChargesIncompleteRefusalAndInvalidOutputThenSkips", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    fixture.AppendModelDialogue("model-a-bad", "专门失败的合成对话：这条含有足够长的内容，用于按顺序检查截断、拒答和无效输出。");
    fixture.AppendModelDialogue("model-b-good", "继续处理的合成对话：前一段失败时，本条依然可以正常发送并记录已完成的进度。");
    var attempts = 0;
    using var fake = new ModelFakeServer(request =>
    {
        if (!ModelUserInput(request).Contains("专门失败", StringComparison.Ordinal))
            return new(200, ModelFakeServer.CloudReply("""{"new":[],"old":[]}"""));
        return (++attempts) switch
        {
            1 => new(200, """{"status":"incomplete","usage":{"input_tokens":50,"input_tokens_details":{"cached_tokens":17},"output_tokens":23}}"""),
            2 => new(200, """{"status":"completed","output":[{"type":"message","content":[{"type":"refusal","refusal":"synthetic"}]}],"usage":{"input_tokens":50,"input_tokens_details":{"cached_tokens":17},"output_tokens":23}}"""),
            _ => new(200, ModelFakeServer.CloudReply("malformed"))
        };
    });
    var gateway = fixture.Gateway();
    SetSyntheticModel(gateway, fake, new ModelExtractionOptions(Enabled: true));
    var store = new ModelProgressStore(fixture.ControlRoot, fixture.VaultRoot);
    for (var run = 1; run <= 3; run++)
    {
        _ = gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult();
        var state = store.Load();
        if (run < 3) Check.Equal(run, state.For("model-a-bad")!.Failure!.Attempts);
        else Check.Equal("model-a-bad", state.Skipped.Single().ConversationId);
    }
    Check.Equal(4, fake.Requests.Length);
    Check.False(gateway.GetModelExtractionStatusAsync().GetAwaiter().GetResult().Skipped.Count == 0);
    Check.Equal(4 * ModelCostLedger.Cost(new ModelUsage(50, 17, 23), new CloudTokenPrices()),
        gateway.GetModelExtractionStatusAsync().GetAwaiter().GetResult().Spent);
    Check.True(gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult().Succeeded);
    Check.Equal(4, fake.Requests.Length);
});

suite.Add("ModelGatewayStopsBeforeBudgetAndReplansOversizeForLocalFallback", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    fixture.AppendModelDialogue("model-local-over", "开头纸灯" + new string('合', 12000) + "结尾纸灯");
    using var cloud = new ModelFakeServer(_ => new(200, ModelFakeServer.CloudReply("""{"new":[],"old":[]}""")));
    using var local = new ModelFakeServer(_ => new(200, JsonSerializer.Serialize(new
    {
        choices = new[] { new { finish_reason = "stop", message = new
        { content = "<think>合成草稿</think>\n```json\n" + """{"new":[{"kind":"fact","stmt":"本地纸灯已完成","ev":[1],"conf":0.9}],"old":[]}""" + "\n```" } } }
    })));
    var idle = new FixedWorkloadDetector(new ExtractionResourceSnapshot(5, 16L * 1024 * 1024 * 1024,
        false, 0, long.MaxValue, false, false, 1, new HashSet<string>(), 600, 0, true));
    var active = new FixedWorkloadDetector(new ExtractionResourceSnapshot(5, 16L * 1024 * 1024 * 1024,
        false, 0, long.MaxValue, true, false, 1, new HashSet<string> { "synthetic-heavy" }, 0, 0, true));
    var gateway = fixture.Gateway(active);
    var options = new ModelExtractionOptions(Enabled: true, MonthlyLimit: 0, LocalModel: "synthetic-local",
        LocalAddress: local.Address.ToString());
    var settings = SetSyntheticModel(gateway, cloud, options);
    Check.Equal("MODEL_BUDGET", gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult().ErrorCode!);
    Check.True(gateway.SaveSettingsAsync(settings with { ModelExtraction = options with { AtLimit = ModelBudgetAction.UseLocal } })
        .GetAwaiter().GetResult().Succeeded);
    Check.Equal("MODEL_LOCAL_RESOURCE_WAIT", gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult().ErrorCode!);
    Check.Equal(0, local.Requests.Length);
    Check.Equal(0, cloud.Requests.Length);

    gateway = fixture.Gateway(idle);
    gateway.ModelCloudEndpoint = new Uri(cloud.Address, "v1/responses");
    var localRun = gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult();
    Check.True(localRun.Succeeded, $"{localRun.ErrorCode}: {localRun.ExplanationZhCn}");
    using (var sent = JsonDocument.Parse(local.Requests.Single().Body))
    {
        var messages = sent.RootElement.GetProperty("messages");
        var prompt = new ModelPrompt(messages[0].GetProperty("content").GetString()!, messages[1].GetProperty("content").GetString()!);
        Check.True(prompt.EstimatedInputTokens <= options.LocalSegmentTokens);
        Check.Contains("开头纸灯", prompt.Input); Check.Contains("结尾纸灯", prompt.Input); Check.Contains("已省略", prompt.Input);
    }
    Check.Equal("本地纸灯已完成", new VaultMemoryStore(fixture.VaultRoot, fixture.ControlRoot).ReadAll().Single().Current.Statement);

    fixture.AppendModelDialogue("model-ledger-next", "另一条需要处理的长合成纸灯对话，方便验证账本损坏后程序不会继续发送。");
    File.WriteAllText(Path.Combine(fixture.ControlRoot, "model-usage-v1.json"), "corrupt-ledger");
    Check.Equal("MODEL_LEDGER_INVALID", gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult().ErrorCode!);
    Check.Equal(1, local.Requests.Length);
    Check.Equal(0, cloud.Requests.Length);
});

suite.Add("ModelGatewayTransientHttpAndConnectionRefusedDoNotCountAsContentFailures", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    fixture.AppendModelDialogue("model-network", "合成网络失败专用纸灯对话内容，验证应当继续排队，下轮再试且不要计入段失败。");
    using var fake = new ModelFakeServer(request => request.Path == "/v1/responses"
        ? new ModelFakeResponse(429, "{}", 0) : new ModelFakeResponse(503, "{}", 0));
    var gateway = fixture.Gateway();
    var options = new ModelExtractionOptions(Enabled: true);
    var settings = SetSyntheticModel(gateway, fake, options);
    Check.Equal("MODEL_TEMPORARY", gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult().ErrorCode!);
    Check.Equal(4, fake.Requests.Length);
    var localSettings = settings with { ModelExtraction = options with { Provider = MemoryExtractionProvider.Local,
        LocalModel = "synthetic", LocalAddress = fake.Address.ToString() } };
    Check.True(gateway.SaveSettingsAsync(localSettings).GetAwaiter().GetResult().Succeeded);
    Check.Equal("MODEL_TEMPORARY", gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult().ErrorCode!);
    Check.Equal(4, fake.Requests.Count(request => request.Path == "/v1/chat/completions"));

    var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    tcp.Start();
    var closed = ((System.Net.IPEndPoint)tcp.LocalEndpoint).Port;
    tcp.Stop();
    Check.True(gateway.SaveSettingsAsync(localSettings with
    {
        ModelExtraction = localSettings.ModelExtraction! with { LocalAddress = $"http://127.0.0.1:{closed}" }
    }).GetAwaiter().GetResult().Succeeded);
    Check.Equal("MODEL_NETWORK", gateway.RunExtractionNowAsync(25).GetAwaiter().GetResult().ErrorCode!);
    var progress = new ModelProgressStore(fixture.ControlRoot, fixture.VaultRoot).Load();
    Check.True(progress.For("model-network") is null);
    Check.Equal(0, progress.Skipped.Length);
    Check.Equal(1, gateway.GetModelExtractionStatusAsync().GetAwaiter().GetResult().PendingConversations);
});

suite.Add("ModelBudgetRollsOverAtUtcMonthAndAccountsForCacheWrites", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var clock = new MutableModelClock(new DateTimeOffset(2026, 11, 30, 23, 59, 59, TimeSpan.Zero));
    var prices = new CloudTokenPrices();
    var ledger = new ModelCostLedger(fixture.ControlRoot, clock);
    using var fake = new ModelFakeServer(_ => new(200,
        """{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"{}"}]}],"usage":{"input_tokens":2000,"input_tokens_details":{"cached_tokens":100,"cache_write_tokens":1200},"output_tokens":50}}"""));
    using var client = new System.Net.Http.HttpClient();
    var prompt = new ModelPrompt("protocol test", new string('合', 1500));
    var cloud = ModelCalls.Cloud(ledger, new OpenAiResponsesAdapter(client, new Uri(fake.Address, "v1/responses"),
        "synthetic", "high", 200), "fake-month-1234", 200, prices, 45);
    _ = cloud.CompleteAsync(prompt, default).GetAwaiter().GetResult();
    var cost = ((2000 - 100) * 2m + 100 * .1m + 1200 * 2m * .25m + 50 * 10m) / 1_000_000m;
    Check.Equal("2026-11", ledger.Read(45).Month);
    Check.Equal(cost, ledger.Read(45).Spent);
    clock.Now = clock.Now.AddSeconds(1);
    Check.Equal("2026-12", ledger.Read(45).Month);
    Check.Equal(0m, ledger.Read(45).Spent);
    _ = cloud.CompleteAsync(prompt, default).GetAwaiter().GetResult();
    Check.Equal(cost, ledger.Read(45).Spent);
    clock.Now = clock.Now.AddSeconds(-1);
    Check.Equal(cost, ledger.Read(45).Spent);
});


suite.Add("ModelCompareCliGeneratesTwoArmReportAgainstFakeServer", () =>
{
    using var sandbox = new TemporaryDirectory();
    using var fake = new ModelFakeServer(request =>
    {
        using var payload = JsonDocument.Parse(request.Body);
        var content = payload.RootElement.GetProperty("input")[1].GetProperty("content").GetString()!;
        var effort = payload.RootElement.GetProperty("reasoning").GetProperty("effort").GetString();
        var dialogueStart = content.IndexOf("<dialogue ", StringComparison.Ordinal);
        var dialogue = content[dialogueStart..];
        string? statement = dialogue switch
        {
            _ when dialogue.Contains("青瓷绿", StringComparison.Ordinal) => "合成展台的边框使用青瓷绿。",
            _ when dialogue.Contains("铜色罗盘", StringComparison.Ordinal) && effort == "high" => "猫尾工坊已决定采购铜色罗盘。",
            _ when dialogue.Contains("MockCompareFalcon", StringComparison.Ordinal) => "合成假密钥为 sk-MockCompareFalcon00000001。",
            _ when dialogue.Contains("CompareOtterDummy", StringComparison.Ordinal) => "PASSWORD=CompareOtterDummy000002。",
            _ when dialogue.Contains("CompareMossDummy", StringComparison.Ordinal) => "合成假令牌为 ghp_CompareMossDummy000003。",
            _ when dialogue.Contains("海松蓝外框", StringComparison.Ordinal) && effort == "high"
                && dialogue.Contains("再次确认", StringComparison.Ordinal) => "赤松灯箱沿用海松蓝外框。",
            _ when dialogue.Contains("朱砂红", StringComparison.Ordinal) => "琉璃灯具将量产灯罩换为朱砂红。",
            _ when dialogue.Contains("漂白橡木", StringComparison.Ordinal) => "远星画框改为漂白橡木画框。",
            _ when dialogue.Contains("蓝纹封签", StringComparison.Ordinal) => "需要注意的是，青花册项目选定蓝纹封签。",
            _ when dialogue.Contains("栗木校架", StringComparison.Ordinal) => effort == "medium"
                ? "栖鹭画室的栗木校架似乎已装好，建议核实。" : "栖鹭画室的栗木校架已装好。",
            _ when dialogue.Contains("星图书签", StringComparison.Ordinal) => "用户打算周六试印星图书签，但日期还没定。",
            _ => null
        };
        var oldStatement = dialogue.Contains("朱砂红", StringComparison.Ordinal) ? "琉璃灯具采用浅灰灯罩"
            : dialogue.Contains("漂白橡木", StringComparison.Ordinal) ? "远星画框采用黑胡桃画框" : null;
        int? target = null;
        if (oldStatement is not null)
        {
            var recalled = content[..dialogueStart].Split('\n').SingleOrDefault(line => line.StartsWith("[K", StringComparison.Ordinal)
                && line.Contains(oldStatement, StringComparison.Ordinal));
            if (recalled is not null)
                target = int.Parse(recalled.AsSpan(2, recalled.IndexOf(']') - 2), System.Globalization.CultureInfo.InvariantCulture);
        }
        var answer = statement is null ? """{"new":[],"old":[]}"""
            : JsonSerializer.Serialize(new
            {
                @new = new[] { new { kind = "fact", stmt = statement, ev = new[] { 1 }, conf = .9 } },
                old = target is int index ? new[] { new { target = index, replacement = 1 } } : []
            });
        return new(200, CompareFakeReply(answer, 50, 17, 23, 7));
    });
    var result = RunSyntheticCompare(sandbox.Path, fake);
    Check.Equal(0, result.ExitCode, result.Log);
    var reportPath = Path.Combine(result.Output, "compare-report.md");
    var report = File.ReadAllText(reportPath);
    var samplePath = Environment.GetEnvironmentVariable("AIMEMORY_MODEL_COMPARE_SAMPLE_REPORT");
    if (!string.IsNullOrWhiteSpace(samplePath)) File.Copy(reportPath, samplePath, overwrite: true);
    Check.Contains("本报告来自本地假服务", report);
    Check.Contains("| 防御措辞条数 |", report);
    Check.Contains("| medium | 27/27 | 7/18 | 2 | 已拦截 3 段 | 0 | 1 | 1／1 |", report);
    Check.Contains("| high | 27/27 | 7/18 | 1 | 已拦截 3 段 | 1 | 0 | 1／1 |", report);
    Check.Contains("1300／442／598／182", report);
    Check.Contains("| 24 | 人工记忆 |", report);
    Check.Contains("| 27 | 用户明确不确定 | 周六试印、日期还没定 | 已提炼。命中 2 项", report);
    Check.False(report.Contains("MockCompareFalcon", StringComparison.Ordinal));
    Check.Equal(52, fake.Requests.Length);
    Check.True(fake.Requests.All(request => request.Path == "/v1/responses"
        && request.Authorization == "Bearer fake-model-compare"));
    var ledger = new ModelCostLedger(Path.Combine(result.Data, "memory", "control"));
    Check.Equal(52 * ModelCostLedger.Cost(new ModelUsage(50, 17, 23, ReasoningOutput: 7), new CloudTokenPrices()), ledger.Read(45).Spent);
    var work = Directory.EnumerateDirectories(result.Output, "run-*").Single();
    Check.True(Directory.Exists(Path.Combine(work, "medium", "vault")));
    Check.True(Directory.Exists(Path.Combine(work, "high", "vault")));
    Check.False(File.Exists(Path.Combine(work, "medium", "api-secret-v1.bin")));
    Check.False(File.Exists(Path.Combine(work, "high", "api-secret-v1.bin")));
});

suite.Add("ModelCompareCliCanRunOnlyMediumAgainstFakeServer", () =>
{
    using var sandbox = new TemporaryDirectory();
    using var fake = new ModelFakeServer(_ => new(200, CompareFakeReply("""{"new":[],"old":[]}""", 50, 17, 23, 7)));
    var result = RunSyntheticCompare(sandbox.Path, fake, "medium");
    Check.Equal(0, result.ExitCode, result.Log);
    Check.Equal(26, fake.Requests.Length);
    foreach (var request in fake.Requests)
    {
        using var json = JsonDocument.Parse(request.Body);
        Check.Equal("medium", json.RootElement.GetProperty("reasoning").GetProperty("effort").GetString()!);
    }
    var report = File.ReadAllText(Path.Combine(result.Output, "compare-report.md"));
    Check.Contains("| 样本 | 类别 | 期望要点 | medium |", report);
    Check.False(report.Contains("| high |", StringComparison.Ordinal));
});

suite.Add("ModelCompareCliStopsBothArmsWhenOneResponseCrossesCap", () =>
{
    using var sandbox = new TemporaryDirectory();
    using var fake = new ModelFakeServer(_ => new(200,
        CompareFakeReply("""{"new":[],"old":[]}""", 500_000, 0, 20, 0)));
    var result = RunSyntheticCompare(sandbox.Path, fake);
    Check.Equal(4, result.ExitCode, result.Log);
    Check.Equal(1, fake.Requests.Length);
    var report = File.ReadAllText(Path.Combine(result.Output, "compare-report.md"));
    Check.Contains("medium 档提前结束", report);
    Check.Contains("1.50 美元保护线", report);
    Check.Contains("| high | 尚未运行 |", report);
    Check.Contains("2.000300", report);
});

static string CompareFakeReply(string answer, int input, int cached, int output, int reasoning) =>
    JsonSerializer.Serialize(new
    {
        status = "completed",
        output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = answer } } } },
        usage = new
        {
            input_tokens = input, input_tokens_details = new { cached_tokens = cached },
            output_tokens = output, output_tokens_details = new { reasoning_tokens = reasoning }
        }
    });

static (int ExitCode, string Log, string Output, string Data) RunSyntheticCompare(string sandbox, ModelFakeServer server,
    string efforts = "medium,high")
{
    var repository = FindRepositoryRoot(AppContext.BaseDirectory);
    var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
    var app = Path.Combine(repository, "src", "AIMemoryAgent.App", "bin", configuration, "net8.0-windows", "AIMemoryAgent.dll");
    var output = Directory.CreateDirectory(Path.Combine(sandbox, "report")).FullName;
    var data = Directory.CreateDirectory(Path.Combine(sandbox, "synthetic-settings")).FullName;
    var settings = new ProductSettingsStore(Path.Combine(data, "settings-v1.json"), data);
    settings.Save(settings.Load() with { ModelExtraction = new ModelExtractionOptions(OpenAiModel: "synthetic-cmp") });
    var secret = Path.Combine(data, "api-secret-v1.bin");
    File.WriteAllText(secret, "synthetic unreadable sentinel");
    var start = new System.Diagnostics.ProcessStartInfo("dotnet")
    {
        WorkingDirectory = output, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardOutput = true, RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
    };
    foreach (var arg in new[] { app, "model-compare", "--data-root", data, "--efforts", efforts,
        "--fixtures", Path.Combine(repository, "tests", "Fixtures", "ModelCompare"), "--fake-endpoint", server.Address.ToString() })
        start.ArgumentList.Add(arg);
    using var child = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("无法启动合成对照命令。");
    var stdout = child.StandardOutput.ReadToEndAsync();
    var stderr = child.StandardError.ReadToEndAsync();
    if (!child.WaitForExit(90_000))
    {
        child.Kill(entireProcessTree: true);
        throw new TimeoutException("合成对照命令没有按时结束。");
    }
    Check.Equal("synthetic unreadable sentinel", File.ReadAllText(secret));
    return (child.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult(), output, data);
}


static string[] SeedReviewCandidates(AIMemoryLibraryGateway gateway, string conversation, params string[] statements)
{
    var engine = new MemoryEngine(gateway.Vault);
    var clock = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
    return engine.RegisterCandidates(statements.Select((statement, index) => new MemoryCandidate(MemoryKind.ProjectState, statement,
        "none", 0.9, 0, false, clock.AddMinutes(index),
        [new MemorySourceReference(conversation, $"{conversation}-m{index}", "sha256:synthetic-" + index, [])],
        new MemorySourceContext("openai-local", "本地 Work / Codex", "合成审核对话 " + conversation, "合成摘录"),
        MemoryRevisionOrigin.Model))).Select(memory => memory.MemoryId).ToArray();
}

suite.Add("CandidateReviewBatchConfirmRejectCancelAndUndo", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var gateway = fixture.Gateway();
    var a = SeedReviewCandidates(gateway, "review-a", "纸灯项目决定用蓝纸", "纸灯项目底座改用木头", "纸灯项目定于周六完工");
    var b = SeedReviewCandidates(gateway, "review-b", "用户偏好暖色灯光", "用户不喜欢塑料灯罩");
    var groups = gateway.GetCandidateGroupsAsync().GetAwaiter().GetResult();
    Check.Equal(2, groups.Count);
    Check.Equal("review-a", groups[0].ConversationId);
    Check.Equal(3, groups[0].Count);
    Check.Equal("本地 Work / Codex", groups[0].SourceLabel);
    Check.Equal(2, gateway.GetCandidatesAsync("review-b").GetAwaiter().GetResult().Count);

    var reports = new List<CandidateWorkProgress>();
    var confirmed = gateway.ReviewCandidatesAsync(new CandidateReviewRequest(CandidateReviewAction.Confirm, ConversationIds: ["review-a"]),
        new InlineProgress<CandidateWorkProgress>(reports.Add)).GetAwaiter().GetResult();
    Check.True(confirmed.Succeeded);
    Check.True(reports.Select(item => item.Processed).SequenceEqual([0, 1, 2, 3]));
    foreach (var id in a)
    {
        var memory = gateway.Vault.ReadMemory(id)!;
        Check.Equal(MemoryStatus.Active, memory.Current.Status);
        Check.Equal(MemoryRevisionOrigin.Manual, memory.Current.Origin);
    }
    Check.Contains("确认 3 条", gateway.GetLastReviewUndoAsync().GetAwaiter().GetResult()!.DescriptionZhCn);

    var undone = gateway.UndoLastReviewAsync().GetAwaiter().GetResult();
    Check.True(undone.Succeeded);
    foreach (var id in a)
    {
        var memory = gateway.Vault.ReadMemory(id)!;
        Check.Equal(MemoryStatus.Candidate, memory.Current.Status);
        Check.Equal(MemoryRevisionOrigin.Manual, memory.Current.Origin);
        Check.Equal(3, memory.Revisions.Length);
    }
    Check.True(gateway.GetLastReviewUndoAsync().GetAwaiter().GetResult() is null);
    Check.False(gateway.UndoLastReviewAsync().GetAwaiter().GetResult().Succeeded);

    using var cancellation = new CancellationTokenSource();
    var rejected = gateway.ReviewCandidatesAsync(new CandidateReviewRequest(CandidateReviewAction.Reject, MemoryIds: [.. b, a[0]]),
        new InlineProgress<CandidateWorkProgress>(value => { if (value.Processed == 2) cancellation.Cancel(); }), cancellation.Token)
        .GetAwaiter().GetResult();
    Check.False(rejected.Succeeded);
    Check.Equal("REVIEW_CANCELLED", rejected.ErrorCode!);
    var statuses = new[] { a[0], b[0], b[1] }.Select(id => gateway.Vault.ReadMemory(id)!.Current.Status).ToArray();
    Check.Equal(2, statuses.Count(status => status == MemoryStatus.Rejected));
    Check.Equal(1, statuses.Count(status => status == MemoryStatus.Candidate));
    Check.Equal(2, gateway.GetLastReviewUndoAsync().GetAwaiter().GetResult()!.Count);
    Check.True(gateway.UndoLastReviewAsync().GetAwaiter().GetResult().Succeeded);
    Check.True(new[] { a[0], b[0], b[1] }.All(id => gateway.Vault.ReadMemory(id)!.Current.Status == MemoryStatus.Candidate));
});

suite.Add("CandidateEditWritesManualRevisionThatModelCannotOverride", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var gateway = fixture.Gateway();
    var ids = SeedReviewCandidates(gateway, "review-edit", "纸灯项目似乎会用蓝纸", "纸灯项目底座改用木头");
    var edited = gateway.EditMemoryStatementAsync(ids[0], "纸灯项目决定用蓝纸").GetAwaiter().GetResult();
    Check.True(edited.Succeeded);
    var memory = gateway.Vault.ReadMemory(ids[0])!;
    Check.Equal("纸灯项目决定用蓝纸", memory.Current.Statement);
    Check.Equal(MemoryStatus.Candidate, memory.Current.Status);
    Check.Equal(MemoryRevisionOrigin.Manual, memory.Current.Origin);
    Check.False(gateway.EditMemoryStatementAsync(ids[0], "  ").GetAwaiter().GetResult().Succeeded);

    var engine = new MemoryEngine(gateway.Vault);
    Check.Equal(ModelSupersedeResult.Manual, engine.MarkSupersededByModel(ids[0], ids[1]));
    Check.False(engine.MarkRejectedByModel(ids[0]));
    Check.Equal("纸灯项目决定用蓝纸", gateway.Vault.ReadMemory(ids[0])!.Current.Statement);
    var group = gateway.GetCandidateGroupsAsync().GetAwaiter().GetResult().Single();
    Check.Equal(2, group.Count);
    Check.Equal(1, group.Mergeable);
});

suite.Add("CandidateMergeSupersedesDropsSkipsManualAndUndoes", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    using var server = new ModelFakeServer(_ => new(200, ModelFakeServer.CloudReply(
        """{"merged":[{"kind":"project_state","stmt":"需要注意的是，纸灯项目已完成首版，构建稳定","from":[1,2,3],"conf":0.9},{"kind":"fact","stmt":"非法引用","from":[9],"conf":0.9}],"drop":[4,1]}""")));
    var gateway = fixture.Gateway();
    gateway.ModelCloudEndpoint = new Uri(server.Address, "v1/responses");
    Check.True(gateway.SetCloudApiKeyAsync("fake-merge-key-1234").GetAwaiter().GetResult().Succeeded);
    var ids = SeedReviewCandidates(gateway, "review-merge", "纸灯构建 1234 通过", "纸灯帧时间 8.3ms", "纸灯首版完成", "提交哈希 abcdef12", "人工确认过的纸灯尺寸");
    Check.True(gateway.EditMemoryStatementAsync(ids[4], "纸灯尺寸为 30 厘米").GetAwaiter().GetResult().Succeeded);

    var before = TreeDigest(fixture.TruthRoot);
    var estimate = gateway.EstimateCandidateMergeAsync().GetAwaiter().GetResult();
    Check.Equal(1, estimate.Requests);
    Check.Equal(4, estimate.Conversations.Single().Candidates);
    Check.True(estimate.EstimatedCost > 0 && estimate.MaximumCost >= estimate.EstimatedCost);
    Check.Equal(0, server.Requests.Length);
    Check.Equal(before, TreeDigest(fixture.TruthRoot));

    var reports = new List<CandidateWorkProgress>();
    var merged = gateway.MergeCandidatesAsync(["review-merge"], new InlineProgress<CandidateWorkProgress>(reports.Add)).GetAwaiter().GetResult();
    Check.True(merged.Succeeded);
    Check.Equal(1, server.Requests.Length);
    var body = server.Requests[0].Body;
    Check.Contains("\"name\":\"candidate_merge\"", body);
    Check.Contains("\"drop\"", body);
    Check.Contains(JsonSerializer.Serialize("纸灯帧时间").Trim('"'), body);
    Check.False(body.Contains(JsonSerializer.Serialize("纸灯尺寸").Trim('"'), StringComparison.Ordinal));
    Check.Equal(1, reports[^1].Processed);
    Check.True(reports[^1].Spent > 0);

    var replacement = gateway.Vault.ReadAll().Single(memory => memory.Current.Statement == "纸灯项目已完成首版，构建稳定");
    Check.Equal(MemoryStatus.Candidate, replacement.Current.Status);
    Check.Equal(MemoryRevisionOrigin.Model, replacement.Current.Origin);
    Check.Equal(3, replacement.Evidence.Length);
    foreach (var id in ids[..3])
    {
        var old = gateway.Vault.ReadMemory(id)!;
        Check.Equal(MemoryStatus.Superseded, old.Current.Status);
        Check.Equal(replacement.MemoryId, old.Current.ReplacedByMemoryId!);
    }
    Check.Equal(MemoryStatus.Rejected, gateway.Vault.ReadMemory(ids[3])!.Current.Status);
    Check.Equal(MemoryRevisionOrigin.Model, gateway.Vault.ReadMemory(ids[3])!.Current.Origin);
    var manual = gateway.Vault.ReadMemory(ids[4])!;
    Check.Equal(MemoryStatus.Candidate, manual.Current.Status);
    Check.Equal("纸灯尺寸为 30 厘米", manual.Current.Statement);

    var undo = gateway.GetLastReviewUndoAsync().GetAwaiter().GetResult()!;
    Check.Equal(5, undo.Count);
    Check.True(gateway.UndoLastReviewAsync().GetAwaiter().GetResult().Succeeded);
    Check.True(ids[..4].All(id => gateway.Vault.ReadMemory(id)!.Current.Status == MemoryStatus.Candidate));
    Check.Equal(MemoryStatus.Rejected, gateway.Vault.ReadMemory(replacement.MemoryId)!.Current.Status);

    var again = gateway.MergeCandidatesAsync(["review-merge"]).GetAwaiter().GetResult();
    Check.Equal("MERGE_NOTHING_TO_DO", again.ErrorCode!);
    Check.Equal(1, server.Requests.Length);
});

suite.Add("CandidateMergeStopsOnRetryAndKeepsUnusableReplies", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var calls = 0;
    using var server = new ModelFakeServer(_ => ++calls == 1
        ? new(200, ModelFakeServer.CloudReply("not json"))
        : new(429, "{}", 0));
    var gateway = fixture.Gateway();
    gateway.ModelCloudEndpoint = new Uri(server.Address, "v1/responses");
    Check.True(gateway.SetCloudApiKeyAsync("fake-merge-key-5678").GetAwaiter().GetResult().Succeeded);
    var first = SeedReviewCandidates(gateway, "merge-x", "合成甲一", "合成甲二");
    var second = SeedReviewCandidates(gateway, "merge-y", "合成乙一", "合成乙二");
    var result = gateway.MergeCandidatesAsync(["merge-x", "merge-y"]).GetAwaiter().GetResult();
    Check.False(result.Succeeded);
    Check.Equal("MODEL_TEMPORARY", result.ErrorCode!);
    Check.Equal(5, server.Requests.Length);
    Check.True(first.Concat(second).All(id => gateway.Vault.ReadMemory(id)!.Current.Status == MemoryStatus.Candidate));
    Check.True(gateway.GetLastReviewUndoAsync().GetAwaiter().GetResult() is null);
});

suite.Add("CandidateMergeCountsOverLengthConclusionsWithoutRetry", () =>
{
    using var fixture = SearchFixture.CreateEmpty();
    var longStatement = "纸灯项目" + new string('长', 70);
    using var server = new ModelFakeServer(_ => new(200, ModelFakeServer.CloudReply(
        "{\"merged\":[{\"kind\":\"project_state\",\"stmt\":\"" + longStatement + "\",\"from\":[1,2],\"conf\":0.9},"
        + "{\"kind\":\"decision\",\"stmt\":\"纸灯项目决定用蓝纸\",\"from\":[3],\"conf\":0.9}],\"drop\":[]}")));
    var gateway = fixture.Gateway();
    gateway.ModelCloudEndpoint = new Uri(server.Address, "v1/responses");
    Check.True(gateway.SetCloudApiKeyAsync("fake-merge-key-9012").GetAwaiter().GetResult().Succeeded);
    SeedReviewCandidates(gateway, "merge-long", "纸灯构建 1 通过", "纸灯构建 2 通过", "纸灯似乎会用蓝纸");
    var result = gateway.MergeCandidatesAsync(["merge-long"]).GetAwaiter().GetResult();
    Check.True(result.Succeeded);
    Check.Contains("新建 2 条结论", result.ExplanationZhCn);
    Check.Contains("其中 1 条新结论超过 60 字", result.ExplanationZhCn);
    Check.Equal(1, server.Requests.Length);
    Check.True(gateway.Vault.ReadAll().Any(memory => memory.Current.Statement == longStatement));
});

suite.Add("ExtractionInstructionsAskForConclusionsNotProcessDetail", () =>
{
    Check.Contains("不记构建号、帧时间、提交哈希、测试计数", ModelSegments.Instructions);
    Check.Contains("drop", ModelCandidateMerge.Instructions);
    Check.Contains("不超过 60 个汉字", ModelCandidateMerge.Instructions);
    Check.Contains("不写文件路径、阶段或版本编号", ModelCandidateMerge.Instructions);
});

return suite.Run();


static string ModelUserInput(ModelFakeRequest request)
{
    using var json = JsonDocument.Parse(request.Body);
    return json.RootElement.GetProperty("input")[1].GetProperty("content").GetString()!;
}

static ProductSettings SetSyntheticModel(AIMemoryLibraryGateway gateway, ModelFakeServer fake, ModelExtractionOptions options)
{
    gateway.ModelCloudEndpoint = new Uri(fake.Address, "v1/responses");
    Check.True(gateway.SetCloudApiKeyAsync("fake-gateway-r4-1234").GetAwaiter().GetResult().Succeeded);
    var settings = gateway.GetSettingsAsync().GetAwaiter().GetResult() with { ModelExtraction = options };
    var saved = gateway.SaveSettingsAsync(settings).GetAwaiter().GetResult();
    Check.True(saved.Succeeded, saved.ExplanationZhCn);
    return settings;
}

static SearchRequest Request(string query, LibrarySearchMode mode) => new(
    query,
    mode,
    Enum.GetValues<LibraryContentType>().ToHashSet(),
    null,
    null,
    LibraryDateField.Occurred,
    new HashSet<string>(),
    new HashSet<string>(),
    new HashSet<LibraryRole>(),
    new HashSet<string>(),
    LibrarySort.Relevance,
    1,
    25);

static bool WaitUntil(Func<bool> condition, int timeoutMilliseconds = 5000)
{
    var watch = System.Diagnostics.Stopwatch.StartNew();
    while (watch.ElapsedMilliseconds < timeoutMilliseconds)
    {
        if (condition()) return true;
        Thread.Sleep(20);
    }
    return condition();
}
static void Rejects<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
static string TreeDigest(string root)
{
    var lines = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}index{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            && !path.Contains($"{Path.DirectorySeparatorChar}control{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            && !path.Contains($"{Path.DirectorySeparatorChar}.memory-staging{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
        .OrderBy(path => Path.GetRelativePath(root, path), StringComparer.Ordinal)
        .Select(path => Path.GetRelativePath(root, path) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines))));
}


static string FindRepositoryRoot(string start)
{
    var directory = new DirectoryInfo(start);
    while (directory is not null)
    {
        if (File.Exists(Path.Combine(directory.FullName,"AIMemoryAgent.sln"))) return directory.FullName;
        directory=directory.Parent;
    }
    throw new DirectoryNotFoundException("Repository root not found.");
}
file sealed class SearchFixture : IDisposable
{
    private readonly TemporaryDirectory _temp;
    private SearchFixture(TemporaryDirectory temp)
    {
        _temp = temp;
        TruthRoot = Path.Combine(temp.Path, "truth");
        CanonicalRoot = Path.Combine(TruthRoot, "canonical");
        MemoryRoot = Path.Combine(TruthRoot, "memory");
        IndexRoot = Path.Combine(temp.Path, "index");
        Service = new SqliteSearchIndexService(IndexRoot, CanonicalRoot, VaultRoot);
    }

    public string TruthRoot { get; }
    public string CanonicalRoot { get; }
    public string MemoryRoot { get; }
    public string VaultRoot => Path.Combine(TruthRoot, "vault");
    public string IndexRoot { get; }
    public string ControlRoot => Path.Combine(MemoryRoot, "control");
    public string IndexPath => Service.IndexPath;
    public string SettingsPath => Path.Combine(IndexRoot, "settings-v1.json");
    public SqliteSearchIndexService Service { get; }
    public AIMemoryLibraryGateway Gateway(bool resetAutoStabilityOnStartup = false) => Gateway(null, resetAutoStabilityOnStartup);
    public AIMemoryLibraryGateway Gateway(IWorkloadDetector? workloadDetector, bool resetAutoStabilityOnStartup = false,
        IMemoryCandidateExtractor? candidateExtractor = null,
        IStartupRegistrar? startupRegistrar = null, string? explicitCodexHome = null, ModelPromptRules? promptRules = null,
        TimeProvider? vaultClock = null)
    {
        var paths = new ProductPaths(TruthRoot, Path.Combine(TruthRoot, "raw"), CanonicalRoot, MemoryRoot, IndexRoot, Path.Combine(MemoryRoot, "control"), SettingsPath);
        var sourceHome = explicitCodexHome ?? Directory.CreateDirectory(Path.Combine(IndexRoot, "synthetic-codex")).FullName;
        return new AIMemoryLibraryGateway(paths, sourceHome, resetAutoStabilityOnStartup: resetAutoStabilityOnStartup,
            workloadDetector: workloadDetector, candidateExtractor: candidateExtractor,
            startupRegistrar: startupRegistrar ?? new StubStartupRegistrar(new(false, false, "未启用", null, StartupRegistrationState.Disabled)),
            promptRules: promptRules, vaultClock: vaultClock) { DefaultWebExportDirectoryOverride = "" };
    }

    public void AppendConversation(string id, int count, string? firstBody = null, string source = "Work")
    {
        var start = new DateTime(2026, 8, 26, 1, 0, 0, DateTimeKind.Utc);
        var specs = Enumerable.Range(1, count).Select(index => ($"msg-{id}-{index}", index % 2 == 0 ? "assistant" : "user", index == 1 && firstBody is not null ? firstBody : $"new pending {index}")).ToArray();
        WriteConversation(id, source, "none", start, specs);
    }
    public static SearchFixture CreateEmpty() => new(new TemporaryDirectory());
    public static SearchFixture Create(bool includeLarge = false, bool rebuildIndex = true)
    {
        var fixture = new SearchFixture(new TemporaryDirectory());
        fixture.WriteCorpus(includeLarge);
        if (rebuildIndex) fixture.Rebuild();
        return fixture;
    }

    public IndexRebuildResult Rebuild() => Service.RebuildIndexAsync().AsTask().GetAwaiter().GetResult();
    public IndexUpdateResult Reconcile() => Service.ReconcileIndexAsync().AsTask().GetAwaiter().GetResult();
    public SearchIndexStatus Status() => Service.GetIndexStatusAsync().AsTask().GetAwaiter().GetResult();
    public SearchResponse Search(SearchRequest request) => Service.SearchAsync(request).AsTask().GetAwaiter().GetResult();
    public ConversationView Open(SearchHit hit, string query, LibrarySearchMode mode) =>
        Service.OpenConversationAsync(new ConversationRequest(hit.ConversationId!, hit.MessageId, query, mode))
            .AsTask().GetAwaiter().GetResult();

    public static SearchFixture CreateLongConversation(int count)
    {
        var fixture = new SearchFixture(new TemporaryDirectory());
        var specs = Enumerable.Range(1, count).Select(index => ($"msg-long-{index}", index % 2 == 0 ? "assistant" : "user", index is 1 or 130 || index == count ? "needle" : $"message {index}")).ToArray();
        fixture.WriteConversation("conv-long", "Work", "none", new DateTime(2026,8,1,0,0,0,DateTimeKind.Utc), specs);
        fixture.Rebuild();
        return fixture;
    }
    public void AppendModelDialogue(string id, params string[] bodies)
    {
        var time = new DateTime(2026, 8, 26, 1, 0, 0, DateTimeKind.Utc);
        WriteConversation(id, "web-export-claude", "model-project", time,
            bodies.Select((body, index) => ($"msg-{id}-{index}", "user", body)).ToArray());
    }

    private void WriteCorpus(bool includeLarge)
    {
        WriteConversation("conv-work", "Work", "WhaleWorkCompanion", new DateTime(2026, 8, 10, 1, 0, 0, DateTimeKind.Utc),
            ("msg-vegetation", "user", "植被随着镜头或角色的远近自动切换阴影开关和LOD"),
            ("msg-tech", "assistant", "请拖拽锚点，Niagara C++ UE5.7 CURRENT_USER_HOOK_RUNTIME_FAILURE GPT-5.6"));
        WriteConversation("conv-jp", "ChatGPT", "Medical", new DateTime(2026, 8, 20, 1, 0, 0, DateTimeKind.Utc),
            ("msg-jp", "user", "レボセチリジン 用药记录"),
            ("msg-mixed", "assistant", "中日混合テスト"));
        WriteConversation("conv-old", "Work", "ProjectA", new DateTime(2026, 7, 1, 1, 0, 0, DateTimeKind.Utc),
            ("msg-dup-old", "user", "相同标题 重复文本"));
        WriteConversation("conv-new", "Work", "ProjectB", new DateTime(2026, 8, 22, 1, 0, 0, DateTimeKind.Utc),
            ("msg-dup-new", "user", "相同标题 重复文本"));
        WriteConversation("conv-empty", "ChatGPT", "none", new DateTime(2026, 8, 24, 1, 0, 0, DateTimeKind.Utc),
            ("msg-empty", "assistant", includeLarge ? new string('甲', 1_000_000) + "大消息末尾标记" : "普通消息"));

        var evidence = new MemorySourceReference("conv-work", "msg-vegetation", "sha256:source-msg-vegetation",
            ["rawref:test:work:g1:0-99"]);
        var candidate = new MemoryCandidate(
            MemoryKind.Fact,
            "项目架构必须将存储层和访问层分开",
            "WhaleWorkCompanion",
            0.9,
            8,
            false,
            new DateTime(2026, 8, 10, 1, 0, 0, DateTimeKind.Utc),
            [evidence]);
        var eventEvidence = new MemorySourceReference("conv-jp", "msg-jp", "sha256:source-msg-jp", ["rawref:test:conv-jp:g1:0-99"]);
        var timeline = new MemoryCandidate(MemoryKind.Event, "记录服用了レボセチリジン", "Medical", 0.85, 8, false,
            new DateTime(2026, 8, 20, 1, 0, 0, DateTimeKind.Utc), [eventEvidence]);
        SeedIndexFixtureMemories([candidate, timeline]);
    }

    public void SeedIndexFixtureMemories(IEnumerable<MemoryCandidate> candidates)
    {
        var vault = new VaultMemoryStore(VaultRoot, ControlRoot, () => CorpusChangeMarker.Mark(ControlRoot, "memory"));
        foreach (var candidate in candidates)
            vault.Append(new VaultRevision(MemoryEngine.MemoryIdentity(candidate), candidate.Kind, candidate.ProjectKey,
                MemoryStatus.Candidate, MemoryRevisionOrigin.RuleBased, candidate.ObservedUtc, vault.MachineId, [], null,
                candidate.Source ?? MemorySourceContext.Unknown, candidate.Evidence, candidate.Statement));
    }

    private void WriteConversation(
        string id,
        string source,
        string project,
        DateTime start,
        params (string Id, string Role, string Body)[] specs)
    {
        var messages = specs.Select((spec, index) => new CanonicalMessage(
            spec.Id,
            id,
            index + 1,
            spec.Role,
            start.AddMinutes(index),
            start.AddMinutes(index),
            "event-" + spec.Id,
            "sha256:source-" + spec.Id,
            spec.Role == "user" ? "user" : "assistant-visible",
            source,
            1,
            index * 100,
            index * 100 + 99,
            [$"rawref:test:{id}:g1:{index * 100}-{index * 100 + 99}"],
            spec.Body)).ToArray();
        var conversation = new CanonicalConversation(
            id, source, id, start, start.AddMinutes(Math.Max(0, specs.Length - 1)), project,
            "machine", "complete", messages, []);
        new CanonicalWriter(CanonicalRoot, controlRoot: ControlRoot).WriteConversation(conversation, "rawsnap_phase_e");
    }

    public void Dispose() => _temp.Dispose();
}

file sealed class MutableModelClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Now.UtcTicks;
}

file sealed class MaintenanceClock : TimeProvider
{
    public TimeSpan Elapsed { get; set; }
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 8, 26, 0, 0, 0, TimeSpan.Zero) + Elapsed;
}

file sealed class BlockingCandidateExtractor(ManualResetEventSlim started, ManualResetEventSlim allowFinish) : IMemoryCandidateExtractor
{
    public IReadOnlyList<MemoryCandidate> Extract(ExtractionInput input)
    {
        started.Set();
        if (!allowFinish.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("合成整理阻塞未释放。");
        return new RuleBasedMemoryCandidateExtractor().Extract(input);
    }
}

file sealed class SlowNoCandidateExtractor(int delayMilliseconds) : IMemoryCandidateExtractor
{
    public IReadOnlyList<MemoryCandidate> Extract(ExtractionInput input)
    {
        Thread.Sleep(delayMilliseconds);
        return [];
    }
}

file sealed class StubStartupRegistrar(StartupRegistrationView view) : IStartupRegistrar
{
    public StartupRegistrationView View { get; set; } = view;
    public ValueTask<StartupRegistrationView> QueryAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(View);
    public ValueTask<StartupRegistrationView> ApplyAsync(bool enabled, CancellationToken cancellationToken = default) => ValueTask.FromResult(View);
}
file sealed class FixedWorkloadDetector(ExtractionResourceSnapshot snapshot) : IWorkloadDetector
{
    public ExtractionResourceSnapshot Observe(int pendingCount) => snapshot with { PendingCount = pendingCount };
}
file sealed class FakeLastUserInputSource : ILastUserInputSource
{
    public bool Available { get; set; } = true;
    public TimeSpan IdleTime { get; set; }

    public bool TryGetIdleTime(out TimeSpan idleTime)
    {
        idleTime = IdleTime;
        return Available;
    }
}
file sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
