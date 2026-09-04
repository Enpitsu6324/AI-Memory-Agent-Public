namespace AIMemoryAgent.Access;

public enum LibrarySearchMode
{
    Exact,
    Fuzzy,
    SemanticReserved
}

public enum LibraryContentType
{
    Conversation,
    LongTermMemory,
    ProjectRecord,
    Timeline
}

public enum LibraryDateField
{
    Occurred,
    MemoryCreated,
    MemoryUpdated
}

public enum LibrarySort
{
    Relevance,
    Newest,
    Oldest
}

public enum LibraryRole
{
    User,
    Assistant
}

public enum LibraryDatePreset
{
    None,
    Today,
    Yesterday,
    Last7Days,
    Last30Days,
    ThisMonth,
    LastMonth,
    ThisYear,
    Custom
}

public sealed record SearchRequest(
    string Query,
    LibrarySearchMode SearchMode,
    IReadOnlySet<LibraryContentType> ContentTypes,
    DateOnly? DateFrom,
    DateOnly? DateTo,
    LibraryDateField DateField,
    IReadOnlySet<string> Sources,
    IReadOnlySet<string> Projects,
    IReadOnlySet<LibraryRole> Roles,
    IReadOnlySet<string> MemoryStatuses,
    LibrarySort Sort,
    int Page = 1,
    int PageSize = 25);

public sealed record SearchHit(
    string DocumentId,
    LibraryContentType ContentType,
    string Title,
    DateTime OccurredUtc,
    string Source,
    string Project,
    LibraryRole? Role,
    string? MemoryStatus,
    string Snippet,
    double Score,
    string? ConversationId,
    string? MessageId,
    string? MemoryId);

public sealed record FacetValue(string Key, string DisplayName, int Count, bool Selected = false);

public sealed record SearchFacets(
    IReadOnlyList<FacetValue> Sources,
    IReadOnlyList<FacetValue> Projects,
    IReadOnlyList<FacetValue> ContentTypes,
    IReadOnlyList<FacetValue> Months,
    IReadOnlyList<FacetValue> Roles,
    IReadOnlyList<FacetValue> MemoryStatuses);

public sealed record SearchResponse(
    int TotalCount,
    int Page,
    int PageSize,
    IReadOnlyList<SearchHit> Hits,
    SearchFacets Facets,
    TimeSpan Elapsed,
    int IndexSchemaVersion);

public sealed record SearchCapabilities(
    int ProtocolVersion,
    int IndexSchemaVersion,
    IReadOnlySet<LibrarySearchMode> SearchModes,
    IReadOnlySet<LibraryContentType> ContentTypes,
    bool Facets,
    bool ConversationReader,
    bool Provenance,
    bool SemanticSearchAvailable);

public sealed record ConversationRequest(
    string ConversationId,
    string? FocusMessageId,
    string Query = "",
    LibrarySearchMode SearchMode = LibrarySearchMode.Exact,
    int? CenterSequence = null,
    int WindowSize = 61);
public enum ConversationMatchDirection
{
    Previous = -1,
    Next = 1
}

public sealed record ConversationMatchRequest(
    string ConversationId,
    string CurrentMessageId,
    string Query,
    LibrarySearchMode SearchMode,
    ConversationMatchDirection Direction);

public sealed record ConversationMatchView(string MessageId, int Sequence);
public sealed record ConversationMessageView(
    string MessageId,
    int Sequence,
    LibraryRole Role,
    DateTime OccurredUtc,
    string Body,
    bool IsFocus,
    bool IsMatch,
    string SourceHash,
    IReadOnlyList<string> RawReferences);

public sealed record RelatedMemoryView(
    string MemoryId,
    LibraryContentType ContentType,
    string Statement,
    string Status,
    DateTime OccurredUtc);

public sealed record ConversationView(
    string ConversationId,
    string Title,
    string Source,
    string Project,
    DateTime FirstSeenUtc,
    DateTime LastSeenUtc,
    string Coverage,
    string? FocusMessageId,
    IReadOnlyList<ConversationMessageView> Messages,
    IReadOnlyList<RelatedMemoryView> RelatedMemories,
    int TotalMessages = 0,
    bool HasEarlierMessages = false,
    bool HasLaterMessages = false);

public sealed record RecordRequest(string DocumentId);

public sealed record LibraryRecordView(
    string DocumentId,
    LibraryContentType ContentType,
    string Title,
    DateTime OccurredUtc,
    string Source,
    string Project,
    string? MemoryStatus,
    string Body,
    string? ConversationId,
    string? FocusMessageId,
    string? MemoryId,
    string SourceHash,
    IReadOnlyList<string> RawReferences);

public sealed record SearchIndexStatus(
    bool Exists,
    bool Readable,
    bool NeedsRebuild,
    int SchemaVersion,
    int IndexedConversations,
    int IndexedMessages,
    int IndexedMemories,
    int IndexedProjectRecords,
    int IndexedTimelineRecords,
    DateTime? LastIndexedUtc,
    DateTime? LatestSourceUtc,
    TimeSpan? Lag,
    long SizeBytes,
    string? ErrorCode,
    string StatusTextZhCn);

