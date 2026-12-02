using AIMemoryAgent.Access;

internal sealed class FakeGateway : IAIMemoryLibraryGateway
{
    public IReadOnlyList<LibraryOperationProgress> OperationProgress { get; set; } = [];
    public string? CancelledOperation { get; private set; }
    public IReadOnlyList<LibraryOperationProgress> GetOperationProgress() => OperationProgress;
    public void CancelOperation(string key) => CancelledOperation = key;
    public Func<SearchRequest, CancellationToken, Task<SearchResponse>>? SearchHandler { get; set; }
    public Func<ConversationRequest, CancellationToken, Task<ConversationView>>? ConversationHandler { get; set; }
    public Func<ConversationMatchRequest, CancellationToken, Task<ConversationMatchView?>>? MatchHandler { get; set; }
    public Func<MemoryConflictRequest, CancellationToken, Task<UserOperationResult>>? ResolveConflictHandler { get; set; }
    public Func<RecordRequest, CancellationToken, Task<LibraryRecordView>>? RecordHandler { get; set; }
    public SearchRequest? LastSearch { get; private set; }
    public ConversationRequest? LastConversation { get; private set; }
    public ConversationMatchRequest? LastMatch { get; private set; }
    public List<ConversationRequest> ConversationRequests { get; } = [];
    public int HealthCalls { get; private set; }
    public int ControlCalls { get; private set; }
    public int RunCalls { get; private set; }
    public int PauseCalls { get; private set; }
    public int SaveSettingsCalls { get; private set; }
    public int StartupQueryCalls { get; private set; }
    public int StartupSetCalls { get; private set; }
    public int IndexStatusCalls { get; private set; }
    public int ModelStatusCalls { get; private set; }
    public ModelExtractionStatus ModelStatus { get; set; } = new("OpenAI", "2026-11", 0, 45, 0, 0, [], []);
    public Func<CancellationToken, Task<ModelExtractionStatus>>? ModelStatusHandler { get; set; }
    public int IndexRebuildCalls { get; private set; }
    public SearchIndexStatus IndexStatus { get; set; } = new(true, true, false, 1, 0, 0, 0, 0, 0,
        null, null, null, 0, null, "搜索索引可用");
    public Func<CancellationToken, Task<IndexRebuildResult>>? IndexRebuildHandler { get; set; }
    public Func<CancellationToken, Task<SearchIndexStatus>>? IndexStatusHandler { get; set; }
    public Func<IProgress<ModelEstimateProgress>?, CancellationToken, Task<ModelExtractionEstimate>>? EstimateHandler { get; set; }
    public ExtractionControlView Control { get; set; } = DefaultControl();
    public ProductSettings Settings { get; set; } = DefaultSettings();
    public IReadOnlyList<ProductHealthComponent> SourceCoverage { get; set; } = [];
    public ConversationMatchView? Match { get; set; }
    public int ConversationMessageCount { get; set; } = 140;
    public Func<int, string> ConversationBody { get; set; } = index => index is 70 or 90 ? "needle at focus" : $"message {index}";
    public IReadOnlyList<RelatedMemoryView> RelatedMemories { get; set; } = [];
    public StartupRegistrationView Startup { get; set; } = new(false, false, "未启用", null, StartupRegistrationState.Disabled);
    public Func<ProductSettings, CancellationToken, Task<UserOperationResult>>? SaveSettingsHandler { get; set; }
    public Func<int, CancellationToken, Task<UserOperationResult>>? RunHandler { get; set; }
    public Func<CancellationToken, Task<ExtractionControlView>>? ControlHandler { get; set; }
    public Func<CancellationToken, Task<UserOperationResult>>? PauseHandler { get; set; }

