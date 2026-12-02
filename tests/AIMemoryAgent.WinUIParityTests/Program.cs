using AIMemoryAgent.Access;
using AIMemoryAgent.Gateway;
using AIMemoryAgent.Presentation;
using AIMemoryAgent.Testing;
using AIMemoryAgent.WinUI;

var suite = new TestSuite("WinUIParity");

suite.Add("SourceCoverageTextFollowsGatewayAndSharedLabels", () =>
{
    var gateway = new FakeGateway
    {
        SourceCoverage =
        [
            new("source-openai-local", SourceLabels.DisplayName("work"), ProductHealthLevel.Green, "已收录", null, ""),
            new("source-web-export", SourceLabels.DisplayName("web-export"), ProductHealthLevel.Green, "未配置", null, "")
        ]
    };
    string Summary() => SourceCoverageText.Summary(gateway.GetSourceCoverageAsync().GetAwaiter().GetResult());
    Check.Equal("本地 Work / Codex：已收录 · 网页导出：未配置", Summary());
    gateway.SourceCoverage = [gateway.SourceCoverage[0], gateway.SourceCoverage[1] with { StatusZhCn = "目录不存在" }];
    Check.Equal("本地 Work / Codex：已收录 · 网页导出：目录不存在", Summary());
    Check.Equal("本地 Work / Codex", SourceLabels.DisplayName("openai-local"));
    Check.Equal("ChatGPT 网页", SourceLabels.DisplayName("web-export-chatgpt"));
    Check.Equal("Claude 网页", SourceLabels.DisplayName("web-export-claude"));
    Check.Equal("Gemini 网页", SourceLabels.DisplayName("web-export-gemini"));
});

suite.Add("P01_DefaultFilterCoversCorpusAndUnlimitedDate", () =>
{
    var state = LibraryFilterState.Default;
    Check.Equal(4, state.ContentTypes.Count); Check.True(state.DateFrom is null); Check.True(state.DateTo is null);
});

suite.Add("P02_ApplyFilterCarriesSourceTypeRoleAndDates", () =>
{
    var gateway = new FakeGateway(); using var controller = new LibrarySearchController(gateway);
    var filter = LibraryFilterState.Default with
    {
        Query = "needle", SearchMode = LibrarySearchMode.Fuzzy,
        ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.Timeline },
        Sources = new HashSet<string> { "work" }, Roles = new HashSet<LibraryRole> { LibraryRole.User },
        DateFrom = new DateOnly(2026, 8, 1), DateTo = new DateOnly(2026, 8, 27)
    };
    controller.ApplyAsync(filter).GetAwaiter().GetResult();
    Check.Equal("needle", gateway.LastSearch!.Query); Check.True(gateway.LastSearch.Sources.Contains("work"));
    Check.True(gateway.LastSearch.ContentTypes.Contains(LibraryContentType.Timeline)); Check.True(gateway.LastSearch.Roles.Contains(LibraryRole.User));
    Check.Equal(new DateOnly(2026, 8, 1), gateway.LastSearch.DateFrom!.Value);
});

suite.Add("P03_ResetClearsQueryDatesFacetsRoleAndSort", () =>
{
    var gateway = new FakeGateway(); using var controller = new LibrarySearchController(gateway);
    controller.ApplyAsync(LibraryFilterState.Default with { Query = "x", DateFrom = DateOnly.FromDateTime(DateTime.Today),
        Sources = new HashSet<string> { "work" }, Sort = LibrarySort.Newest }).GetAwaiter().GetResult();
    controller.ResetAsync().GetAwaiter().GetResult();
    var request = gateway.LastSearch!; Check.Equal("", request.Query); Check.True(request.DateFrom is null && request.DateTo is null);
    Check.Equal(0, request.Sources.Count); Check.Equal(LibrarySort.Relevance, request.Sort);
});

suite.Add("VaultSwitchRefreshDropsCachedResultsBeforeNewSearchCompletes", () =>
{
    var gateway = new FakeGateway();
    using var controller = new LibrarySearchController(gateway);
    var filter = LibraryFilterState.Default with { Query = "合成旧记忆", Page = 3 };
    controller.ApplyAsync(filter).GetAwaiter().GetResult();
    Check.Equal(1, controller.State.Response!.TotalCount);

    var response = new TaskCompletionSource<SearchResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
    gateway.SearchHandler = (_, _) => response.Task;
    var refresh = controller.RefreshAfterVaultSwitchAsync();
    Check.True(controller.State.IsBusy);
    Check.True(controller.State.Response is null);
    Check.Equal(filter.Query, gateway.LastSearch!.Query);
    Check.Equal(1, gateway.LastSearch.Page);
    response.SetResult(FakeGateway.Response(filter.Query) with { TotalCount = 0, Hits = [] });
    refresh.GetAwaiter().GetResult();
    Check.Equal(0, controller.State.Response!.TotalCount);
});

suite.Add("P04_NewerSearchCancelsStaleSearch", () =>
{
    var gateway = new FakeGateway
    {
        SearchHandler = async (request, token) =>
        {
            if (request.Query == "slow") await Task.Delay(500, token);
            return FakeGateway.Response(request.Query);
        }
    };
    using var controller = new LibrarySearchController(gateway);
    var slow = controller.ApplyAsync(LibraryFilterState.Default with { Query = "slow" });
    Thread.Sleep(20);
    var fast = controller.ApplyAsync(LibraryFilterState.Default with { Query = "fast" });
    Task.WhenAll(slow, fast).GetAwaiter().GetResult();
    Check.Equal("fast", controller.State.Filter.Query); Check.Equal("fast", controller.State.Response!.Hits[0].Title);
});

suite.Add("P04b_DisposedControllersRejectLateResponses", () =>
{
    var searchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var searchRelease = new TaskCompletionSource<SearchResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
    var searchGateway = new FakeGateway { SearchHandler = async (_, _) => { searchStarted.SetResult(); return await searchRelease.Task; } };
    var search = new LibrarySearchController(searchGateway);
    var searchTask = search.ApplyAsync(LibraryFilterState.Default with { Query = "late" });
    searchStarted.Task.GetAwaiter().GetResult();
    search.Dispose();
    searchRelease.SetResult(FakeGateway.Response("late"));
    searchTask.GetAwaiter().GetResult();
    Check.True(search.State.Response is null);

    var readerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var readerRelease = new TaskCompletionSource<ConversationView>(TaskCreationOptions.RunContinuationsAsynchronously);
    var readerGateway = new FakeGateway { ConversationHandler = async (_, _) => { readerStarted.SetResult(); return await readerRelease.Task; } };
    var reader = new ConversationReaderController(readerGateway);
    var readerTask = reader.OpenHitAsync(FakeGateway.Response("late").Hits[0], "late", LibrarySearchMode.Exact);
    readerStarted.Task.GetAwaiter().GetResult();
    reader.Dispose();
    readerRelease.SetResult(new ConversationView("late", "late", "work", "project", DateTime.UtcNow, DateTime.UtcNow,
        "local", "m1", Array.Empty<ConversationMessageView>(), Array.Empty<RelatedMemoryView>(), 0, false, false));
    readerTask.GetAwaiter().GetResult();
    Check.True(reader.State.Conversation is null);
});

suite.Add("P04a_ReturnedFacetsRemainReachableAndDraftSurvivesResponses", () =>
{
    var draft = new LibraryFacetDraft();
    foreach (var count in new[] { 0, 1, 12, 13, 100, 200 })
    {
        var facets = Enumerable.Range(1, count).Select(index => new FacetValue($"s{index}", $"S{index}", index)).ToArray();
        var presented = draft.PresentSources(facets);
        Check.Equal(count, presented.Count);
        if (count > 0) Check.Equal($"s{count}", presented[^1].Key);
    }

    draft.ReplaceSources(new[] { "P" });
    var absent = draft.PresentSources(Array.Empty<FacetValue>());
    Check.Equal(1, absent.Count); Check.Equal("P", absent[0].Key); Check.True(absent[0].Selected);
    var reordered = draft.PresentSources(new[] { new FacetValue("Q", "Q", 2), new FacetValue("P", "P", 1) });
    Check.True(reordered.Single(facet => facet.Key == "P").Selected);
    var unresolvedProject = draft.PresentProjects(new[] { new FacetValue("none", "未分类", 1) }).Single();
    Check.Equal("none", unresolvedProject.Key); Check.Equal("项目未解析", unresolvedProject.DisplayName);

    var gateway = new FakeGateway(); using var controller = new LibrarySearchController(gateway);
    controller.ApplyAsync(draft.ApplyTo(LibraryFilterState.Default with { Query = "none" })).GetAwaiter().GetResult();
    Check.True(gateway.LastSearch!.Sources.Contains("P"));
    draft.ReplaceSources(new[] { "draft-only" });
    controller.GoToPageAsync(2).GetAwaiter().GetResult();
    Check.True(gateway.LastSearch!.Sources.Contains("P")); Check.False(gateway.LastSearch.Sources.Contains("draft-only"));
    controller.ApplyAsync(draft.ApplyTo(controller.State.Filter with { Query = "" })).GetAwaiter().GetResult();
    Check.True(gateway.LastSearch!.Sources.Contains("draft-only"));
    draft.Reset(); controller.ResetAsync().GetAwaiter().GetResult();
    Check.Equal(0, draft.PresentSources(Array.Empty<FacetValue>()).Count); Check.Equal(0, gateway.LastSearch!.Sources.Count);
});

