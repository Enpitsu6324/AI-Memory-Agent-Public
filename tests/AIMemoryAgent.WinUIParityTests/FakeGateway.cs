using AIMemoryAgent.Access;

internal sealed class FakeGateway : IAIMemoryLibraryGateway
{
    public Func<SearchRequest, CancellationToken, Task<SearchResponse>>? SearchHandler { get; set; }
    public SearchRequest? LastSearch { get; private set; }
    public ConversationRequest? LastConversation { get; private set; }
    public ConversationMatchRequest? LastMatch { get; private set; }
    public int HealthCalls { get; private set; }
    public int ControlCalls { get; private set; }
    public int RunCalls { get; private set; }
    public ExtractionControlView Control { get; set; } = DefaultControl();
    public ProductSettings Settings { get; set; } = DefaultSettings();
    public ConversationMatchView? Match { get; set; }

    public async ValueTask<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        LastSearch = request;
        if (SearchHandler is not null) return await SearchHandler(request, cancellationToken);
        return Response(request.Query, request.Page);
    }
    public ValueTask<SearchCapabilities> GetSearchCapabilitiesAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(
        new SearchCapabilities(1, 1, new HashSet<LibrarySearchMode> { LibrarySearchMode.Exact, LibrarySearchMode.Fuzzy },
            Enum.GetValues<LibraryContentType>().ToHashSet(), true, true, true, false));
    public ValueTask<ConversationView> OpenConversationAsync(ConversationRequest request, CancellationToken cancellationToken = default)
    {
        LastConversation = request;
        var center = request.CenterSequence ?? 70;
        var first = Math.Max(1, center - 30);
        var messages = Enumerable.Range(first, 61).Select(index => new ConversationMessageView(
            $"m{index}", index, index % 2 == 0 ? LibraryRole.User : LibraryRole.Assistant, DateTime.UtcNow.AddMinutes(index),
            index == center ? "needle at focus" : $"message {index}", $"m{index}" == request.FocusMessageId, index == center,
            $"hash-{index}", Array.Empty<string>())).ToArray();
        return ValueTask.FromResult(new ConversationView(request.ConversationId, "测试对话", "work", "未分类", DateTime.UtcNow.AddDays(-1),
            DateTime.UtcNow, "local", request.FocusMessageId, messages, Array.Empty<RelatedMemoryView>(), 140, first > 1, first + 60 < 140));
    }
    public ValueTask<ConversationMatchView?> FindConversationMatchAsync(ConversationMatchRequest request, CancellationToken cancellationToken = default)
    { LastMatch = request; return ValueTask.FromResult(Match); }
    public ValueTask<LibraryRecordView> OpenRecordAsync(RecordRequest request, CancellationToken cancellationToken = default) => ValueTask.FromResult(
        new LibraryRecordView(request.DocumentId, LibraryContentType.Timeline, "时间线详情", DateTime.UtcNow, "work", "未分类", null,
            "timeline lexical hit", null, null, "memory-1", "hash", Array.Empty<string>()));
    public ValueTask<SearchIndexStatus> GetIndexStatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask<IndexUpdateResult> ReconcileIndexAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask<IndexRebuildResult> RebuildIndexAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public ValueTask<ProductHealthReport> GetHealthAsync(bool runDailyChecks = false, CancellationToken cancellationToken = default)
    {
        HealthCalls++;
        return ValueTask.FromResult(new ProductHealthReport(ProductHealthLevel.Green, DateTime.UtcNow,
            new[] { new ProductHealthComponent("agent-ipc", "Agent IPC", ProductHealthLevel.Green, "IPC 已就绪", null, "四项通过") },
            Control.PendingCount, 0, TimeSpan.Zero, "兼容", "未配置"));
    }
    public ValueTask<ExtractionControlView> GetExtractionControlAsync(CancellationToken cancellationToken = default)
    { ControlCalls++; return ValueTask.FromResult(Control); }
    public ValueTask<UserOperationResult> PauseExtractionAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Ok("已暂停"));
    public ValueTask<UserOperationResult> ResumeAutomaticExtractionAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Ok("已恢复"));
    public ValueTask<UserOperationResult> RunExtractionNowAsync(int maximumItems, CancellationToken cancellationToken = default) => RunExtractionNowAsync(maximumItems, null, cancellationToken);
    public ValueTask<UserOperationResult> RunExtractionNowAsync(int batchSize, IProgress<ExtractionBatchView>? progress, CancellationToken cancellationToken = default)
    {
        RunCalls++;
        var batch = new ExtractionBatchView(50, 25, 25, 25, 1, 0, 24, 0, 0, 25, null, 25);
        progress?.Report(batch);
        return ValueTask.FromResult(new UserOperationResult(true, "完成", "已检查 25 条", null, batch));
    }
    public ValueTask<UserOperationResult> StopExtractionNowAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Ok("正在停止"));
    public ValueTask<ProductSettings> GetSettingsAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Settings);
    public ValueTask<UserOperationResult> SaveSettingsAsync(ProductSettings settings, CancellationToken cancellationToken = default)
    { Settings = settings; return ValueTask.FromResult(Ok("已保存")); }
    public ValueTask<StartupRegistrationView> GetStartupRegistrationAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(new StartupRegistrationView(false, false, "未启用", null));
    public ValueTask<UserOperationResult> SetStartupRegistrationAsync(bool enabled, CancellationToken cancellationToken = default) => ValueTask.FromResult(Ok("已更新"));

    public static SearchResponse Response(string query, int page = 1) => new(1, page, 25,
        new[] { new SearchHit("d1", LibraryContentType.Conversation, query, DateTime.UtcNow, "work", "未分类", LibraryRole.User, null,
            $"before 【{query}】 after", 1, "c1", "m70", null) },
        new SearchFacets(new[] { new FacetValue("work", "Work", 1) }, new[] { new FacetValue("unknown", "未分类", 1) },
            new[] { new FacetValue("Conversation", "对话", 1) }, Array.Empty<FacetValue>(), new[] { new FacetValue("User", "用户", 1) }, Array.Empty<FacetValue>()),
        TimeSpan.FromMilliseconds(5), 1);
    public static ExtractionControlView DefaultControl() => new("自动", "可运行", 50, false, true, false, true, null,
        AgentIpc: new AgentIpcHealthView(true, true, true, true, 1, 2, DateTime.UtcNow, "IPC 已就绪", null));
    public static ProductSettings DefaultSettings() => new(3, "C:\\data", false, ExtractionPolicyMode.LightLoad, 25, 15,
        ProductSettingsDefaults.HeavyProcessNames, ActiveUserBatchSize: 5);
    private static UserOperationResult Ok(string title) => new(true, title, title, null);
}