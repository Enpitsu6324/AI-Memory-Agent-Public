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

var suite = new TestSuite("PhaseE");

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
    Check.True(result.Hits.All(hit => hit.Source == "Work"));
});

suite.Add("E13_ProjectFilter", () =>
{
    using var fixture = SearchFixture.Create();
    var result = fixture.Search(Request("", LibrarySearchMode.Exact) with
    {
        Projects = new HashSet<string> { "SampleProject" }
    });
    Check.True(result.TotalCount > 0);
    Check.True(result.Hits.All(hit => hit.Project == "SampleProject"));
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
        Projects = new HashSet<string> { "SampleProject" },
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
    Check.True(result.Facets.Projects.Any(item => item.Key == "SampleProject"));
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
        Projects = new HashSet<string> { "SampleProject" },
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
    Check.True(health.Components.Any(item => item.Key == "agent" && item.ErrorCode == "AGENT_EXECUTABLE_MISSING_OR_QUARANTINED"));
    Check.True(health.Components.Any(item => item.Key == "agent-ipc" && item.Level == ProductHealthLevel.Orange));
    Check.True(health.Components.All(item => !string.IsNullOrWhiteSpace(item.NameZhCn)));
    Check.True(health.Components.Any(item => item.Key == "agent-protocol" && item.ErrorCode == "AGENT_IPC_PROTOCOL_MISMATCH"));
});

suite.Add("E40_HeartbeatWithoutIpcReadinessIsNotHealthy", () =>
{
    using var fixture = SearchFixture.Create();
    var gateway = fixture.Gateway();
    gateway.WriteAgentHeartbeat();
    var health = gateway.GetHealthAsync(false).AsTask().GetAwaiter().GetResult();
    Check.True(health.Components.Single(item => item.Key == "agent-heartbeat").Level == ProductHealthLevel.Green);
    Check.True(health.Components.Single(item => item.Key == "agent-ipc").Level == ProductHealthLevel.Yellow);
    Check.True(health.Components.Single(item => item.Key == "agent").Level == ProductHealthLevel.Yellow);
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
    Check.True(memories.Hits.All(hit => hit.Source is "Work" or "ChatGPT"));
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
    var coverage = fixture.Gateway().GetHealthAsync(false).AsTask().GetAwaiter().GetResult().Components.Single(item => item.Key == "coverage");
    Check.Contains("本地 Work / Codex", coverage.StatusZhCn); Check.Contains("尚未接入", coverage.ExplanationZhCn);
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
    var gateway = fixture.Gateway(); gateway.WriteAgentHeartbeat();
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
    var gateway = fixture.Gateway(); gateway.WriteAgentHeartbeat();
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

suite.Add("E55_TrayOpeningUsesCacheBeforeAsyncRefresh", () =>
{
    var root = FindRepositoryRoot(AppContext.BaseDirectory);
    var source = File.ReadAllText(Path.Combine(root,"src","AIMemoryAgent.Agent","Program.cs"));
    var opening = source.IndexOf("ContextMenuStrip!.Opening",StringComparison.Ordinal);
    var apply = source.IndexOf("ApplyMenuSnapshot(_menuSnapshot)",opening,StringComparison.Ordinal);
    var refresh = source.IndexOf("_ = RefreshMenuAsync()",opening,StringComparison.Ordinal);
    Check.True(opening>=0 && apply>opening && refresh>apply);
    var block = source[opening..refresh];
    Check.False(block.Contains("GetHealthAsync",StringComparison.Ordinal));
    Check.False(block.Contains("GetExtractionControlAsync",StringComparison.Ordinal));
});
suite.Add("E56_ManualGatewayRunsMultipleBoundedBatches", () =>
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
    Check.Equal(3,loaded.SchemaVersion); Check.Equal(7,loaded.UserIdleMinutes); Check.Equal(31,loaded.CpuStartThresholdPercent); Check.Equal(75,loaded.ManualRunItemBudget);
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
    Check.Equal(3,migrated.SchemaVersion); Check.True(migrated.StartupEnabled); Check.Equal(ExtractionPolicyMode.ManualOnly,migrated.ExtractionPolicy);
    Check.Equal(17,migrated.ExtractionBatchSize); Check.Equal(42,migrated.ExtractionPauseSeconds); Check.Equal("LegacyRender",migrated.HeavyProcessNames.Single());
    Check.Equal(ExtractionIntensity.Balanced,migrated.ExtractionIntensity); Check.Equal(5,migrated.UserIdleMinutes);
});
suite.Add("E64_StopManualRunAtDurableBatchBoundary", () =>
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
    Check.True(result.Succeeded); Check.Equal("已停止整理",result.TitleZhCn);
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
    Check.Equal(3, restarted.SchemaVersion); Check.Equal(ExtractionPolicyMode.LightLoad, restarted.ExtractionPolicy);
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
    Check.Equal(3, migrated.SchemaVersion); Check.Equal(ExtractionPolicyMode.LightLoad, migrated.ExtractionPolicy);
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
    Check.Contains("ProcessPriorityClass.BelowNormal", gateway); Check.Contains("process.PriorityClass = _original.Value", gateway);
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
    var agent = fixture.Gateway(detector, isAgentHost: true, candidateExtractor: new SlowNoCandidateExtractor(5));
    using var ipcWorker = new IpcWorkerHarness(agent);
    var settings = agent.GetSettingsAsync().AsTask().GetAwaiter().GetResult() with { ManualRunItemBudget = 100, ExtractionBatchSize = 25 };
    Check.True(agent.SaveSettingsAsync(settings).AsTask().GetAwaiter().GetResult().Succeeded);
    var client = fixture.Gateway(detector, isAgentHost: false);
    Check.True(ipcWorker.WaitUntilReady(client));
    var runTask = client.RunExtractionNowAsync(25).AsTask();
    Check.True(WaitUntil(() => client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun?.Scanned >= 25));
    Check.True(client.PauseExtractionAsync().AsTask().GetAwaiter().GetResult().Succeeded);
    var paused = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    Check.True(paused.IsPaused); Check.True(paused.CanStopManual); Check.True(paused.ManualRun!.IsActive);
    Check.True(client.StopExtractionNowAsync().AsTask().GetAwaiter().GetResult().Succeeded);
    var result = runTask.GetAwaiter().GetResult();
    Check.True(result.Succeeded); Check.Equal("已停止整理", result.TitleZhCn);
    var terminal = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    Check.True(terminal.IsPaused); Check.False(terminal.CanStopManual); Check.False(terminal.ManualRun!.IsActive);
});