suite.Add("P05_ResultOpensCenteredSixtyOneMessageWindow", () =>
{
    var gateway = new FakeGateway(); using var controller = new ConversationReaderController(gateway);
    var hit = FakeGateway.Response("needle").Hits[0];
    controller.OpenHitAsync(hit, "needle", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.Equal("m70", gateway.LastConversation!.FocusMessageId!); Check.Equal(61, gateway.LastConversation.WindowSize);
    Check.Equal(61, controller.State.Conversation!.Messages.Count); Check.Equal("m70", controller.State.FocusMessageId!);
});

suite.Add("P05a_ConversationWindowsClampAndSequentiallyCoverLongConversation", () =>
{
    foreach (var count in new[] { 1, 60, 61, 62, 260 })
    {
        var gateway = new FakeGateway { ConversationMessageCount = count };
        using var controller = new ConversationReaderController(gateway);
        var hit = FakeGateway.Response("").Hits[0] with { ConversationId = $"c{count}", MessageId = "m1" };
        controller.OpenHitAsync(hit, "", LibrarySearchMode.Exact).GetAwaiter().GetResult();
        var covered = new HashSet<int>(controller.State.Conversation!.Messages.Select(message => message.Sequence));
        var guard = 0;
        while (controller.State.Conversation!.HasLaterMessages && guard++ < 10)
        {
            var before = controller.State.Conversation.Messages.Select(message => message.Sequence).ToHashSet();
            Check.True(controller.NavigateWindowAsync(ConversationWindowDirection.Later).GetAwaiter().GetResult());
            var after = controller.State.Conversation!.Messages.Select(message => message.Sequence).ToHashSet();
            if (controller.State.Conversation.HasLaterMessages) Check.Equal(1, before.Intersect(after).Count());
            covered.UnionWith(after);
        }
        Check.Equal(count, covered.Count); Check.False(controller.State.Conversation!.HasLaterMessages); Check.True(guard < 10);
        while (controller.State.Conversation.HasEarlierMessages && guard++ < 20)
        {
            var before = controller.State.Conversation.Messages.Select(message => message.Sequence).ToHashSet();
            Check.True(controller.NavigateWindowAsync(ConversationWindowDirection.Earlier).GetAwaiter().GetResult());
            var after = controller.State.Conversation!.Messages.Select(message => message.Sequence).ToHashSet();
            if (controller.State.Conversation.HasEarlierMessages) Check.Equal(1, before.Intersect(after).Count());
        }
        Check.False(controller.State.Conversation.HasEarlierMessages); Check.Equal(1, controller.State.Conversation.Messages[0].Sequence);
        Check.Equal(count <= 61 ? 1 : count == 62 ? 3 : 9, gateway.ConversationRequests.Count);
        Check.True(gateway.ConversationRequests.All(request => request.WindowSize == 61));
    }

    var missing = new FakeGateway { ConversationMessageCount = 0 };
    using var missingController = new ConversationReaderController(missing);
    missingController.OpenHitAsync(FakeGateway.Response("").Hits[0], "", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.Equal("CONVERSATION_OPEN_FAILED", missingController.State.ErrorCode!);
});

suite.Add("P06_PreviousNextUsesStableMatchIdentity", () =>
{
    var gateway = new FakeGateway { Match = new ConversationMatchView("m90", 90) };
    using var controller = new ConversationReaderController(gateway);
    controller.OpenHitAsync(FakeGateway.Response("needle").Hits[0], "needle", LibrarySearchMode.Fuzzy).GetAwaiter().GetResult();
    Check.True(controller.NavigateMatchAsync(ConversationMatchDirection.Next).GetAwaiter().GetResult());
    Check.Equal("m70", gateway.LastMatch!.CurrentMessageId); Check.Equal(ConversationMatchDirection.Next, gateway.LastMatch.Direction);
    Check.Equal("m90", gateway.LastConversation!.FocusMessageId!); Check.Equal(90, gateway.LastConversation.CenterSequence!.Value);
});

suite.Add("P06a_ContextNavigationIsIndependentFromMatchesAndMarksReadingAnchor", () =>
{
    var gateway = new FakeGateway { ConversationMessageCount = 260, ConversationBody = index => index == 130 ? "only needle" : $"message {index}" };
    using var controller = new ConversationReaderController(gateway);
    var hit = FakeGateway.Response("needle").Hits[0] with { ConversationId = "long", MessageId = "m130" };
    controller.OpenHitAsync(hit, "needle", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.True(controller.NavigateWindowAsync(ConversationWindowDirection.Later).GetAwaiter().GetResult());
    var anchor = controller.State.Conversation!.Messages.Single(message => message.MessageId == controller.State.FocusMessageId);
    Check.False(anchor.IsMatch); Check.True(controller.NavigateWindowAsync(ConversationWindowDirection.Earlier).GetAwaiter().GetResult());

    var noQuery = new FakeGateway { ConversationMessageCount = 62 };
    using var noQueryController = new ConversationReaderController(noQuery);
    noQueryController.OpenHitAsync(FakeGateway.Response("").Hits[0] with { MessageId = "m1" }, "", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.False(noQueryController.NavigateMatchAsync(ConversationMatchDirection.Next).GetAwaiter().GetResult());
    Check.True(noQueryController.NavigateWindowAsync(ConversationWindowDirection.Later).GetAwaiter().GetResult());
});

suite.Add("P06b_LateOldMatchCannotReplaceNewConversation", () =>
{
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var delayed = new TaskCompletionSource<ConversationMatchView?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var gateway = new FakeGateway
    {
        MatchHandler = async (_, _) => { started.SetResult(); return await delayed.Task; }
    };
    using var controller = new ConversationReaderController(gateway);
    controller.OpenHitAsync(FakeGateway.Response("needle").Hits[0] with { ConversationId = "old" }, "needle", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    var oldNavigation = controller.NavigateMatchAsync(ConversationMatchDirection.Next);
    started.Task.GetAwaiter().GetResult();
    controller.OpenHitAsync(FakeGateway.Response("").Hits[0] with { ConversationId = "new", MessageId = "m1" }, "", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    delayed.SetResult(new ConversationMatchView("m90", 90));
    oldNavigation.GetAwaiter().GetResult();
    Check.Equal("new", controller.State.Conversation!.ConversationId);
    Check.False(gateway.ConversationRequests.Any(request => request.ConversationId == "old" && request.FocusMessageId == "m90"));
});

suite.Add("P07_TimelineOpensReadableRecord", () =>
{
    var gateway = new FakeGateway(); using var controller = new ConversationReaderController(gateway);
    var hit = FakeGateway.Response("timeline").Hits[0] with { ContentType = LibraryContentType.Timeline, ConversationId = null, MessageId = null };
    controller.OpenHitAsync(hit, "timeline", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.Equal(ReaderPresentationKind.Record, controller.State.Kind); Check.Contains("timeline", controller.State.Record!.Body);
});

suite.Add("P07a_RecordSourceRequiresExactReturnedFocusAndCanReturn", () =>
{
    var record = new LibraryRecordView("record-1", LibraryContentType.LongTermMemory, "记忆", DateTime.UtcNow,
        "work", "project", "active", "body", "c1", "m70", "memory-1", "content-hash", new[] { "raw-70" });
    var gateway = new FakeGateway { RecordHandler = (_, _) => Task.FromResult(record) };
    using var controller = new ConversationReaderController(gateway);
    var hit = FakeGateway.Response("needle").Hits[0] with { DocumentId = "record-1", ContentType = LibraryContentType.LongTermMemory };
    controller.OpenHitAsync(hit, "needle", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.True(controller.OpenRecordSourceAsync().GetAwaiter().GetResult());
    Check.Equal("c1", gateway.LastConversation!.ConversationId); Check.Equal("m70", gateway.LastConversation.FocusMessageId!);
    Check.Equal(ReaderPresentationKind.Conversation, controller.State.Kind); Check.Equal("m70", controller.State.FocusMessageId!);
    Check.True(controller.ReturnToRecord()); Check.Equal(ReaderPresentationKind.Record, controller.State.Kind);
    Check.Equal("record-1", controller.State.Record!.DocumentId); Check.Equal("needle", controller.State.Query);

    var missing = record with { ConversationId = null, FocusMessageId = null };
    gateway.RecordHandler = (_, _) => Task.FromResult(missing);
    controller.OpenHitAsync(hit, "needle", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.False(controller.OpenRecordSourceAsync().GetAwaiter().GetResult());
    Check.Equal("SOURCE_REFERENCE_NOT_PROVIDED", controller.State.ErrorCode!);

    var mismatched = record with { FocusMessageId = "m999" };
    gateway.RecordHandler = (_, _) => Task.FromResult(mismatched);
    controller.OpenHitAsync(hit, "needle", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.False(controller.OpenRecordSourceAsync().GetAwaiter().GetResult());
    Check.Equal("SOURCE_FOCUS_NOT_FOUND", controller.State.ErrorCode!);
});

suite.Add("P07c_RecordSourceCarriesBlockAnchorAndOriginalHighlight", () =>
{
    const string block = "~~~csharp\n合成证据目标\n~~~";
    const string body = "原始正文。\n~~~text\n第一块\n~~~\n" + block + "\n原始结尾。";
    var anchor = new ConversationBlockAnchor(2, "source-70");
    var highlight = new ConversationBlockHighlight(body.IndexOf(block, StringComparison.Ordinal), block.Length);
    var record = new LibraryRecordView("block-record", LibraryContentType.LongTermMemory, "记忆", DateTime.UtcNow,
        "work", "project", "active", "合成记忆", "c1", "m70", "memory-1", "content-hash", [], FocusBlock: anchor);
    var gateway = new FakeGateway
    {
        RecordHandler = (_, _) => Task.FromResult(record),
        ConversationHandler = (request, _) => Task.FromResult(new ConversationView("c1", "合成对话", "work", "project",
            DateTime.UtcNow, DateTime.UtcNow, "local", "m70",
            [new ConversationMessageView("m70", 70, LibraryRole.User, DateTime.UtcNow, body, true, false, anchor.SourceHash,
                [], request.FocusBlock == anchor ? highlight : null)], []))
    };
    using var controller = new ConversationReaderController(gateway);
    var hit = FakeGateway.Response("").Hits[0] with { DocumentId = "block-record", ContentType = LibraryContentType.LongTermMemory };
    controller.OpenHitAsync(hit, "", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.True(controller.OpenRecordSourceAsync().GetAwaiter().GetResult());
    Check.Equal(anchor, gateway.LastConversation!.FocusBlock!);
    Check.Equal("m70", controller.State.FocusMessageId!);
    var message = controller.State.Conversation!.Messages.Single();
    Check.Equal(highlight, message.BlockHighlight!);
    Check.Equal(block, message.Body.Substring(message.BlockHighlight!.Start, message.BlockHighlight.Length));
    Check.True(controller.ReturnToRecord());
    Check.Equal(anchor, controller.State.Record!.FocusBlock!);
});

suite.Add("P07b_LateRecordSourceCannotReplaceNewRecord", () =>
{
    var oldRecord = new LibraryRecordView("old", LibraryContentType.LongTermMemory, "old", DateTime.UtcNow,
        "work", "project", "candidate", "old body", "old-conversation", "m70", "memory-old", "hash", Array.Empty<string>());
    var newRecord = oldRecord with { DocumentId = "new", Title = "new", ConversationId = null, FocusMessageId = null };
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var delayed = new TaskCompletionSource<ConversationView>(TaskCreationOptions.RunContinuationsAsynchronously);
    var gateway = new FakeGateway
    {
        RecordHandler = (request, _) => Task.FromResult(request.DocumentId == "old" ? oldRecord : newRecord),
        ConversationHandler = async (_, _) => { started.SetResult(); return await delayed.Task; }
    };
    using var controller = new ConversationReaderController(gateway);
    var hit = FakeGateway.Response("").Hits[0] with { ContentType = LibraryContentType.LongTermMemory, DocumentId = "old" };
    controller.OpenHitAsync(hit, "", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    var oldSource = controller.OpenRecordSourceAsync();
    started.Task.GetAwaiter().GetResult();
    controller.OpenHitAsync(hit with { DocumentId = "new" }, "new-query", LibrarySearchMode.Fuzzy).GetAwaiter().GetResult();
    delayed.SetResult(new ConversationView("old-conversation", "old", "work", "project", DateTime.UtcNow, DateTime.UtcNow,
        "local", "m70", new[] { new ConversationMessageView("m70", 70, LibraryRole.User, DateTime.UtcNow, "body", true, false, "hash", Array.Empty<string>()) },
        Array.Empty<RelatedMemoryView>(), 1, false, false));
    oldSource.GetAwaiter().GetResult();
    Check.Equal(ReaderPresentationKind.Record, controller.State.Kind); Check.Equal("new", controller.State.Record!.DocumentId);
    Check.Equal("new-query", controller.State.Query);
});

suite.Add("P07c_ExistingEvidenceAndWindowRelatedArePresentedHonestly", () =>
{
    var message = new ConversationMessageView("m1", 1, LibraryRole.User, DateTime.UtcNow, "<script>alert(1)</script>",
        true, false, "source-hash", new[] { "raw-a", "raw-b" });
    var messageEvidence = LibraryEvidencePresentation.Message(message);
    Check.Contains("消息来源哈希：source-hash", messageEvidence); Check.Contains("raw-a", messageEvidence);
    var record = new LibraryRecordView("project", LibraryContentType.ProjectRecord, "项目", DateTime.UtcNow, "work", "none", null,
        "body", null, null, null, "record-hash", Array.Empty<string>());
    Check.Contains("消息级来源：未提供", LibraryEvidencePresentation.Record(record));
    Check.Contains("当前记忆内容哈希", LibraryEvidencePresentation.Record(record with { MemoryId = "memory-1" }));

    var related = new[]
    {
        new RelatedMemoryView("memory-1", LibraryContentType.LongTermMemory, "<b>plain text</b>", "active", DateTime.UtcNow),
        new RelatedMemoryView("memory-1", LibraryContentType.Timeline, "<b>plain text</b>", "active", DateTime.UtcNow),
        new RelatedMemoryView("memory-2", LibraryContentType.LongTermMemory, "candidate", "candidate", DateTime.UtcNow)
    };
    var presented = LibraryEvidencePresentation.Related(related);
    Check.Equal(2, presented.Count); Check.Contains("长期记忆", presented[0].TypesZhCn); Check.Contains("时间线投影", presented[0].TypesZhCn);
    Check.Contains("不等于人工核实", presented[0].StatusZhCn); Check.Contains("尚未核实", presented[1].StatusZhCn);
    Check.Equal("<b>plain text</b>", presented[0].Statement);

    var many = Enumerable.Range(1, 250).Select(index => new RelatedMemoryView($"m{index}", LibraryContentType.LongTermMemory,
        $"statement {index}", "candidate", DateTime.UtcNow)).ToArray();
    Check.Equal(250, LibraryEvidencePresentation.Related(many).Count);
    var root = RepositoryRoot(); var page = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "ReaderPage.cs"));
    Check.Contains("TextBlock Text=\"{Binding Statement}\"", page); Check.False(page.Contains("WebView", StringComparison.Ordinal));
    Check.Contains("关联记忆（仅当前窗口）", page); Check.Contains("_recordReturnOffset", page);
});

suite.Add("P07d_WindowChangeReplacesRelatedProjection", () =>
{
    var gateway = new FakeGateway { RelatedMemories = new[] { new RelatedMemoryView("memory-1", LibraryContentType.LongTermMemory, "one", "active", DateTime.UtcNow) } };
    using var controller = new ConversationReaderController(gateway);
    controller.OpenHitAsync(FakeGateway.Response("").Hits[0] with { ConversationId = "one", MessageId = "m1" }, "", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.Equal(1, controller.State.Conversation!.RelatedMemories.Count);
    gateway.RelatedMemories = Array.Empty<RelatedMemoryView>();
    controller.OpenHitAsync(FakeGateway.Response("").Hits[0] with { ConversationId = "two", MessageId = "m1" }, "", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.Equal(0, controller.State.Conversation!.RelatedMemories.Count);
});

suite.Add("P08_ExactAndFuzzyHighlightingIsDeterministic", () =>
{
    var exact = LexicalHighlighting.Find("alpha needle omega", "needle", LibrarySearchMode.Exact);
    Check.Equal(1, exact.Count); Check.Equal(6, exact[0].Start); Check.Equal(6, exact[0].Length);
    var fuzzy = LexicalHighlighting.Find("alpha beta alpha", "alpha beta", LibrarySearchMode.Fuzzy);
    Check.Equal(3, fuzzy.Count); Check.Equal(0, fuzzy[0].Start); Check.Equal(6, fuzzy[1].Start);
});

suite.Add("P09_LightStatusRefreshDoesNotRunFullHealth", () =>
{
    var gateway = new FakeGateway(); using var controller = new StatusController(gateway);
    controller.RefreshLightAsync().GetAwaiter().GetResult();
    Check.Equal(1, gateway.ControlCalls); Check.Equal(0, gateway.HealthCalls);
});

suite.Add("P10_FullStatusRefreshSeparatesHealthAndControl", () =>
{
    var gateway = new FakeGateway(); using var controller = new StatusController(gateway);
    controller.RefreshFullAsync(true).GetAwaiter().GetResult();
    Check.Equal(1, gateway.HealthCalls); Check.Equal(1, gateway.ControlCalls); Check.Equal(ProductHealthLevel.Green, controller.State.Health!.Level);
});

suite.Add("RefreshStatusButtonReloadsModelAndClearsResolvedUpgradeErrors", () =>
{
    const string pending = "CANONICAL_RULE_UPGRADE_PENDING";
    var upgrading = true;
    var gateway = new FakeGateway
    {
        SearchHandler = (request, _) => upgrading
            ? Task.FromException<SearchResponse>(new CodedTestException(pending))
            : Task.FromResult(FakeGateway.Response(request.Query)),
        IndexStatusHandler = _ => Task.FromException<SearchIndexStatus>(new CodedTestException("INDEX_BUSY"))
    };
    gateway.ModelStatus = gateway.ModelStatus with { Notice = "请等待标准对话重建。", ErrorCode = pending };
    using var status = new StatusController(gateway);
    using var search = new LibrarySearchController(gateway);
    var filter = LibraryFilterState.Default with { Query = "合成升级查询" };
    search.ApplyAsync(filter).GetAwaiter().GetResult();
    status.RefreshFullAsync(false).GetAwaiter().GetResult();
    Check.Equal(pending, search.State.ErrorCode!);
    Check.Equal(pending, status.State.ModelStatus!.ErrorCode!);
    Check.Equal("INDEX_BUSY", status.State.ErrorCode!);

    upgrading = false;
    gateway.IndexStatusHandler = null;
    gateway.ModelStatus = gateway.ModelStatus with { Notice = null, ErrorCode = null, PendingConversations = 387, Spent = 0.05m };
    StatusPageRefresh.RunAsync(status, search, true, false, CancellationToken.None).GetAwaiter().GetResult();
    Check.Equal(2, gateway.ModelStatusCalls);
    Check.Equal(387, status.State.ModelStatus!.PendingConversations);
    Check.Equal(0.05m, status.State.ModelStatus.Spent);
    Check.True(status.State.ModelStatus.Notice is null && status.State.ErrorZhCn is null);
    Check.True(status.State.IndexStatus!.Readable);
    Check.True(search.State.ErrorCode is null && search.State.ErrorZhCn is null && search.State.Response is not null);
    Check.Equal(filter.Query, gateway.LastSearch!.Query);

    var page = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "AIMemoryAgent.WinUI", "StatusPage.cs"));
    Check.Contains("refresh.Click += async (_, _) => await RefreshStatusAsync();", page);
    Check.Contains("RenderModelStatus(state);", page);
    var searchPage = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "AIMemoryAgent.WinUI", "SearchPage.cs"));
    Check.Contains("state.ErrorZhCn is null && _notice.Title == \"检索失败\") _notice.IsOpen = false", searchPage);
});

suite.Add("MaintenanceCompletionRefreshesModelAndUnblocksSearchAfterOlderRead", () =>
{
    const string pending = "CANONICAL_RULE_UPGRADE_PENDING";
    var stale = new TaskCompletionSource<ModelExtractionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
    var upgrading = true;
    var searchCalls = 0;
    var gateway = new FakeGateway
    {
        ModelStatusHandler = token => stale.Task.WaitAsync(token),
        SearchHandler = (request, _) =>
        {
            searchCalls++;
            return upgrading ? Task.FromException<SearchResponse>(new CodedTestException(pending))
                : Task.FromResult(FakeGateway.Response(request.Query));
        }
    };
    using var status = new StatusController(gateway);
    using var search = new LibrarySearchController(gateway);
    search.ApplyAsync(LibraryFilterState.Default with { Query = "合成后台查询" }).GetAwaiter().GetResult();
    var beforeUpgrade = status.RefreshFullAsync(false);
    Check.Equal(1, gateway.ModelStatusCalls);
    Check.Equal(pending, search.State.ErrorCode!);

    upgrading = false;
    gateway.ModelStatusHandler = null;
    gateway.ModelStatus = gateway.ModelStatus with { PendingConversations = 27 };
    gateway.IndexStatus = gateway.IndexStatus with { IndexedConversations = 27 };
    var afterMaintenance = StatusPageRefresh.RunAsync(status, search, true, false, CancellationToken.None);
    Check.Equal(2, searchCalls);
    Check.True(search.State.ErrorCode is null && search.State.Response is not null);
    stale.SetResult(gateway.ModelStatus with { PendingConversations = 0, Notice = "请等待标准对话重建。", ErrorCode = pending });
    Task.WhenAll(beforeUpgrade, afterMaintenance).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    Check.Equal(2, gateway.ModelStatusCalls);
    Check.Equal(27, status.State.ModelStatus!.PendingConversations);
    Check.Equal(27, status.State.IndexStatus!.IndexedConversations);
    Check.True(status.State.ModelStatus.Notice is null);

    StatusPageRefresh.RunAsync(status, search, false, false, CancellationToken.None).GetAwaiter().GetResult();
    Check.Equal(2, gateway.ModelStatusCalls);
    Check.Equal(2, searchCalls);
    var winui = Path.Combine(RepositoryRoot(), "src", "AIMemoryAgent.WinUI");
    Check.Contains("maintenance.CycleCompleted += window.OnMaintenanceCompleted;", File.ReadAllText(Path.Combine(winui, "App.xaml.cs")));
    var window = File.ReadAllText(Path.Combine(winui, "MainWindow.cs"));
    Check.Contains("OnMaintenanceCompleted() => Dispatch", window);
    Check.Contains("StatusPageRefresh.RunAsync(", window);
});

suite.Add("MaintenanceRetriesSearchThatFailedBeforeFirstIndex", () =>
{
    var missing = true;
    var gateway = new FakeGateway
    {
        SearchHandler = (request, _) => missing ? Task.FromException<SearchResponse>(new CodedTestException("INDEX_MISSING"))
            : Task.FromResult(FakeGateway.Response(request.Query))
    };
    using var status = new StatusController(gateway);
    using var search = new LibrarySearchController(gateway);
    search.ApplyAsync(LibraryFilterState.Default).GetAwaiter().GetResult();
    Check.Equal("INDEX_MISSING", search.State.ErrorCode!);
    missing = false;
    StatusPageRefresh.RunAsync(status, search, false, false, CancellationToken.None).GetAwaiter().GetResult();
    Check.True(search.State.ErrorCode is null && search.State.Response is not null);
});

suite.Add("P11_ManualRunUsesGatewayAndReturnsTerminalCounters", () =>
{
    var gateway = new FakeGateway(); using var controller = new StatusController(gateway);
    controller.RefreshLightAsync().GetAwaiter().GetResult(); controller.RunManualAsync(25).GetAwaiter().GetResult();
    Check.Equal(1, gateway.RunCalls); Check.Equal(25, controller.State.LastOperation!.ExtractionBatch!.Scanned);
});

suite.Add("P12_ActiveManualRunPreventsDuplicateRequest", () =>
{
    var gateway = new FakeGateway();
    gateway.Control = gateway.Control with { ManualRun = new ManualRunProgressView("run-1", "正在进行", true, true, DateTime.UtcNow,
        DateTime.UtcNow, 50, 50, 25, 1, 25, 25, 1, 0, 24, 0, 25, 25, 0, null, TimeSpan.FromSeconds(2)), CanRunNow = false };
    using var controller = new StatusController(gateway);
    controller.RefreshLightAsync().GetAwaiter().GetResult(); controller.RunManualAsync(25).GetAwaiter().GetResult();
    Check.Equal(0, gateway.RunCalls);
});

suite.Add("P12a_PendingManualRequestPreventsDuplicateRequest", () =>
{
    var release = new TaskCompletionSource<UserOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var gateway = new FakeGateway { RunHandler = (_, token) => release.Task.WaitAsync(token) };
    using var controller = new StatusController(gateway);
    controller.RefreshLightAsync().GetAwaiter().GetResult();

    var first = controller.RunManualAsync(25);
    Check.True(SpinWait.SpinUntil(() => gateway.RunCalls == 1, 1000));
    controller.RunManualAsync(25).GetAwaiter().GetResult();
    Check.Equal(1, gateway.RunCalls);
    Check.True(controller.State.IsManualRequestRunning);

    release.SetResult(new UserOperationResult(true, "完成", "第二次请求未创建", null));
    first.GetAwaiter().GetResult();
    Check.False(controller.State.IsManualRequestRunning);
    Check.Equal("完成", controller.State.LastOperation!.TitleZhCn);
});

suite.Add("P12b_PendingControlRequestPreventsDuplicateOperation", () =>
{
    var release = new TaskCompletionSource<UserOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var gateway = new FakeGateway { PauseHandler = token => release.Task.WaitAsync(token) };
    using var controller = new StatusController(gateway);

    var first = controller.PauseAsync();
    Check.True(SpinWait.SpinUntil(() => gateway.PauseCalls == 1, 1000));
    controller.PauseAsync().GetAwaiter().GetResult();
    Check.Equal(1, gateway.PauseCalls);

    release.SetResult(new UserOperationResult(true, "已暂停", "已暂停", null));
    first.GetAwaiter().GetResult();
    Check.True(controller.State.LastOperation!.Succeeded);
});

suite.Add("P13_SettingsRoundTripThroughAccessGateway", () =>
{
    var gateway = new FakeGateway(); var controller = new SettingsController(gateway);
    controller.LoadAsync().GetAwaiter().GetResult();
    controller.SaveAsync(controller.State.Settings! with { UserIdleMinutes = 7, CpuStartThresholdPercent = 31 }, false).GetAwaiter().GetResult();
    Check.Equal(7, gateway.Settings.UserIdleMinutes); Check.Equal(31, gateway.Settings.CpuStartThresholdPercent);
});

suite.Add("P13a_PolicyStartupStatesAreTruthfulAndDoNotRewriteStartupSetting", () =>
{
    var disabledGateway = new FakeGateway
    {
        Startup = new StartupRegistrationView(false, true, "已被系统策略禁用", "STARTUP_DISABLED_BY_POLICY",
            StartupRegistrationState.DisabledByPolicy, false)
    };
    var disabledController = new SettingsController(disabledGateway);
    disabledController.LoadAsync().GetAwaiter().GetResult();
    disabledController.SaveAsync(disabledController.State.Settings! with { StartupEnabled = true }, true).GetAwaiter().GetResult();
    Check.False(disabledController.State.Startup!.Enabled);
    Check.False(disabledController.State.LastOperation!.Succeeded);
    Check.Equal("STARTUP_DISABLED_BY_POLICY", disabledController.State.LastOperation.ErrorCode!);
    Check.Equal(false, disabledGateway.Settings.StartupEnabled);
    Check.Equal(1, disabledGateway.StartupSetCalls);

    var enabledGateway = new FakeGateway
    {
        Startup = new StartupRegistrationView(true, true, "已由系统策略启用", "STARTUP_ENABLED_BY_POLICY",
            StartupRegistrationState.EnabledByPolicy, false),
        Settings = FakeGateway.DefaultSettings() with { StartupEnabled = true }
    };
    var enabledController = new SettingsController(enabledGateway);
    enabledController.LoadAsync().GetAwaiter().GetResult();
    enabledController.SaveAsync(enabledController.State.Settings! with { StartupEnabled = false }, false).GetAwaiter().GetResult();
    Check.True(enabledController.State.Startup!.Enabled);
    Check.False(enabledController.State.LastOperation!.Succeeded);
    Check.Equal("STARTUP_ENABLED_BY_POLICY", enabledController.State.LastOperation.ErrorCode!);
    Check.True(enabledGateway.Settings.StartupEnabled);
    Check.Equal(1, enabledGateway.StartupSetCalls);
});

suite.Add("P13b_CancelledSettingsSaveDoesNotWriteOrPublishStaleState", () =>
{
    var gateway = new FakeGateway
    {
        SaveSettingsHandler = async (_, token) =>
        {
            await Task.Delay(100, token);
            return new UserOperationResult(true, "已保存", "已保存", null);
        }
    };
    var controller = new SettingsController(gateway);
    controller.LoadAsync().GetAwaiter().GetResult();
    var changes = 0;
    controller.Changed += _ => changes++;
    using var cancellation = new CancellationTokenSource();
    var save = controller.SaveAsync(controller.State.Settings! with { UserIdleMinutes = 9 }, false, cancellation.Token);
    Thread.Sleep(10);
    var beforeCancel = changes;
    cancellation.Cancel();
    save.GetAwaiter().GetResult();
    Check.Equal(beforeCancel, changes);
    Check.Equal(false, gateway.Settings.StartupEnabled);
    Check.Equal(0, gateway.StartupSetCalls);
});





suite.Add("P13e_FakeGatewayPublishesStartupStateToSettings", () =>
{
    var gateway = new FakeGateway
    {
        Startup = new StartupRegistrationView(true, true, "已在登录时自动启动", null, StartupRegistrationState.Enabled),
        Settings = FakeGateway.DefaultSettings() with { StartupEnabled = true }
    };
    var result = gateway.SetStartupRegistrationAsync(false).GetAwaiter().GetResult();
    Check.True(result.Succeeded);
    Check.False(gateway.Startup.Enabled);
    Check.True(gateway.Startup.Registered);
    Check.False(gateway.Settings.StartupEnabled);
});

suite.Add("P13f_PendingSettingsSavePreventsDuplicateWrite", () =>
{
    var release = new TaskCompletionSource<UserOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var gateway = new FakeGateway();
    gateway.SaveSettingsHandler = async (settings, token) =>
    {
        var result = await release.Task.WaitAsync(token);
        gateway.Settings = settings;
        return result;
    };
    var controller = new SettingsController(gateway);
    controller.LoadAsync().GetAwaiter().GetResult();

    var first = controller.SaveAsync(controller.State.Settings! with { UserIdleMinutes = 9 }, false);
    Check.True(SpinWait.SpinUntil(() => gateway.SaveSettingsCalls == 1, 1000));
    controller.SaveAsync(controller.State.Settings! with { UserIdleMinutes = 12 }, false).GetAwaiter().GetResult();
    Check.Equal(1, gateway.SaveSettingsCalls);
    Check.True(controller.State.IsBusy);

    release.SetResult(new UserOperationResult(true, "已保存", "已保存", null));
    first.GetAwaiter().GetResult();
    Check.Equal(9, controller.State.Settings!.UserIdleMinutes);
    Check.False(controller.State.IsBusy);
});

suite.Add("P13g_SettingsIntensityPresetsAndCustomEditsAreWired", () =>
{
    var settings = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "AIMemoryAgent.WinUI", "SettingsPage.cs"));
    Check.Contains("ProductSettingsDefaults.ApplyIntensity", settings);
    Check.Contains("box.ValueChanged", settings);
    Check.Contains("SelectedIndex = (int)ExtractionIntensity.Custom", settings);
});

suite.Add("P13h_UndefinedSettingsModesAreRejected", () =>
{
    using var temp = new TemporaryDirectory();
    var dataRoot = Path.Combine(temp.Path, "data");
    var store = new ProductSettingsStore(Path.Combine(temp.Path, "settings.json"), dataRoot);
    var settings = FakeGateway.DefaultSettings() with { DataRoot = dataRoot };
    foreach (var invalid in new[]
    {
        settings with { ExtractionPolicy = (ExtractionPolicyMode)999 },
        settings with { ExtractionIntensity = (ExtractionIntensity)999 }
    })
    {
        try { store.Save(invalid); throw new InvalidOperationException("Undefined settings mode was accepted."); }
        catch (ProductGatewayException exception) { Check.Equal("SETTINGS_MODE_INVALID", exception.Code); }
    }
});

suite.Add("P13i_MalformedSettingsValuesFailSafely", () =>
{
    using var temp = new TemporaryDirectory();
    var dataRoot = Path.Combine(temp.Path, "data");
    var store = new ProductSettingsStore(Path.Combine(temp.Path, "settings.json"), dataRoot);
    var settings = FakeGateway.DefaultSettings() with { DataRoot = dataRoot };

    try { store.Save(settings with { DataRoot = null! }); throw new InvalidOperationException("Null data root was accepted."); }
    catch (ProductGatewayException exception) { Check.Equal("SETTINGS_DATA_ROOT_INVALID", exception.Code); }
    try { store.Save(settings with { MinimumAvailableMemoryGb = double.NaN }); throw new InvalidOperationException("NaN threshold was accepted."); }
    catch (ProductGatewayException exception) { Check.Equal("SETTINGS_IDLE_POLICY_INVALID", exception.Code); }

    store.Save(settings with { HeavyProcessNames = new[] { null!, " UnrealEditor.exe ", "" } });
    var loaded = store.Load();
    Check.Equal(1, loaded.HeavyProcessNames.Count); Check.Equal("UnrealEditor", loaded.HeavyProcessNames[0]);
});

suite.Add("P14_ThemeModesExposeSystemLightDark", () =>
{
    Check.Equal(3, Enum.GetValues<AppThemeMode>().Length); Check.Equal(AppThemeMode.System, (AppThemeMode)0);
    using var temp = new TemporaryDirectory();
    var themeStore = new ThemePreferenceStore(temp.Path);
    var saves = Enumerable.Range(0, 20)
        .Select(index => themeStore.SaveAsync(index == 19 ? AppThemeMode.Dark : AppThemeMode.Light))
        .ToArray();
    Task.WaitAll(saves);
    Check.Equal(AppThemeMode.Dark, themeStore.LoadAsync().GetAwaiter().GetResult());
    File.WriteAllText(Path.Combine(temp.Path, "winui-theme-v1.json"), "{\"theme\":\"999\"}");
    Check.Equal(AppThemeMode.System, themeStore.LoadAsync().GetAwaiter().GetResult());

    var root = RepositoryRoot();
    var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "MainWindow.cs"));
    var settings = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "SettingsPage.cs"));
    Check.Contains("catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)", main);
    Check.Contains("await SaveThemeAsync(mode)", settings);
    Check.Contains("主题设置未保存", settings);
});

suite.Add("P15_LatencySeriesReportsBoundedP95", () =>
{
    var series = new UiLatencySeries(); for (var value = 1; value <= 100; value++) series.Add(TimeSpan.FromMilliseconds(value));
    Check.Equal(95d, series.Percentile95Milliseconds); Check.Equal(100, series.Count);
});

suite.Add("P16_WinUiUsesNavigationViewMicaAndChineseShell", () =>
{
    var root = RepositoryRoot(); var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "MainWindow.cs"));
    Check.Contains("NavigationView", main); Check.Contains("MicaBackdrop", main); Check.Contains("馆藏", main); Check.Contains("状态与记忆整理", main);
    var search = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "SearchPage.cs"));
    Check.Contains("索引记录", search); Check.Contains("馆藏记录日期", search);
    Check.Equal("项目未解析", LibraryEvidencePresentation.Project("none"));
});