public sealed record IndexUpdateResult(
    int Added,
    int Updated,
    int Removed,
    int Unchanged,
    SearchIndexStatus Status,
    TimeSpan Elapsed);

public sealed record IndexRebuildResult(
    SearchIndexStatus Status,
    TimeSpan Elapsed,
    string LogicalCorpusDigest);

public enum ProductHealthLevel
{
    Green,
    Yellow,
    Orange,
    Red
}

public sealed record ProductHealthComponent(
    string Key,
    string NameZhCn,
    ProductHealthLevel Level,
    string StatusZhCn,
    string? ErrorCode,
    string ExplanationZhCn);

public sealed record ProductHealthReport(
    ProductHealthLevel Level,
    DateTime CheckedUtc,
    IReadOnlyList<ProductHealthComponent> Components,
    int PendingExtraction,
    int UnresolvedGaps,
    TimeSpan? IndexLag,
    string CompatibilityStatusZhCn,
    string RemoteSyncStatusZhCn);

public enum ExtractionPolicyMode
{
    IdleOnly,
    ManualOnly,
    LightLoad
}

public enum ExtractionIntensity
{
    Conservative,
    Balanced,
    Aggressive,
    Custom
}

public sealed record ProductSettings(
    int SchemaVersion,
    string DataRoot,
    bool StartupEnabled,
    ExtractionPolicyMode ExtractionPolicy,
    int ExtractionBatchSize,
    int ExtractionPauseSeconds,
    IReadOnlyList<string> HeavyProcessNames,
    ExtractionIntensity ExtractionIntensity = ExtractionIntensity.Balanced,
    int UserIdleMinutes = 5,
    int CpuStartThresholdPercent = 35,
    int CpuPauseThresholdPercent = 55,
    int StartConditionDurationSeconds = 30,
    int PauseConditionDurationSeconds = 10,
    double MinimumAvailableMemoryGb = 2,
    int MaximumMemoryPressurePercent = 85,
    bool DetectHeavyProcesses = true,
    int ManualRunItemBudget = 250,
    int ActiveUserBatchSize = 5);

public static class ProductSettingsDefaults
{
    public const int CurrentSchemaVersion = 3;
    public static IReadOnlyList<string> HeavyProcessNames { get; } = new[]
    {
        "UnrealEditor", "ShaderCompileWorker", "UnrealBuildTool", "cl", "link", "MSBuild", "Blender"
    };

    public static ProductSettings ApplyIntensity(ProductSettings settings, ExtractionIntensity intensity) => intensity switch
    {
        ExtractionIntensity.Conservative => settings with { ExtractionIntensity = intensity, UserIdleMinutes = 10, CpuStartThresholdPercent = 25, CpuPauseThresholdPercent = 45 },
        ExtractionIntensity.Balanced => settings with { ExtractionIntensity = intensity, UserIdleMinutes = 5, CpuStartThresholdPercent = 35, CpuPauseThresholdPercent = 55 },
        ExtractionIntensity.Aggressive => settings with { ExtractionIntensity = intensity, UserIdleMinutes = 2, CpuStartThresholdPercent = 50, CpuPauseThresholdPercent = 70 },
        _ => settings with { ExtractionIntensity = ExtractionIntensity.Custom }
    };
}
public sealed record ExtractionConditionView(
    string Key,
    string NameZhCn,
    string CurrentZhCn,
    string RequirementZhCn,
    bool Satisfied,
    string ExplanationZhCn);

public sealed record ExtractionControlView(
    string ModeZhCn,
    string StateZhCn,
    int PendingCount,
    bool IsPaused,
    bool CanPause,
    bool CanResume,
    bool CanRunNow,
    string? ErrorCode,
    IReadOnlyList<ExtractionConditionView>? Conditions = null,
    string? EstimatedStartZhCn = null,
    double? UserIdleSeconds = null,
    bool UserIdleSourceAvailable = true,
    string AutomaticModeZhCn = "自动整理",
    string CurrentTaskZhCn = "未运行",
    bool CanStopManual = false,
    ManualRunProgressView? ManualRun = null,
    AgentIpcHealthView? AgentIpc = null,
    string ExecutionOwnerZhCn = "无",
    string LeaseStateZhCn = "未持有",
    AutoExtractionProgressView? AutoProgress = null,
    DurableQueueSnapshotView? PendingSnapshot = null);

public sealed record DurableQueueSnapshotView(
    int CurrentPending,
    DateTime ObservedUtc);

public sealed record StartupRegistrationView(
    bool Enabled,
    bool Registered,
    string StatusZhCn,
    string? ErrorCode);

public sealed record ExtractionBatchView(
    int PendingBefore,
    int Eligible,
    int Leased,
    int Scanned,
    int CandidateCreated,
    int MemoryUpdated,
    int Omitted,
    int Failed,
    int Obsolete,
    int PendingAfter,
    string? BlockedReason,
    int DurableCompleted = 0,
    ExtractionFailureView? FailureDetail = null);

public sealed record ExtractionFailureView(
    string Code,
    string Category,
    string WorkId,
    string CanonicalRelativePath,
    string ConversationId,
    string MessageId,
    string ExpectedHash,
    string? ActualHash,
    string SourceHash,
    IReadOnlyList<string> RawRefs);