suite.Add("E85_GuiReopenAndIpcReconnectRecoverActiveRun", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(140);
    var detector = new FixedWorkloadDetector(new ExtractionResourceSnapshot(5, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue, true, false, 140, new HashSet<string>(), 0, 0, true));
    var agent = fixture.Gateway(detector, isAgentHost: true, candidateExtractor: new SlowNoCandidateExtractor(8));
    using var ipcWorker = new IpcWorkerHarness(agent);
    var settings = agent.GetSettingsAsync().AsTask().GetAwaiter().GetResult() with { ManualRunItemBudget = 120, ExtractionBatchSize = 25 };
    agent.SaveSettingsAsync(settings).AsTask().GetAwaiter().GetResult();
    var firstClient = fixture.Gateway(detector, isAgentHost: false);
    Check.True(ipcWorker.WaitUntilReady(firstClient));
    var runTask = firstClient.RunExtractionNowAsync(25).AsTask();
    Check.True(WaitUntil(() => firstClient.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun?.Scanned >= 25));
    var before = firstClient.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun!;
    Thread.Sleep(120);
    var reopened = fixture.Gateway(detector, isAgentHost: false);
    var recovered = reopened.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    Check.Equal(before.RunId!, recovered.ManualRun!.RunId!); Check.True(recovered.ManualRun.IsActive);
    Check.True(recovered.ManualRun.DurableCompleted >= before.DurableCompleted);
    reopened.StopExtractionNowAsync().AsTask().GetAwaiter().GetResult();
    runTask.GetAwaiter().GetResult();
});