suite.Add("P17_SearchAndReaderUseRecyclingVirtualizedLists", () =>
{
    var root = RepositoryRoot(); var search = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "SearchPage.cs"));
    var reader = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "ReaderPage.cs"));
    Check.Contains("ItemsStackPanel", search); Check.Contains("ContainerContentChanging", search); Check.Contains("ScrollMode.Enabled", search);
    Check.Contains("ItemsPanel = VirtualizedItemsPanel()", reader); Check.Contains("ContainerContentChanging", reader); Check.Contains("ScrollIntoView", reader); Check.Contains("61", File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Presentation", "LibraryControllers.cs")));
});

suite.Add("P18_WinUiHasNoSynchronousGatewayOrBlockingWait", () =>
{
    var root = RepositoryRoot();
    foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "src", "AIMemoryAgent.WinUI"), "*.cs"))
    {
        var text = File.ReadAllText(path); Check.False(text.Contains(".Result", StringComparison.Ordinal));
        Check.False(text.Contains(".Wait(", StringComparison.Ordinal)); Check.False(text.Contains("GetAwaiter().GetResult", StringComparison.Ordinal));
        Check.False(text.Contains("Microsoft.Data.Sqlite", StringComparison.Ordinal));
    }
    var bootstrap = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "AppBootstrap.cs"));
    var app = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "App.xaml.cs"));
    Check.Contains("Task.Run", bootstrap); Check.Contains("await AppBootstrap.InitializeAsync", app);
});