public sealed record ManualRunProgressView(
    string? RunId,
    string StateZhCn,
    bool IsActive,
    bool CanStop,
    DateTime? StartedUtc,
    DateTime UpdatedUtc,
    int TargetAtStart,
    int PendingAtStart,
    int BatchSize,
    int CurrentBatch,
    int Leased,
    int Scanned,
    int CandidateCreated,
    int MemoryUpdated,
    int Omitted,
    int Failed,
    int DurableCompleted,
    int PendingAfter,
    int DuringRunAdded,
    string? BlockedReason,
    TimeSpan Elapsed,
    string IpcStateZhCn = "IPC 状态未知",
    DateTime? LastProgressAt = null,
    bool ConnectionInterrupted = false,
    string ExecutionOwnerZhCn = "无",
    string LeaseStateZhCn = "未持有",
    bool IsStalled = false,
    int Obsolete = 0,
    ExtractionFailureView? FailureDetail = null)
{
    public int CurrentPending => PendingAfter;
    public int NewPendingDuringRun => DuringRunAdded;
}

public sealed record AutoExtractionProgressView(
    string CycleId,
    string StateZhCn,
    bool IsActive,
    DateTime StartedUtc,
    DateTime UpdatedUtc,
    int BatchSize,
    int CurrentBatch,
    int Scanned,
    int CandidateCreated,
    int MemoryUpdated,
    int Omitted,
    int Failed,
    int DurableCompleted,
    int PendingAtStart,
    int PendingAfter,
    string? BlockedReason,
    TimeSpan Elapsed,
    DateTime? LastProgressAt = null,
    bool ConnectionInterrupted = false,
    int Obsolete = 0,
    ExtractionFailureView? FailureDetail = null);

public sealed record AgentIpcHealthView(
    bool AgentProcessAlive,
    bool AgentIpcReady,
    bool AgentProtocolCompatible,
    bool AgentHeartbeatFresh,
    int? AgentProcessId,
    int? AgentProtocolVersion,
    DateTime? LastReadyUtc,
    string StateZhCn,
    string? ErrorCode,
    bool AgentExecutablePresent = true,
    bool UnexpectedTerminationSuspected = false,
    string? RecoveryStateZhCn = null,
    int RecoveryAttempts = 0,
    DateTime? NextRecoveryAttemptUtc = null);

public sealed record UserOperationResult(
    bool Succeeded,
    string TitleZhCn,
    string ExplanationZhCn,
    string? ErrorCode,
    ExtractionBatchView? ExtractionBatch = null);
public interface IMemoryQueryService
{
    ValueTask<SearchCapabilities> GetSearchCapabilitiesAsync(CancellationToken cancellationToken = default);
    ValueTask<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default);
    ValueTask<ConversationView> OpenConversationAsync(ConversationRequest request, CancellationToken cancellationToken = default);
    ValueTask<ConversationMatchView?> FindConversationMatchAsync(ConversationMatchRequest request, CancellationToken cancellationToken = default);
    ValueTask<LibraryRecordView> OpenRecordAsync(RecordRequest request, CancellationToken cancellationToken = default);
}

public interface ISearchIndexAdmin
{
    ValueTask<SearchIndexStatus> GetIndexStatusAsync(CancellationToken cancellationToken = default);
    ValueTask<IndexUpdateResult> ReconcileIndexAsync(CancellationToken cancellationToken = default);
    ValueTask<IndexRebuildResult> RebuildIndexAsync(CancellationToken cancellationToken = default);
}

public interface IProductControlGateway
{
    ValueTask<ProductHealthReport> GetHealthAsync(bool runDailyChecks = false, CancellationToken cancellationToken = default);
    ValueTask<ExtractionControlView> GetExtractionControlAsync(CancellationToken cancellationToken = default);
    ValueTask<UserOperationResult> PauseExtractionAsync(CancellationToken cancellationToken = default);
    ValueTask<UserOperationResult> ResumeAutomaticExtractionAsync(CancellationToken cancellationToken = default);
    ValueTask<UserOperationResult> RunExtractionNowAsync(int maximumItems, CancellationToken cancellationToken = default);
    ValueTask<UserOperationResult> RunExtractionNowAsync(int batchSize, IProgress<ExtractionBatchView>? progress, CancellationToken cancellationToken = default);
    ValueTask<UserOperationResult> StopExtractionNowAsync(CancellationToken cancellationToken = default);
    ValueTask<ProductSettings> GetSettingsAsync(CancellationToken cancellationToken = default);
    ValueTask<UserOperationResult> SaveSettingsAsync(ProductSettings settings, CancellationToken cancellationToken = default);
    ValueTask<StartupRegistrationView> GetStartupRegistrationAsync(CancellationToken cancellationToken = default);
    ValueTask<UserOperationResult> SetStartupRegistrationAsync(bool enabled, CancellationToken cancellationToken = default);
}

public interface IAIMemoryLibraryGateway : IMemoryQueryService, ISearchIndexAdmin, IProductControlGateway
{
}