suite.Add("E86_ManualTargetFrozenWhileNewPendingIsCountedSeparately", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(100);
    var detector = new FixedWorkloadDetector(new ExtractionResourceSnapshot(5, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue, true, false, 100, new HashSet<string>(), 0, 0, true));
    var agent = fixture.Gateway(detector, isAgentHost: true, candidateExtractor: new SlowNoCandidateExtractor(12));
    using var ipcWorker = new IpcWorkerHarness(agent);
    var settings = agent.GetSettingsAsync().AsTask().GetAwaiter().GetResult() with { ManualRunItemBudget = 100, ExtractionBatchSize = 25 };
    agent.SaveSettingsAsync(settings).AsTask().GetAwaiter().GetResult();
    var client = fixture.Gateway(detector, isAgentHost: false);
    Check.True(ipcWorker.WaitUntilReady(client));
    var runTask = client.RunExtractionNowAsync(25).AsTask();
    Check.True(WaitUntil(() => client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun?.Scanned >= 25));
    var frozen = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun!.TargetAtStart;
    fixture.AppendConversation("conv-during-run", 20);
    agent.RunMaintenanceCycleAsync(false, false).GetAwaiter().GetResult();
    Check.True(WaitUntil(() => client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun?.DuringRunAdded >= 20));
    var after = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun!;
    Check.Equal(frozen, after.TargetAtStart); Check.True(after.DuringRunAdded >= 20);
    runTask.GetAwaiter().GetResult();
});

suite.Add("E87_ManualProgressIsMonotonicAndCrossesThreeBatches", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(90);
    var detector = new FixedWorkloadDetector(new ExtractionResourceSnapshot(5, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue, true, false, 90, new HashSet<string>(), 0, 0, true));
    var agent = fixture.Gateway(detector, isAgentHost: true, candidateExtractor: new SlowNoCandidateExtractor(4));
    using var ipcWorker = new IpcWorkerHarness(agent);
    var settings = agent.GetSettingsAsync().AsTask().GetAwaiter().GetResult() with { ManualRunItemBudget = 75, ExtractionBatchSize = 25 };
    agent.SaveSettingsAsync(settings).AsTask().GetAwaiter().GetResult();
    var client = fixture.Gateway(detector, isAgentHost: false);
    Check.True(ipcWorker.WaitUntilReady(client));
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
    var agent = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Agent", "Program.cs"));
    Check.Contains("Interval = 1_000", agent); Check.Contains("RunManualRunIpcWorkerAsync", agent); Check.Contains("_nextHeartbeat", agent);
    var tickStart = agent.IndexOf("private async Task TickAsync", StringComparison.Ordinal);
    var tickEnd = agent.IndexOf("private async Task RefreshMenuAsync", tickStart, StringComparison.Ordinal);
    Check.False(agent[tickStart..tickEnd].Contains("ProcessManualRunCommandsAsync", StringComparison.Ordinal));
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
    var client = fixture.Gateway(detector, isAgentHost: false);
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
suite.Add("E92_ProcessAliveWithoutIpcReadyIsNotHealthy", () =>
{
    using var fixture = SearchFixture.Create();
    var client = fixture.Gateway(null, isAgentHost: false);
    client.WriteAgentHeartbeat();
    var control = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    Check.True(control.AgentIpc!.AgentProcessAlive); Check.True(control.AgentIpc.AgentHeartbeatFresh);
    Check.False(control.AgentIpc.AgentIpcReady); Check.False(control.CanRunNow);
});

suite.Add("E93_GuiBeforeReadinessWaitsThenEnablesAfterHandshake", () =>
{
    using var fixture = SearchFixture.Create();
    var client = fixture.Gateway(null, isAgentHost: false);
    client.WriteAgentHeartbeat();
    Check.False(client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().CanRunNow);
    var store = new ManualRunIpcStore(fixture.ControlRoot);
    store.WriteReadiness("test-instance", DateTime.UtcNow, fixture.AgentPath);
    var ready = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    Check.True(ready.AgentIpc!.AgentProcessAlive); Check.True(ready.AgentIpc.AgentHeartbeatFresh);
    Check.True(ready.AgentIpc.AgentProtocolCompatible); Check.True(ready.AgentIpc.AgentIpcReady); Check.True(ready.CanRunNow);
});

suite.Add("E94_IpcDiesBeforeRunAckCreatesNoPseudoRun", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(20);
    var store = new ManualRunIpcStore(fixture.ControlRoot);
    store.WriteReadiness("dead-before-ack", DateTime.UtcNow, fixture.AgentPath);
    var client = fixture.Gateway(null, isAgentHost: false, ipcAckTimeout: TimeSpan.FromMilliseconds(150));
    client.WriteAgentHeartbeat();
    var result = client.RunExtractionNowAsync(25).AsTask().GetAwaiter().GetResult();
    Check.False(result.Succeeded); Check.Equal("EXTRACTION_AGENT_IPC_UNAVAILABLE", result.ErrorCode!);
    var status = store.ReadStatus();
    Check.False(status.IsActive); Check.True(status.RunId is null); Check.Equal(0, status.TargetAtStart);
    var control = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    Check.False(control.CanStopManual); Check.False(control.ManualRun!.IsActive);
});