suite.Add("P19_PresentationDependsOnlyOnAccess", () =>
{
    var root = RepositoryRoot(); var project = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Presentation", "AIMemoryAgent.Presentation.csproj"));
    Check.Contains("AIMemoryAgent.Access", project); Check.False(project.Contains("Gateway", StringComparison.Ordinal));
    Check.False(project.Contains("SearchIndex", StringComparison.Ordinal)); Check.False(project.Contains("Canonical", StringComparison.Ordinal));
});

suite.Add("P20_WinUiDoesNotReferenceFrozenWpfProjects", () =>
{
    var root = RepositoryRoot(); var project = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "AIMemoryAgent.WinUI.csproj"));
    Check.False(project.Contains("AIMemoryAgent.Library", StringComparison.Ordinal)); Check.False(project.Contains("AIMemoryAgent.Desktop", StringComparison.Ordinal));
});

suite.Add("P21_StatusUsesOneSecondLightRefreshNotFullHealth", () =>
{
    var root = RepositoryRoot(); var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "MainWindow.cs"));
    Check.Contains("TimeSpan.FromSeconds(1)", main); Check.Contains("RefreshLightAsync", main);
    var tick = main[main.IndexOf("_liveTimer.Tick", StringComparison.Ordinal)..main.IndexOf("_liveTimer.Start", StringComparison.Ordinal)];
    Check.False(tick.Contains("RefreshFullAsync", StringComparison.Ordinal));
});