    public async ValueTask<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        LastSearch = request;
        if (SearchHandler is not null) return await SearchHandler(request, cancellationToken);
        return Response(request.Query, request.Page);
    }
    public ValueTask<SearchCapabilities> GetSearchCapabilitiesAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(
        new SearchCapabilities(1, 1, new HashSet<LibrarySearchMode> { LibrarySearchMode.Exact, LibrarySearchMode.Fuzzy },
            Enum.GetValues<LibraryContentType>().ToHashSet(), true, true, true, false));
    public async ValueTask<ConversationView> OpenConversationAsync(ConversationRequest request, CancellationToken cancellationToken = default)
    {
        LastConversation = request;
        ConversationRequests.Add(request);
        if (ConversationHandler is not null) return await ConversationHandler(request, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (ConversationMessageCount <= 0) throw new InvalidOperationException("CONVERSATION_NOT_FOUND");
        var center = Math.Clamp(request.CenterSequence ?? MessageSequence(request.FocusMessageId) ?? 1, 1, ConversationMessageCount);
        var size = Math.Min(request.WindowSize, ConversationMessageCount);
        var first = Math.Max(1, center - size / 2);
        if (first + size - 1 > ConversationMessageCount) first = Math.Max(1, ConversationMessageCount - size + 1);
        var messages = Enumerable.Range(first, size).Select(index => new ConversationMessageView(
            $"m{index}", index, index % 2 == 0 ? LibraryRole.User : LibraryRole.Assistant, DateTime.UtcNow.AddMinutes(index),
            ConversationBody(index), $"m{index}" == request.FocusMessageId, Matches(ConversationBody(index), request.Query, request.SearchMode),
            $"hash-{index}", new[] { $"raw-{index}" })).ToArray();
        return new ConversationView(request.ConversationId, "测试对话", "work", "未分类", DateTime.UtcNow.AddDays(-1),
            DateTime.UtcNow, "local", request.FocusMessageId, messages, RelatedMemories, ConversationMessageCount,
            first > 1, first + size - 1 < ConversationMessageCount);
    }
    public async ValueTask<ConversationMatchView?> FindConversationMatchAsync(ConversationMatchRequest request, CancellationToken cancellationToken = default)
    {
        LastMatch = request;
        if (MatchHandler is not null) return await MatchHandler(request, cancellationToken);
        if (Match is not null) return Match;
        var current = MessageSequence(request.CurrentMessageId);
        if (current is null) return null;
        var sequence = request.Direction == ConversationMatchDirection.Next
            ? Enumerable.Range(current.Value + 1, Math.Max(0, ConversationMessageCount - current.Value)).FirstOrDefault(index => Matches(ConversationBody(index), request.Query, request.SearchMode))
            : Enumerable.Range(1, Math.Max(0, current.Value - 1)).Reverse().FirstOrDefault(index => Matches(ConversationBody(index), request.Query, request.SearchMode));
        return sequence == 0 ? null : new ConversationMatchView($"m{sequence}", sequence);
    }
    public async ValueTask<UserOperationResult> ResolveMemoryConflictAsync(MemoryConflictRequest request, CancellationToken cancellationToken = default) =>
        ResolveConflictHandler is not null ? await ResolveConflictHandler(request, cancellationToken)
            : new UserOperationResult(true, "已合并", "", null);

    public ValueTask<UserOperationResult> MigrateMemoryAsync(string vaultRoot, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new UserOperationResult(true, "已迁移", "", null));

    public ValueTask<UserOperationResult> SetCloudApiKeyAsync(string key, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Ok("密钥已保存"));
    public ValueTask<UserOperationResult> ClearCloudApiKeyAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Ok("密钥已清除"));
    public ValueTask<CloudApiKeyStatus> GetCloudApiKeyStatusAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new CloudApiKeyStatus(false));

    public ValueTask<string?> GetModelPromptRulesVersionAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<string?>(null);
    public ValueTask<UserOperationResult> TestModelConnectionAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Ok("模型连接可用"));
    public async ValueTask<ModelExtractionStatus> GetModelExtractionStatusAsync(CancellationToken cancellationToken = default)
    {
        ModelStatusCalls++;
        return ModelStatusHandler is null ? ModelStatus : await ModelStatusHandler(cancellationToken);
    }
    public async ValueTask<ModelExtractionEstimate> EstimateModelExtractionAsync(ModelExtractionOptions? options = null,
        CancellationToken cancellationToken = default, string? vaultRoot = null, IProgress<ModelEstimateProgress>? progress = null) =>
        EstimateHandler is not null ? await EstimateHandler(progress, cancellationToken) : new ModelExtractionEstimate(0, 0, 0, 0, 0);

    public async ValueTask<LibraryRecordView> OpenRecordAsync(RecordRequest request, CancellationToken cancellationToken = default)
    {
        if (RecordHandler is not null) return await RecordHandler(request, cancellationToken);
        return new LibraryRecordView(request.DocumentId, LibraryContentType.Timeline, "时间线详情", DateTime.UtcNow, "work", "未分类", null,
            "timeline lexical hit", null, null, "memory-1", "hash", Array.Empty<string>());
    }
    public async ValueTask<SearchIndexStatus> GetIndexStatusAsync(CancellationToken cancellationToken = default)
    {
        IndexStatusCalls++;
        cancellationToken.ThrowIfCancellationRequested();
        return IndexStatusHandler is null ? IndexStatus : await IndexStatusHandler(cancellationToken);
    }
    public ValueTask<IndexUpdateResult> ReconcileIndexAsync(CancellationToken cancellationToken = default, Action<int, int>? progress = null) => throw new NotSupportedException();
    public async ValueTask<IndexRebuildResult> RebuildIndexAsync(CancellationToken cancellationToken = default, Action<int, int>? progress = null)
    {
        IndexRebuildCalls++;
        cancellationToken.ThrowIfCancellationRequested();
        if (IndexRebuildHandler is not null) return await IndexRebuildHandler(cancellationToken);
        IndexStatus = IndexStatus with { Exists = true, Readable = true, NeedsRebuild = false, ErrorCode = null, StatusTextZhCn = "搜索索引可用" };
        return new(IndexStatus, TimeSpan.Zero, "synthetic");
    }
    public ValueTask<ProductHealthReport> GetHealthAsync(bool runDailyChecks = false, CancellationToken cancellationToken = default)
    {
        HealthCalls++;
        return ValueTask.FromResult(new ProductHealthReport(ProductHealthLevel.Green, DateTime.UtcNow,
            new[] { new ProductHealthComponent("raw", "原始归档", ProductHealthLevel.Green, "正常", null, "") },
            Control.PendingCount, 0, TimeSpan.Zero, "兼容", "未配置"));
    }
    public ValueTask<IReadOnlyList<CandidateGroupView>> GetCandidateGroupsAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<CandidateGroupView>>([]);
    public ValueTask<IReadOnlyList<CandidateItemView>> GetCandidatesAsync(string conversationId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<CandidateItemView>>([]);
    public ValueTask<UserOperationResult> ReviewCandidatesAsync(CandidateReviewRequest request,
        IProgress<CandidateWorkProgress>? progress = null, CancellationToken cancellationToken = default) => ValueTask.FromResult(Ok("已审核"));
    public ValueTask<UserOperationResult> EditMemoryStatementAsync(string memoryId, string statement, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Ok("已保存"));
    public ValueTask<CandidateUndoView?> GetLastReviewUndoAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<CandidateUndoView?>(null);
    public ValueTask<UserOperationResult> UndoLastReviewAsync(IProgress<CandidateWorkProgress>? progress = null,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(Ok("已撤销"));
    public ValueTask<CandidateMergeEstimate> EstimateCandidateMergeAsync(IReadOnlyList<string>? conversationIds = null,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(new CandidateMergeEstimate([], 0, 0, 0, 0, 0, 0));
    public ValueTask<UserOperationResult> MergeCandidatesAsync(IReadOnlyList<string> conversationIds,
        IProgress<CandidateWorkProgress>? progress = null, CancellationToken cancellationToken = default) => ValueTask.FromResult(Ok("已合并"));
    public ValueTask<IReadOnlyList<ProductHealthComponent>> GetSourceCoverageAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(SourceCoverage);
    public async ValueTask<ExtractionControlView> GetExtractionControlAsync(CancellationToken cancellationToken = default)
    { ControlCalls++; return ControlHandler is null ? Control : await ControlHandler(cancellationToken); }
    public async ValueTask<UserOperationResult> PauseExtractionAsync(CancellationToken cancellationToken = default)
    { PauseCalls++; return PauseHandler is null ? Ok("已暂停") : await PauseHandler(cancellationToken); }
    public ValueTask<UserOperationResult> ResumeAutomaticExtractionAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Ok("已恢复"));
    public ValueTask<UserOperationResult> RunExtractionNowAsync(int maximumItems, CancellationToken cancellationToken = default) => RunExtractionNowAsync(maximumItems, null, cancellationToken);
    public async ValueTask<UserOperationResult> RunExtractionNowAsync(int batchSize, IProgress<ExtractionBatchView>? progress, CancellationToken cancellationToken = default)
    {
        RunCalls++;
        if (RunHandler is not null) return await RunHandler(batchSize, cancellationToken);
        var batch = new ExtractionBatchView(50, 25, 25, 25, 1, 0, 24, 0, 0, 25, null, 25);
        progress?.Report(batch);
        return new UserOperationResult(true, "完成", "已检查 25 条", null, batch);
    }
    public ValueTask<UserOperationResult> StopExtractionNowAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Ok("正在停止"));
    public ValueTask<ProductSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(Settings); }
    public async ValueTask<UserOperationResult> SaveSettingsAsync(ProductSettings settings, CancellationToken cancellationToken = default)
    {
        SaveSettingsCalls++;
        cancellationToken.ThrowIfCancellationRequested();
        if (SaveSettingsHandler is not null) return await SaveSettingsHandler(settings, cancellationToken);
        Settings = settings;
        return Ok("已保存");
    }
    public ValueTask<StartupRegistrationView> GetStartupRegistrationAsync(CancellationToken cancellationToken = default)
    { StartupQueryCalls++; cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(Startup); }
    public ValueTask<UserOperationResult> SetStartupRegistrationAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        StartupSetCalls++;
        cancellationToken.ThrowIfCancellationRequested();
        if (!Startup.CanChange) return ValueTask.FromResult(new UserOperationResult(false, "状态未更改", Startup.StatusZhCn, Startup.ErrorCode));
        Startup = Startup with { Enabled = enabled, State = enabled ? StartupRegistrationState.Enabled : StartupRegistrationState.Disabled, Registered = enabled || Startup.Registered };
        Settings = Settings with { StartupEnabled = Startup.Enabled };
        return ValueTask.FromResult(Ok("已更新"));
    }

    public static SearchResponse Response(string query, int page = 1) => new(1, page, 25,
        new[] { new SearchHit("d1", LibraryContentType.Conversation, query, DateTime.UtcNow, "work", "未分类", LibraryRole.User, null,
            $"before 【{query}】 after", 1, "c1", "m70", null) },
        new SearchFacets(new[] { new FacetValue("work", "Work", 1) }, new[] { new FacetValue("unknown", "未分类", 1) },
            new[] { new FacetValue("Conversation", "对话", 1) }, Array.Empty<FacetValue>(), new[] { new FacetValue("User", "用户", 1) }, Array.Empty<FacetValue>()),
        TimeSpan.FromMilliseconds(5), 1);
    public static ExtractionControlView DefaultControl() => new("自动", "可运行", 50, false, true, false, true, null);
    public static ProductSettings DefaultSettings() => new(ProductSettingsDefaults.CurrentSchemaVersion, "C:\\data", false, ExtractionPolicyMode.LightLoad, 25, 15,
        ProductSettingsDefaults.HeavyProcessNames, ActiveUserBatchSize: 5);
    private static UserOperationResult Ok(string title) => new(true, title, title, null);
    private static int? MessageSequence(string? messageId) => messageId is not null && messageId.StartsWith('m') &&
        int.TryParse(messageId.AsSpan(1), out var sequence) ? sequence : null;
    private static bool Matches(string body, string query, LibrarySearchMode mode)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        var terms = mode == LibrarySearchMode.Fuzzy
            ? query.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : new[] { query.Trim() };
        return terms.All(term => body.Contains(term, StringComparison.OrdinalIgnoreCase));
    }
}