suite.Add("E95_DisconnectAfterDurableCreationPreservesAndReconnectsRun", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(120);
    var detector = new FixedWorkloadDetector(new ExtractionResourceSnapshot(5, 8L * 1024 * 1024 * 1024, false, 0, long.MaxValue, true, false, 120, new HashSet<string>(), 0, 0, true));
    var agent = fixture.Gateway(detector, isAgentHost: true, candidateExtractor: new SlowNoCandidateExtractor(30));
    var settings = agent.GetSettingsAsync().AsTask().GetAwaiter().GetResult() with { ManualRunItemBudget = 100, ExtractionBatchSize = 25 };
    agent.SaveSettingsAsync(settings).AsTask().GetAwaiter().GetResult();
    var client = fixture.Gateway(detector, isAgentHost: false);
    using var firstWorker = new IpcWorkerHarness(agent);
    Check.True(firstWorker.WaitUntilReady(client));
    var runTask = client.RunExtractionNowAsync(25).AsTask();
    Check.True(WaitUntil(() => client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun?.Scanned >= 25));
    var before = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun!;
    Check.True(before.TargetAtStart > 0); Check.True(before.DurableCompleted <= before.TargetAtStart);
    firstWorker.Disconnect();
    Check.True(WaitUntil(() => client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun?.ConnectionInterrupted == true));
    var interrupted = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun!;
    Check.Equal(before.RunId!, interrupted.RunId!); Check.True(interrupted.DurableCompleted >= before.DurableCompleted);
    using var secondWorker = new IpcWorkerHarness(agent);
    Check.True(secondWorker.WaitUntilReady(client));
    var recovered = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().ManualRun!;
    Check.Equal(before.RunId!, recovered.RunId!); Check.False(recovered.ConnectionInterrupted);
    if (recovered.CanStop) client.StopExtractionNowAsync().AsTask().GetAwaiter().GetResult();
    runTask.GetAwaiter().GetResult();
});

suite.Add("E96_ProtocolMismatchDisablesAgentActions", () =>
{
    using var fixture = SearchFixture.Create();
    var store = new ManualRunIpcStore(fixture.ControlRoot);
    store.WriteReadiness("wrong-protocol", DateTime.UtcNow, fixture.AgentPath, protocolVersion: 999);
    var client = fixture.Gateway(null, isAgentHost: false);
    client.WriteAgentHeartbeat();
    var control = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    Check.True(control.AgentIpc!.AgentProcessAlive); Check.True(control.AgentIpc.AgentHeartbeatFresh);
    Check.False(control.AgentIpc.AgentProtocolCompatible); Check.False(control.AgentIpc.AgentIpcReady);
    Check.Equal("AGENT_IPC_PROTOCOL_MISMATCH", control.AgentIpc.ErrorCode!); Check.False(control.CanRunNow);
});

suite.Add("E97_StaleReadinessIsDetectedWithoutInventingRunState", () =>
{
    using var fixture = SearchFixture.Create();
    var store = new ManualRunIpcStore(fixture.ControlRoot);
    store.WriteReadiness("stale", DateTime.UtcNow.AddMinutes(-1), fixture.AgentPath, updatedUtc: DateTime.UtcNow.AddSeconds(-10));
    var client = fixture.Gateway(null, isAgentHost: false);
    client.WriteAgentHeartbeat();
    var control = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    Check.True(control.AgentIpc!.AgentProcessAlive); Check.True(control.AgentIpc.AgentProtocolCompatible);
    Check.False(control.AgentIpc.AgentIpcReady); Check.Equal("AGENT_IPC_NOT_READY", control.AgentIpc.ErrorCode!);
    Check.False(control.ManualRun!.IsActive); Check.True(control.ManualRun.RunId is null);
});

suite.Add("E98_StopDisabledWithoutValidDurableRunId", () =>
{
    using var fixture = SearchFixture.CreateLongConversation(10);
    var client = fixture.Gateway(null, isAgentHost: false);
    var control = client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult();
    Check.False(control.CanStopManual);
    var result = client.StopExtractionNowAsync().AsTask().GetAwaiter().GetResult();
    Check.True(result.Succeeded); Check.Contains("没有有效的耐久 Run-ID", result.ExplanationZhCn);
    var commands = Path.Combine(fixture.ControlRoot, "manual-run-ipc-v2", "commands");
    Check.Equal(0, Directory.EnumerateFiles(commands, "*.json").Count());
});