suite.Add("P24_SearchStateSurvivesReaderNavigation", () =>
{
    var gateway = new FakeGateway(); using var search = new LibrarySearchController(gateway); using var reader = new ConversationReaderController(gateway);
    var filter = LibraryFilterState.Default with { Query = "keep", Sources = new HashSet<string> { "work" }, Sort = LibrarySort.Newest };
    search.ApplyAsync(filter).GetAwaiter().GetResult(); reader.OpenHitAsync(search.State.Response!.Hits[0], "keep", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.Equal("keep", search.State.Filter.Query); Check.True(search.State.Filter.Sources.Contains("work")); Check.Equal(LibrarySort.Newest, search.State.Filter.Sort);
    var root = RepositoryRoot(); var page = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "SearchPage.cs"));
    Check.Contains("_searchReturnDocumentId", page); Check.Contains("_searchReturnOffset", page); Check.Contains("ChangeView(null, offset", page);
    Check.Contains("ReturnToSearch()", File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "ReaderPage.cs")));
});

suite.Add("P25_FirstOpenAndClickRenderMetricsAreRecorded", () =>
{
    var root = RepositoryRoot();
    var app = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "App.xaml.cs"));
    var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "MainWindow.cs"));
    var search = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "SearchPage.cs"));
    var reader = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "ReaderPage.cs"));
    Check.Contains("gui-winui3-first-open-v1.txt", main); Check.Contains("Stopwatch.GetTimestamp()", app);
    Check.Contains("_searchUiLatency", search); Check.Contains("AfterRender(", search);
    Check.Contains("_readerUiLatency", reader); Check.Contains("AfterRender(", reader);
    Check.False(main.Contains("TaskCompletionSource", StringComparison.Ordinal));
    Check.Contains("WINUI_AFTER_RENDER_FAILED", main);
});

suite.Add("P26_UsesStableUnpackagedSelfContainedWindowsAppSdk", () =>
{
    var root = RepositoryRoot(); var project = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "AIMemoryAgent.WinUI.csproj"));
    Check.Contains("Microsoft.WindowsAppSDK\" Version=\"2.4.0", project);
    Check.Contains("<WindowsPackageType>None</WindowsPackageType>", project);
    Check.Contains("<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>", project);
    Check.Contains("<SelfContained>true</SelfContained>", project);
    Check.Contains("<PublishSingleFile>false</PublishSingleFile>", project);
    Check.Contains("<PlatformTarget>x64</PlatformTarget>", project);
});
suite.Add("ClosingToTrayDoesNotRequestApplicationExit", () =>
{
    Check.True(WindowLifetime.HideOnClose(closeToTray: true, trayPresent: true));
    Check.False(WindowLifetime.HideOnClose(closeToTray: false, trayPresent: true));
    Check.False(WindowLifetime.HideOnClose(closeToTray: true, trayPresent: false));
    var app = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "AIMemoryAgent.WinUI", "App.xaml.cs"));
    var hide = app.IndexOf("window.AppWindow.Hide();", StringComparison.Ordinal);
    Check.True(hide >= 0 && app[hide..].Contains("return;", StringComparison.Ordinal));
    Check.True(hide < app.IndexOf("await ExitAsync(window);", hide, StringComparison.Ordinal));
});

suite.Add("InstanceKeyIsScopedToNormalizedDataRoot", () =>
{
    using var temp = new TemporaryDirectory();
    Check.Equal(WindowLifetime.InstanceKey(temp.Path), WindowLifetime.InstanceKey(temp.Path.ToUpperInvariant() + "\\"));
    Check.False(WindowLifetime.InstanceKey(temp.Path) == WindowLifetime.InstanceKey(Path.Combine(temp.Path, "other")));
});

suite.Add("P27_AppInstanceRedirectsSecondLaunchAndUnregistersOnExit", () =>
{
    var root = RepositoryRoot(); var app = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "App.xaml.cs"));
    Check.Contains("AppInstance.FindOrRegisterForKey", app); Check.Contains("RedirectActivationToAsync", app);
    Check.Contains("Activated +=", app); Check.Contains("UnregisterKey", app); Check.False(app.Contains("new Mutex", StringComparison.Ordinal));
    Check.Contains("_activationPending", app); Check.Contains("ActivateQueuedWindow();", app);
    Check.Contains("window.AppWindow.Show();", app); Check.Contains("SetForegroundWindow(hwnd)", app);
    Check.Contains("if (!launchArgs.Contains(\"--minimized\"", app);
});



suite.Add("P29_StartupFailureIsVisibleAndCannotLeaveSilentZombie", () =>
{
    var root = RepositoryRoot(); var app = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "App.xaml.cs"));
    Check.False(app.Contains("args.Handled = true", StringComparison.Ordinal));
    Check.Contains("AI 记忆馆暂时无法启动", app); Check.Contains("WINUI3_STARTUP_FAILED", app); Check.Contains("RecordStartupFailure(exception, paths?.SettingsPath);", app); Check.Contains("winui-startup-failure-v1.txt", app);
    Check.Contains("Path.GetDirectoryName(settingsPath)", app);
    Check.False(app.Contains("TryGetPackagedLocalRoot", StringComparison.Ordinal));
    Check.Contains("AttachLifecycle", app); Check.Contains("Exit();", app);
});
suite.Add("CandidateReviewPageShowsProgressCancelAndUndo", () =>
{
    var root = RepositoryRoot();
    var page = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "CandidateReviewPage.cs"));
    var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "MainWindow.cs"));
    Check.Contains("\"review\", \"候选审核\"", main);
    Check.Contains("ProgressBar", page); Check.Contains("取消", page); Check.Contains("UndoLastReviewAsync", page);
    Check.Contains("ListViewSelectionMode.Extended", page); Check.Contains("EditMemoryStatementAsync", page);
    Check.Contains("EstimateCandidateMergeAsync", page);
});

suite.Add("P30_DynamicXamlDeclaresEveryUsedPrefix", () =>
{
    var root = RepositoryRoot();
    foreach (var name in new[] { "SearchPage.cs", "ReaderPage.cs", "StatusPage.cs" })
    {
        var text = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", name));
        if (text.Contains("x:", StringComparison.Ordinal))
            Check.Contains("xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"", text);
    }
});
suite.Add("P31_ThirtyUnchangedLightPollsDoNotRepublish", () =>
{
    var gateway = new FakeGateway();
    gateway.Control = gateway.Control with
    {
        Conditions = new[] { new ExtractionConditionView("cpu", "CPU", "17%", "低于 35%", true, "资源充足") }
    };
    using var controller = new StatusController(gateway);
    var changes = 0;
    controller.Changed += _ => changes++;
    for (var second = 0; second <= 30; second++)
    {
        gateway.Control = gateway.Control with { Conditions = gateway.Control.Conditions!.ToArray() };
        controller.RefreshLightAsync().GetAwaiter().GetResult();
    }
    Check.Equal(31, gateway.ControlCalls);
    Check.Equal(1, changes);
});

suite.Add("P32_UnchangedHealthCardsRetainIdentityForThirtyPolls", () =>
{
    var panel = new HealthPanelPresentation();
    ProductHealthReport Snapshot(DateTime checkedUtc) => new(ProductHealthLevel.Green, checkedUtc,
        new[]
        {
            new ProductHealthComponent("canonical", "Canonical", ProductHealthLevel.Green, "正常", null, "209 / 209"),
            new ProductHealthComponent("agent-ipc", "Agent IPC", ProductHealthLevel.Green, "IPC 已就绪", null, "四项通过")
        }, 50, 0, TimeSpan.Zero, "兼容", "未配置");

    var initial = panel.Apply(Snapshot(DateTime.UtcNow));
    var first = panel.Items[0];
    var second = panel.Items[1];
    Check.Equal(2, initial.Created);
    for (var poll = 0; poll < 30; poll++)
        Check.True(panel.Apply(Snapshot(DateTime.UtcNow.AddSeconds(poll + 1))).IsEmpty);

    Check.True(ReferenceEquals(first, panel.Items[0]));
    Check.True(ReferenceEquals(second, panel.Items[1]));
    Check.Equal(2L, panel.CardCreations);
    Check.Equal(2L, panel.CollectionMutations);
    Check.Equal(0L, panel.PropertyNotifications);
});

suite.Add("P33_OneHealthMetricUpdatesOnlyItsProperty", () =>
{
    var panel = new HealthPanelPresentation();
    var before = new ProductHealthReport(ProductHealthLevel.Green, DateTime.UtcNow,
        new[] { new ProductHealthComponent("search-index", "搜索索引", ProductHealthLevel.Green, "正常", null, "消息 11,289") },
        0, 0, TimeSpan.Zero, "兼容", "未配置");
    panel.Apply(before);
    var item = panel.Items[0];
    var properties = new List<string>();
    item.PropertyChanged += (_, args) => properties.Add(args.PropertyName ?? "");

    var after = before with
    {
        CheckedUtc = before.CheckedUtc.AddSeconds(1),
        Components = new[] { before.Components[0] with { ExplanationZhCn = "消息 11,294" } }
    };
    var diff = panel.Apply(after);

    Check.True(ReferenceEquals(item, panel.Items[0]));
    Check.Equal(0, diff.Created);
    Check.Equal(0, diff.Removed);
    Check.Equal(0, diff.Moved);
    Check.Equal(1, diff.ChangedProperties);
    Check.Equal(1, properties.Count);
    Check.Equal("Explanation", properties[0]);
});

suite.Add("P34_HealthItemsSourceIsAssignedOnceAndNeverRebuilt", () =>
{
    var root = RepositoryRoot();
    var status = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "StatusPage.cs"));
    Check.Equal(1, status.Split("_healthComponents.ItemsSource =", StringSplitOptions.None).Length - 1);
    var render = status[status.IndexOf("private void RenderStatusState", StringComparison.Ordinal)..status.IndexOf("private static string Mark", StringComparison.Ordinal)];
    Check.False(render.Contains("ItemsSource =", StringComparison.Ordinal));
    Check.False(render.Contains(".Clear(", StringComparison.Ordinal));
    Check.False(render.Contains("new HealthComponent", StringComparison.Ordinal));
    Check.False(render.Contains("Opacity =", StringComparison.Ordinal));
});

suite.Add("P35_StatusEventsAreCoalescedIntoLowPriorityUiUpdates", () =>
{
    var root = RepositoryRoot();
    var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "MainWindow.cs"));
    Check.Contains("_statusController.Changed += QueueStatusRender", main);
    Check.Contains("_pendingStatusState = state", main);
    Check.Contains("DispatcherQueuePriority.Low, DrainStatusRender", main);
    Check.Contains("_pages[page] = content", main);
});

suite.Add("P36_PassiveHealthRenderPreservesNavigationFocusAndScroll", () =>
{
    var root = RepositoryRoot();
    var status = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "StatusPage.cs"));
    var render = status[status.IndexOf("private void RenderStatusState", StringComparison.Ordinal)..status.IndexOf("private static string Mark", StringComparison.Ordinal)];
    foreach (var forbidden in new[] { "_contentHost", "SelectedItem", "ScrollToVerticalOffset", "ChangeView(", ".Focus(" })
        Check.False(render.Contains(forbidden, StringComparison.Ordinal));
});

suite.Add("P37_ManualProgressCountersRemainMonotonic", () =>
{
    var start = new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc);
    var tracker = new ManualProgressTracker();
    tracker.Observe(ManualSnapshot(start, 20, 2), start.AddSeconds(2));
    var stale = tracker.Observe(ManualSnapshot(start, 10, 3), start.AddSeconds(3))!;
    Check.Equal(20, stale.Snapshot.DurableCompleted);
    Check.Equal(20, stale.Snapshot.Scanned);
});

suite.Add("P38_ManualTargetDenominatorIsImmutable", () =>
{
    var start = new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc);
    var tracker = new ManualProgressTracker();
    tracker.Observe(ManualSnapshot(start, 0, 0, target: 100), start);
    var changed = tracker.Observe(ManualSnapshot(start, 25, 5, target: 200), start.AddSeconds(5))!;
    Check.Equal(100, changed.Snapshot.TargetAtStart);
    Check.True(Math.Abs(changed.Percentage - 25d) < 0.001);
});

suite.Add("P39_ThroughputUsesTenSecondRollingDurableDelta", () =>
{
    var start = new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc);
    var tracker = new ManualProgressTracker();
    tracker.Observe(ManualSnapshot(start, 0, 0), start);
    var moving = tracker.Observe(ManualSnapshot(start, 25, 5), start.AddSeconds(5))!;
    Check.True(Math.Abs(moving.Rate.CurrentItemsPerSecond - 5d) < 0.001);
    Check.True(Math.Abs(moving.Rate.AverageItemsPerSecond - 5d) < 0.001);
    var stopped = tracker.Observe(ManualSnapshot(start, 25, 8), start.AddSeconds(8))!;
    Check.Equal(0d, stopped.Rate.CurrentItemsPerSecond);
    Check.Contains("耐久批次", stopped.Rate.NoProgressReasonZhCn!);
});

suite.Add("P40_ManualEtaIsRealAndUnavailableWhenPaused", () =>
{
    var start = new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc);
    var tracker = new ManualProgressTracker();
    tracker.Observe(ManualSnapshot(start, 0, 0), start);
    var moving = tracker.Observe(ManualSnapshot(start, 25, 5), start.AddSeconds(5))!;
    Check.Equal(TimeSpan.FromSeconds(15), moving.Rate.Eta!.Value);
    var paused = tracker.Observe(ManualSnapshot(start, 25, 6, stopping: true), start.AddSeconds(6))!;
    Check.True(paused.Rate.Eta is null);
    Check.Equal("暂无法估算", paused.Rate.EtaZhCn);
    Check.Equal(0d, paused.Rate.CurrentItemsPerSecond);
});

suite.Add("P41_AutoThroughputHasNoFakePercentage", () =>
{
    var start = new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc);
    var tracker = new AutoProgressTracker();
    tracker.Observe(AutoSnapshot(start, 0, 0), 100, start);
    var moving = tracker.Observe(AutoSnapshot(start, 10, 5), 90, start.AddSeconds(5));
    Check.True(Math.Abs(moving.Rate.CurrentItemsPerSecond - 2d) < 0.001);
    Check.Equal(10, moving.Snapshot!.DurableCompleted);
    Check.Equal(90, moving.CurrentPending);
    var root = RepositoryRoot();
    var contract = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Access", "LibraryContracts.cs"));
    var block = contract[contract.IndexOf("public sealed record AutoExtractionProgressView", StringComparison.Ordinal)..contract.IndexOf("public sealed record UserOperationResult", StringComparison.Ordinal)];
    Check.False(block.Contains("TargetAtStart", StringComparison.Ordinal));
    Check.False(block.Contains("Percentage", StringComparison.Ordinal));
});









suite.Add("P46_HealthCardsAvoidNestedVirtualizationDuringLiveProgress", () =>
{
    var root = RepositoryRoot();
    var status = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "StatusPage.cs"));
    var start = status.IndexOf("Text = \"数据健康\"", StringComparison.Ordinal);
    var end = status.IndexOf("Text = \"整理控制\"", start, StringComparison.Ordinal);
    var healthBuild = status[start..end];
    Check.Contains("private ItemsControl? _healthComponents", status);
    Check.Contains("new ItemsControl", healthBuild);
    Check.Contains("ItemsPanel = StableHealthItemsPanel()", healthBuild);
    Check.Contains("<StackPanel/>", status);
    Check.False(healthBuild.Contains("new ListView", StringComparison.Ordinal));
    Check.False(healthBuild.Contains("VirtualizedItemsPanel", StringComparison.Ordinal));
});