suite.Add("E99_ProgressInvariantRejectsCompletedBeyondImmutableTarget", () =>
{
    using var fixture = SearchFixture.Create();
    var store = new ManualRunIpcStore(fixture.ControlRoot);
    var started = DateTime.UtcNow;
    var valid = new ManualRunIpcStatus(2, "run-1", ManualRunIpcState.Running, started, started, 25, 25, 5,
        1, 5, 5, 0, 0, 5, 0, 5, 20, 0, null, 100, ManualRunIpcStore.CurrentProtocolVersion, "request-1");
    store.WriteStatus(valid);
    var threw = false;
    try { store.UpdateStatus(value => value with { DurableCompleted = 26 }); }
    catch (InvalidDataException) { threw = true; }
    Check.True(threw); Check.Equal(25, store.ReadStatus().TargetAtStart); Check.Equal(5, store.ReadStatus().DurableCompleted);
});

suite.Add("E100_DuplicateAgentPreventionAndBoundedRecoveryAreExplicit", () =>
{
    var root = FindRepositoryRoot(AppContext.BaseDirectory);
    var agent = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Agent", "Program.cs"));
    var gateway = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Gateway", "AIMemoryLibraryGateway.cs"));
    var recovery = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Gateway", "AgentRecoveryGuard.cs"));
    Check.Contains("Local\\\\AI-Memory-Agent-v1", agent); Check.Contains("if (!first) return", agent);
    Check.Contains("TryBeginAttempt", gateway); Check.Contains("MaximumAttempts = 3", recovery);
    Check.Contains("AttemptWindow = TimeSpan.FromMinutes(30)", recovery);
    Check.False(gateway.Contains("RestartOwnedAgent", StringComparison.Ordinal));
    Check.False(gateway.Contains("process.Kill", StringComparison.Ordinal));
});