suite.Add("P47_LightProgressRendersNeverTouchUnchangedHealth", () =>
{
    var root = RepositoryRoot();
    var status = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "StatusPage.cs"));
    var render = status[status.IndexOf("private void RenderStatusState", StringComparison.Ordinal)..status.IndexOf("private void RenderManualProgress", StringComparison.Ordinal)];
    Check.Contains("!ReferenceEquals(state.Health, _lastRenderedHealth)", render);
    Check.Contains("_lastRenderedHealth = state.Health", render);
    Check.Contains("_healthPanel.Apply(state.Health)", render);
});

suite.Add("P48_AuthoritativeModeIgnoresStaleCycleTelemetry", () =>
{
    var pausedTelemetry = AutoSnapshot(DateTime.UtcNow, 0, 0, active: false, blockedReason: "EXTRACTION_PAUSED_BY_USER");
    var runningTelemetry = AutoSnapshot(DateTime.UtcNow, 4, 4, active: true);
    var automatic = new ExtractionControlView("自动整理", "已暂停", 10, false, true, false, true, null,
        AutoProgress: pausedTelemetry);
    var paused = automatic with { ModeZhCn = "已暂停整理", StateZhCn = "正在自动整理", IsPaused = true,
        CanPause = false, CanResume = true, AutoProgress = runningTelemetry };

    Check.Equal("自动整理", ExtractionModeProjection.UserModeZhCn(automatic));
    Check.Equal("已暂停整理", ExtractionModeProjection.UserModeZhCn(paused));
    Check.True(automatic.AutoProgress is not null && paused.AutoProgress is not null);
    Check.Equal("EXTRACTION_PAUSED_BY_USER", automatic.AutoProgress!.BlockedReason!);
    Check.True(paused.AutoProgress!.IsActive);
});

suite.Add("P49_PauseResumeDoesNotLetOldTelemetryReverseMode", () =>
{
    var stale = AutoSnapshot(DateTime.UtcNow, 1, 1, active: true, blockedReason: "EXTRACTION_PAUSED_BY_USER");
    var paused = new ExtractionControlView("已暂停整理", "已暂停", 2, true, false, true, false, null, AutoProgress: stale);
    var resumed = paused with { ModeZhCn = "自动整理", IsPaused = false, CanPause = true, CanResume = false };

    Check.Equal("已暂停整理", ExtractionModeProjection.UserModeZhCn(paused));
    Check.Equal("自动整理", ExtractionModeProjection.UserModeZhCn(resumed));
    Check.True(resumed.AutoProgress!.IsActive);
});

suite.Add("P50_DisposedStatusRejectsIgnoredCancellationResponse", () =>
{
    var pending = new TaskCompletionSource<ExtractionControlView>(TaskCreationOptions.RunContinuationsAsynchronously);
    var gateway = new FakeGateway { ControlHandler = _ => pending.Task };
    var controller = new StatusController(gateway);
    using var cancellation = new CancellationTokenSource();
    var refresh = controller.RefreshLightAsync(cancellation.Token);
    Check.True(SpinWait.SpinUntil(() => gateway.ControlCalls == 1, 1000));

    controller.Dispose();
    cancellation.Cancel();
    pending.SetResult(FakeGateway.DefaultControl());
    refresh.GetAwaiter().GetResult();
    Check.True(controller.State.Extraction is null);
});

suite.Add("P51_PreCancelledPresentationOperationsReturnQuietly", () =>
{
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    var gateway = new FakeGateway();
    using var status = new StatusController(gateway);
    status.RefreshLightAsync(cancellation.Token).GetAwaiter().GetResult();
    status.RefreshFullAsync(false, cancellation.Token).GetAwaiter().GetResult();
    status.RunManualAsync(25, cancellation.Token).GetAwaiter().GetResult();
    status.PauseAsync(cancellation.Token).GetAwaiter().GetResult();
    Check.Equal(0, gateway.ControlCalls); Check.Equal(0, gateway.HealthCalls);
    Check.Equal(0, gateway.RunCalls); Check.Equal(0, gateway.PauseCalls);

    var settings = new SettingsController(gateway);
    settings.LoadAsync(cancellation.Token).GetAwaiter().GetResult();
    settings.SaveAsync(FakeGateway.DefaultSettings(), false, cancellation.Token).GetAwaiter().GetResult();
    Check.False(settings.State.IsBusy); Check.Equal(0, gateway.SaveSettingsCalls);
});

suite.Add("P52_ConcurrentStatusRefreshPreservesControlResult", () =>
{
    var mergeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseMerge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var clockCalls = 0;
    DateTime Clock()
    {
        if (Interlocked.Increment(ref clockCalls) == 1)
        {
            mergeStarted.SetResult();
            releaseMerge.Task.GetAwaiter().GetResult();
        }
        return DateTime.UtcNow;
    }

    var gateway = new FakeGateway();
    using var controller = new StatusController(gateway, Clock);
    var refresh = Task.Run(() => controller.RefreshFullAsync(false));
    mergeStarted.Task.GetAwaiter().GetResult();
    var pause = Task.Run(() => controller.PauseAsync());
    SpinWait.SpinUntil(() => controller.State.LastOperation is not null, 100);
    releaseMerge.SetResult();
    Task.WhenAll(refresh, pause).GetAwaiter().GetResult();

    Check.Equal("已暂停", controller.State.LastOperation!.TitleZhCn);
    Check.True(controller.State.Health is not null);
});

suite.Add("P53_DisposedStatusDoesNotStartNewGatewayWork", () =>
{
    var gateway = new FakeGateway();
    var controller = new StatusController(gateway);
    controller.Dispose();
    controller.RefreshLightAsync().GetAwaiter().GetResult();
    controller.RefreshFullAsync(false).GetAwaiter().GetResult();
    controller.RunManualAsync(25).GetAwaiter().GetResult();
    controller.PauseAsync().GetAwaiter().GetResult();

    Check.Equal(0, gateway.ControlCalls); Check.Equal(0, gateway.HealthCalls);
    Check.Equal(0, gateway.RunCalls); Check.Equal(0, gateway.PauseCalls);
});

suite.Add("P54_DisposedLibraryControllersDoNotRestart", () =>
{
    var searchGateway = new FakeGateway();
    var search = new LibrarySearchController(searchGateway);
    search.Dispose();
    search.ApplyAsync(LibraryFilterState.Default with { Query = "late" }).GetAwaiter().GetResult();
    Check.True(searchGateway.LastSearch is null); Check.True(search.State.Response is null);

    var readerGateway = new FakeGateway();
    var reader = new ConversationReaderController(readerGateway);
    reader.Dispose();
    reader.OpenHitAsync(FakeGateway.Response("late").Hits[0], "late", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.True(readerGateway.LastConversation is null); Check.True(reader.State.Conversation is null);
});

suite.Add("P55_MissingIndexIsNotEmptyAndExplicitRecoveryWorksWithoutAgent", () =>
{
    var gateway = new FakeGateway { Control = FakeGateway.DefaultControl() with { CanRunNow = false } };
    gateway.IndexStatus = gateway.IndexStatus with { Exists = false, Readable = false, NeedsRebuild = true, ErrorCode = "INDEX_MISSING" };
    gateway.SearchHandler = (request, _) => gateway.IndexStatus.Exists
        ? Task.FromResult(FakeGateway.Response(request.Query) with { TotalCount = 0, Hits = Array.Empty<SearchHit>() })
        : Task.FromException<SearchResponse>(new CodedTestException("INDEX_MISSING"));
    using var search = new LibrarySearchController(gateway);
    using var status = new StatusController(gateway);
    search.ApplyAsync(LibraryFilterState.Default).GetAwaiter().GetResult();
    Check.True(search.State.Response is null); Check.Equal("INDEX_MISSING", search.State.ErrorCode!);
    Check.Contains("状态与整理", search.State.ErrorZhCn!); Check.Contains("建立/重建索引", search.State.ErrorZhCn!);
    status.RefreshFullAsync(false).GetAwaiter().GetResult();
    Check.False(status.State.IndexStatus!.Exists); Check.Equal(0, gateway.IndexRebuildCalls);
    Check.True(status.RebuildIndexAsync().GetAwaiter().GetResult());
    search.ApplyAsync(search.State.Filter).GetAwaiter().GetResult();
    Check.Equal(0, search.State.Response!.TotalCount); Check.True(search.State.ErrorCode is null);
    Check.True(status.State.IndexStatus!.Readable); Check.Equal(1, gateway.IndexRebuildCalls);
    Check.Equal(0, gateway.RunCalls); Check.Equal(0, gateway.StartupSetCalls);
    // If a previously readable index disappears, stale hits must not look like a valid result.
    gateway.IndexStatus = gateway.IndexStatus with { Exists = false };
    search.ApplyAsync(search.State.Filter).GetAwaiter().GetResult();
    Check.True(search.State.Response is null); Check.Equal("INDEX_MISSING", search.State.ErrorCode!);
});

suite.Add("P56_IndexRebuildDuplicateCancelAndBusyFailurePreserveControl", () =>
{
    var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource<IndexRebuildResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var gateway = new FakeGateway { IndexRebuildHandler = token => { started.SetResult(token); return release.Task; } };
    using var controller = new StatusController(gateway);
    var rebuild = controller.RebuildIndexAsync();
    var token = started.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    Check.True(controller.State.IsIndexRebuildRunning);
    Check.False(controller.RebuildIndexAsync().GetAwaiter().GetResult());
    controller.RefreshFullAsync(false).GetAwaiter().GetResult();
    Check.Equal(0, gateway.HealthCalls); Check.Equal(0, gateway.IndexStatusCalls);
    controller.CancelIndexRebuild(); Check.True(token.IsCancellationRequested);
    release.SetResult(new(gateway.IndexStatus, TimeSpan.Zero, "late"));
    Check.False(rebuild.GetAwaiter().GetResult()); Check.False(controller.State.IsIndexRebuildRunning);
    Check.False(controller.State.IndexOperation!.Succeeded); Check.True(controller.State.IndexStatus is null);
    Check.Equal(1, gateway.IndexRebuildCalls);
    gateway.IndexRebuildHandler = _ => Task.FromException<IndexRebuildResult>(new CodedTestException("INDEX_BUSY"));
    Check.False(controller.RebuildIndexAsync().GetAwaiter().GetResult());
    controller.RefreshLightAsync().GetAwaiter().GetResult();
    Check.Equal("INDEX_BUSY", controller.State.IndexOperation!.ErrorCode!);
    Check.False(controller.State.IsIndexRebuildRunning); Check.Equal(0, gateway.RunCalls);
    gateway.IndexRebuildHandler = null;
    Check.True(controller.RebuildIndexAsync().GetAwaiter().GetResult());
});

suite.Add("P57_IndexRebuildLifetimeAndPreCancellationSuppressLateWork", () =>
{
    var gateway = new FakeGateway();
    using var controller = new StatusController(gateway);
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    Check.False(controller.RebuildIndexAsync(cancelled.Token).GetAwaiter().GetResult());
    Check.Equal(0, gateway.IndexRebuildCalls);
    var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource<IndexRebuildResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    gateway.IndexRebuildHandler = token => { started.SetResult(token); return release.Task; };
    var rebuild = controller.RebuildIndexAsync();
    var token = started.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    controller.Dispose(); Check.True(token.IsCancellationRequested);
    var atDispose = controller.State;
    release.SetResult(new(gateway.IndexStatus, TimeSpan.Zero, "late"));
    Check.False(rebuild.GetAwaiter().GetResult()); Check.True(ReferenceEquals(atDispose, controller.State));
    Check.False(controller.RebuildIndexAsync().GetAwaiter().GetResult()); Check.Equal(1, gateway.IndexRebuildCalls);
});

suite.Add("P58_IndexStatusReadCannotRaceWithRebuild", () =>
{
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource<SearchIndexStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
    var gateway = new FakeGateway { IndexStatusHandler = _ => { started.SetResult(); return release.Task; } };
    using var controller = new StatusController(gateway);
    var refresh = controller.RefreshFullAsync(false);
    started.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    Check.False(controller.RebuildIndexAsync().GetAwaiter().GetResult()); Check.Equal(0, gateway.IndexRebuildCalls);
    release.SetResult(gateway.IndexStatus with { Exists = false, Readable = false, NeedsRebuild = true });
    refresh.GetAwaiter().GetResult();
    Check.False(controller.State.IndexStatus!.Exists);
    Check.True(controller.RebuildIndexAsync().GetAwaiter().GetResult()); Check.True(controller.State.IndexStatus!.Readable);

    var lateControl = new TaskCompletionSource<ExtractionControlView>(TaskCreationOptions.RunContinuationsAsynchronously);
    var lateGateway = new FakeGateway { ControlHandler = _ => lateControl.Task };
    using var closed = new StatusController(lateGateway);
    var lateRefresh = closed.RefreshFullAsync(false);
    closed.Dispose();
    lateControl.SetResult(FakeGateway.DefaultControl());
    lateRefresh.GetAwaiter().GetResult();
    Check.Equal(0, lateGateway.IndexStatusCalls); Check.True(closed.State.IndexStatus is null);
});







suite.Add("OngoingOperationsPresentConcurrentWorkAndCompletedResults", () =>
{
    var collect = new LibraryOperationProgress("collect-web-export", "收录网页导出",
        "已处理 1 个文件，共 2 个。", 1, 2, true);
    var migration = new LibraryOperationProgress(LibraryOperationProgress.MemoryMigration, "迁移现有记忆",
        "已处理 2 条记忆，共 4 条。", 2, 4, true);
    var gateway = new FakeGateway { OperationProgress = [collect, migration] };
    using var controller = new StatusController(gateway);
    controller.RefreshOperationProgress();
    Check.Equal(2, controller.State.Operations!.Count);
    Check.Equal("收录网页导出、迁移现有记忆", controller.State.ActiveOperationNames);
    controller.CancelOperation(LibraryOperationProgress.MemoryMigration);
    Check.Equal(LibraryOperationProgress.MemoryMigration, gateway.CancelledOperation!);

    gateway.OperationProgress = [collect, migration with { Elapsed = TimeSpan.FromSeconds(3), OutcomeZhCn = "迁移已取消。", CanCancel = false }];
    controller.RefreshOperationProgress();
    Check.Equal("收录网页导出", controller.State.ActiveOperationNames);
    Check.Equal(TimeSpan.FromSeconds(3), controller.State.Operations![1].Elapsed!.Value);
    Check.Equal("迁移已取消。", controller.State.Operations[1].OutcomeZhCn!);
});

suite.Add("ModelEstimatePresentsProgressCancelsAndShowsResultOrFailure", () =>
{
    var release = new TaskCompletionSource<ModelExtractionEstimate>(TaskCreationOptions.RunContinuationsAsynchronously);
    var gateway = new FakeGateway();
    using var controller = new StatusController(gateway);
    IProgress<ModelEstimateProgress>? progress = null;
    CancellationToken active = default;
    var calls = 0;
    gateway.EstimateHandler = (report, token) =>
    {
        calls++;
        progress = report;
        active = token;
        report!.Report(new ModelEstimateProgress(0, 3));
        return release.Task;
    };
    var estimate = controller.EstimateModelAsync();
    Check.True(controller.State.ModelEstimate!.IsRunning);
    Check.Equal(new ModelEstimateProgress(0, 3), controller.State.ModelEstimate.Progress!);
    progress!.Report(new ModelEstimateProgress(2, 3));
    Check.Equal(new ModelEstimateProgress(2, 3), controller.State.ModelEstimate!.Progress!);
    controller.EstimateModelAsync().GetAwaiter().GetResult();
    Check.Equal(1, calls);
    controller.CancelModelEstimate();
    Check.True(active.IsCancellationRequested);
    Check.True(controller.State.ModelEstimate!.IsCancelling);
    progress.Report(new ModelEstimateProgress(3, 3));
    var sample = new ModelExtractionEstimate(3, 4, 1200, 1600, .012m);
    release.SetResult(sample);
    estimate.GetAwaiter().GetResult();
    Check.True(controller.State.ModelEstimate!.Cancelled);
    Check.False(controller.State.ModelEstimate.IsRunning);
    Check.True(controller.State.ModelEstimate.Result is null);
    Check.Equal(new ModelEstimateProgress(2, 3), controller.State.ModelEstimate.Progress!);

    gateway.EstimateHandler = (report, _) =>
    {
        report!.Report(new ModelEstimateProgress(3, 3));
        return Task.FromResult(sample);
    };
    controller.EstimateModelAsync().GetAwaiter().GetResult();
    Check.Equal(sample, controller.State.ModelEstimate!.Result!);
    Check.True(controller.State.ModelEstimate.Elapsed > TimeSpan.Zero);
    Check.False(controller.State.ModelEstimate.IsRunning);
    Check.Equal(sample, controller.EstimateModelAsync(options: new ModelExtractionOptions()).GetAwaiter().GetResult()!);
    Check.True(controller.State.ModelEstimate!.ForSettings);

    gateway.EstimateHandler = (_, _) => Task.FromException<ModelExtractionEstimate>(
        new CodedTestException("EXTRACTION_CANONICAL_INTEGRITY_FAILED"));
    controller.EstimateModelAsync().GetAwaiter().GetResult();
    Check.Equal("标准对话完整性校验失败。", controller.State.ModelEstimate!.FailureZhCn!);
    Check.False(controller.State.ModelEstimate.IsRunning);
});

suite.Add("VaultRemoteSourceShowsMessageAndConflictSelectionRefreshesRecord", () =>
{
    var choiceA = new MemoryConflictChoice("hash-A", "合成修订甲", "active", DateTime.UtcNow, "aaaaaaaa");
    var choiceB = new MemoryConflictChoice("hash-B", "合成修订乙", "active", DateTime.UtcNow, "bbbbbbbb");
    var record = new LibraryRecordView("record-remote", LibraryContentType.LongTermMemory, "记忆", DateTime.UtcNow,
        "web-export-claude", "none", "active", choiceB.Statement, null, null, "memory-remote", "hash-B", [],
        new VaultSourceView("Claude 网页", "合成标题", "合成片段", true), [choiceA, choiceB]);
    var gateway = new FakeGateway { RecordHandler = (_, _) => Task.FromResult(record) };
    gateway.ResolveConflictHandler = (request, _) =>
    {
        Check.Equal(record.MemoryId!, request.MemoryId);
        Check.Equal(choiceA.ContentHash, request.SelectedHash);
        Check.True(request.ExpectedManualHeads.SequenceEqual(new[] { choiceA.ContentHash, choiceB.ContentHash }));
        record = record with { Body = choiceA.Statement, ConflictChoices = [] };
        return Task.FromResult(new UserOperationResult(true, "已合并", "", null));
    };
    using var reader = new ConversationReaderController(gateway);
    var hit = FakeGateway.Response("memory").Hits[0] with { DocumentId = record.DocumentId, ContentType = LibraryContentType.LongTermMemory };
    reader.OpenHitAsync(hit, "memory", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.False(reader.OpenRecordSourceAsync().GetAwaiter().GetResult());
    Check.Contains("原对话不在本机", reader.State.ErrorZhCn!);
    Check.True(gateway.LastConversation is null);
    reader.ResolveMemoryConflictAsync(choiceA.ContentHash).GetAwaiter().GetResult();
    Check.Equal(choiceA.Statement, reader.State.Record!.Body);
    Check.Equal(0, reader.State.Record.ConflictChoices!.Count);
});
return suite.Run();

static string RepositoryRoot()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null)
    {
        if (File.Exists(Path.Combine(directory.FullName, "AIMemoryAgent.sln"))) return directory.FullName;
        directory = directory.Parent;
    }
    throw new DirectoryNotFoundException("Repository root not found.");
}

static ManualRunProgressView ManualSnapshot(DateTime startedUtc, int completed, int elapsedSeconds,
    int target = 100, bool active = true, bool stopping = false) => new(
    "run-1",
    stopping ? "正在停止" : active ? "正在进行" : "已完成",
    active,
    active && !stopping,
    startedUtc,
    startedUtc.AddSeconds(elapsedSeconds),
    target,
    target,
    25,
    completed == 0 ? 0 : (completed - 1) / 25 + 1,
    completed,
    completed,
    0,
    0,
    completed,
    0,
    completed,
    Math.Max(0, target - completed),
    0,
    null,
    TimeSpan.FromSeconds(elapsedSeconds),
    completed > 0 ? startedUtc.AddSeconds(elapsedSeconds) : null);

static AutoExtractionProgressView AutoSnapshot(DateTime startedUtc, int completed, int elapsedSeconds,
    bool active = true, string? blockedReason = null) => new(
    "cycle-1",
    active ? "正在进行" : "已完成",
    active,
    startedUtc,
    startedUtc.AddSeconds(elapsedSeconds),
    25,
    completed == 0 ? 0 : 1,
    completed,
    0,
    0,
    completed,
    0,
    completed,
    100,
    Math.Max(0, 100 - completed),
    blockedReason,
    TimeSpan.FromSeconds(elapsedSeconds),
    completed > 0 ? startedUtc.AddSeconds(elapsedSeconds) : null);

file sealed class CodedTestException(string code) : Exception(code)
{
    public string Code { get; } = code;
}