suite.Add("E101_ZeroTargetRequestedPseudoRunIsRejected", () =>
{
    using var fixture = SearchFixture.Create();
    var store = new ManualRunIpcStore(fixture.ControlRoot);
    var now = DateTime.UtcNow;
    var rejected = false;
    try
    {
        store.WriteStatus(new ManualRunIpcStatus(2, "pseudo", ManualRunIpcState.Requested, null, now,
            0, 5000, 25, 0, 0, 0, 0, 0, 0, 0, 0, 5000, 0, null, 0,
            ManualRunIpcStore.CurrentProtocolVersion, null));
    }
    catch (InvalidDataException) { rejected = true; }
    Check.True(rejected);
    var recovered = store.ReadStatus();
    Check.False(recovered.IsActive); Check.True(recovered.RunId is null); Check.Equal(0, recovered.TargetAtStart);
});
suite.Add("E102_RunSnapshotAndAckCommitAtomicallyAgainstCancellation", () =>
{
    using var fixture = SearchFixture.Create();
    var store = new ManualRunIpcStore(fixture.ControlRoot);
    var cancelled = store.EnqueueStart(25);
    Check.True(store.CancelUnacknowledgedCommand(cancelled.CommandId));
    var now = DateTime.UtcNow;
    var cancelledStatus = new ManualRunIpcStatus(2, "run-cancelled", ManualRunIpcState.Running, now, now,
        25, 25, 25, 0, 0, 0, 0, 0, 0, 0, 0, 25, 0, null, 0,
        ManualRunIpcStore.CurrentProtocolVersion, cancelled.CommandId);
    var cancelledAck = new ManualRunIpcAck(2, ManualRunIpcStore.CurrentProtocolVersion, cancelled.CommandId,
        true, "run-cancelled", 25, 25, null, Environment.ProcessId, now);
    Check.False(store.TryCommitRunAndAck(cancelled, cancelledStatus, cancelledAck));
    Check.False(store.ReadStatus().IsActive); Check.True(store.ReadAck(cancelled.CommandId) is null);

    var accepted = store.EnqueueStart(25);
    var acceptedStatus = cancelledStatus with { RunId = "run-accepted", RequestId = accepted.CommandId };
    var acceptedAck = cancelledAck with { CommandId = accepted.CommandId, RunId = "run-accepted" };
    Check.True(store.TryCommitRunAndAck(accepted, acceptedStatus, acceptedAck));
    Check.False(store.CancelUnacknowledgedCommand(accepted.CommandId));
    Check.Equal("run-accepted", store.ReadStatus().RunId!);
    Check.Equal("run-accepted", store.ReadAck(accepted.CommandId)!.RunId!);
});suite.Add("E103_CommittedRunRecoversAckAcrossCrashWindow", () =>
{
    using var fixture = SearchFixture.Create();
    var store = new ManualRunIpcStore(fixture.ControlRoot);
    var command = store.EnqueueStart(25);
    var now = DateTime.UtcNow;
    store.WriteStatus(new ManualRunIpcStatus(2, "run-recovered", ManualRunIpcState.Running, now, now,
        25, 25, 25, 0, 0, 0, 0, 0, 0, 0, 0, 25, 0, null, 0,
        ManualRunIpcStore.CurrentProtocolVersion, command.CommandId));
    Check.False(store.CancelUnacknowledgedCommand(command.CommandId));
    var recovered = store.ReadAck(command.CommandId);
    Check.True(recovered is not null); Check.True(recovered!.Accepted);
    Check.Equal("run-recovered", recovered.RunId!); Check.Equal(25, recovered.TargetAtStart);
    Check.True(store.ReadStatus().IsActive);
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

suite.Add("E105_MissingAgentExecutableReportsPossibleSecurityQuarantine", () =>
{
    using var fixture = SearchFixture.Create();
    var store = new ManualRunIpcStore(fixture.ControlRoot);
    var missing = Path.Combine(fixture.ControlRoot, "missing-agent.exe");
    var health = store.InspectHealth(missing, Path.Combine(fixture.ControlRoot, "missing-heartbeat.json"));
    Check.False(health.AgentProcessAlive);
    Check.False(health.AgentExecutablePresent);
    Check.Equal("AGENT_EXECUTABLE_MISSING_OR_QUARANTINED", health.ErrorCode!);
    Check.Contains("安全软件", health.StateZhCn);
});

suite.Add("E106_AgentRecoveryBudgetPersistsAndStopsRespawnLoop", () =>
{
    using var fixture = SearchFixture.Create();
    var now = new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc);
    var guard = new AgentRecoveryGuard(fixture.ControlRoot);
    Check.True(guard.TryBeginAttempt(now).Allowed);
    Check.True(guard.TryBeginAttempt(now.AddSeconds(6)).Allowed);
    Check.True(guard.TryBeginAttempt(now.AddSeconds(40)).Allowed);
    var blocked = new AgentRecoveryGuard(fixture.ControlRoot).Inspect(now.AddMinutes(6));
    Check.False(blocked.Allowed);
    Check.Equal("AGENT_RESTART_LIMIT_REACHED", blocked.ErrorCode!);
    Check.Equal(3, blocked.AttemptsInWindow);
});

suite.Add("E107_HealthyHandshakeClearsRecoveryBudget", () =>
{
    using var fixture = SearchFixture.Create();
    var now = new DateTime(2026, 8, 27, 1, 0, 0, DateTimeKind.Utc);
    var guard = new AgentRecoveryGuard(fixture.ControlRoot);
    Check.True(guard.TryBeginAttempt(now).Allowed);
    guard.RecordReady(now.AddSeconds(1));
    var recovered = new AgentRecoveryGuard(fixture.ControlRoot).Inspect(now.AddSeconds(2));
    Check.True(recovered.Allowed);
    Check.Equal(0, recovered.AttemptsInWindow);
});

suite.Add("E108_StartupTaskHasNoAutomaticRestartAndMissingBinaryFailsClosed", () =>
{
    var root = FindRepositoryRoot(AppContext.BaseDirectory);
    var registrar = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Gateway", "WindowsStartupRegistrar.cs"));
    Check.Contains("RestartCount = 0", registrar);
    Check.False(registrar.Contains("RestartInterval", StringComparison.Ordinal));
    Check.Contains("AGENT_EXECUTABLE_MISSING_OR_QUARANTINED", registrar);
});

return suite.Run();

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
        Service = new SqliteSearchIndexService(IndexRoot, CanonicalRoot, MemoryRoot);
    }

    public string TruthRoot { get; }
    public string CanonicalRoot { get; }
    public string MemoryRoot { get; }
    public string IndexRoot { get; }
    public string ControlRoot => Path.Combine(MemoryRoot, "control");
    public string AgentPath => Path.Combine(IndexRoot, "agent.exe");
    public string IndexPath => Service.IndexPath;
    public string SettingsPath => Path.Combine(IndexRoot, "settings-v1.json");
    public SqliteSearchIndexService Service { get; }
    public AIMemoryLibraryGateway Gateway(bool resetAutoStabilityOnStartup = false) => Gateway(null, resetAutoStabilityOnStartup);
    public AIMemoryLibraryGateway Gateway(IWorkloadDetector? workloadDetector, bool resetAutoStabilityOnStartup = false,
        bool isAgentHost = true, IMemoryCandidateExtractor? candidateExtractor = null, TimeSpan? ipcAckTimeout = null)
    {
        var paths = new ProductPaths(TruthRoot, Path.Combine(TruthRoot, "raw"), CanonicalRoot, MemoryRoot, IndexRoot, Path.Combine(MemoryRoot, "control"), SettingsPath);
        return new AIMemoryLibraryGateway(paths, Path.Combine(IndexRoot, "agent.exe"), resetAutoStabilityOnStartup: resetAutoStabilityOnStartup,
            workloadDetector: workloadDetector, isAgentHost: isAgentHost, candidateExtractor: candidateExtractor, ipcAckTimeout: ipcAckTimeout);
    }

    public void AppendConversation(string id, int count)
    {
        var start = new DateTime(2026, 8, 26, 1, 0, 0, DateTimeKind.Utc);
        var specs = Enumerable.Range(1, count).Select(index => ($"msg-{id}-{index}", index % 2 == 0 ? "assistant" : "user", $"new pending {index}")).ToArray();
        WriteConversation(id, "Work", "none", start, specs);
    }
    public static SearchFixture Create(bool includeLarge = false)
    {
        var fixture = new SearchFixture(new TemporaryDirectory());
        fixture.WriteCorpus(includeLarge);
        fixture.Rebuild();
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
    private void WriteCorpus(bool includeLarge)
    {
        WriteConversation("conv-work", "Work", "SampleProject", new DateTime(2026, 8, 10, 1, 0, 0, DateTimeKind.Utc),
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
            "SampleProject",
            0.9,
            8,
            false,
            new DateTime(2026, 8, 10, 1, 0, 0, DateTimeKind.Utc),
            [evidence]);
        var eventEvidence = new MemorySourceReference("conv-jp", "msg-jp", "sha256:source-msg-jp", ["rawref:test:conv-jp:g1:0-99"]);
        var timeline = new MemoryCandidate(MemoryKind.Event, "记录服用了レボセチリジン", "Medical", 0.85, 8, false,
            new DateTime(2026, 8, 20, 1, 0, 0, DateTimeKind.Utc), [eventEvidence]);
        new MemoryEngine(new FileMemoryRepository(MemoryRoot)).RegisterCandidates([candidate, timeline]);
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
        new CanonicalWriter(CanonicalRoot).WriteConversation(conversation, "rawsnap_phase_e");
    }

    public void Dispose() => _temp.Dispose();
}

file sealed class IpcWorkerHarness : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private bool _disconnected;

    public IpcWorkerHarness(AIMemoryLibraryGateway agent) =>
        _worker = Task.Run(() => agent.RunManualRunIpcWorkerAsync(_stop.Token));

    public bool WaitUntilReady(AIMemoryLibraryGateway client, int timeoutMilliseconds = 5000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMilliseconds)
        {
            if (client.GetExtractionControlAsync().AsTask().GetAwaiter().GetResult().AgentIpc?.AgentIpcReady == true) return true;
            Thread.Sleep(20);
        }
        return false;
    }

    public void Disconnect()
    {
        if (_disconnected) return;
        _disconnected = true;
        _stop.Cancel();
        try { _worker.Wait(TimeSpan.FromSeconds(3)); } catch { }
    }

    public void Dispose()
    {
        Disconnect();
        _stop.Dispose();
    }
}file sealed class SlowNoCandidateExtractor(int delayMilliseconds) : IMemoryCandidateExtractor
{
    public IReadOnlyList<MemoryCandidate> Extract(ExtractionInput input)
    {
        Thread.Sleep(delayMilliseconds);
        return [];
    }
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
