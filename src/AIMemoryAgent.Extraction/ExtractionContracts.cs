using System.Text.Json.Serialization;
using AIMemoryAgent.MemoryCore;

namespace AIMemoryAgent.Extraction;

public enum ExtractionUserMode
{
    Auto,
    Paused
}

public enum ExtractionRuntimeState
{
    Idle,
    RunningAuto,
    RunningManual,
    Pausing,
    BlockedByResource,
    Error
}

public enum PendingWorkStatus
{
    Pending,
    Leased,
    Completed,
    Obsolete
}
public sealed record PendingExtractionWork(
    string WorkId,
    string CanonicalRelativePath,
    string CanonicalContentHash,
    string ConversationId,
    string MessageId,
    int Sequence,
    string Role,
    DateTime TimestampUtc,
    string ProjectKey,
    string SourceHash,
    string[] RawRefs,
    PendingWorkStatus Status);

public sealed record ExtractionControlState(
    int SchemaVersion,
    ExtractionUserMode UserMode,
    ExtractionRuntimeState RuntimeState,
    string? ActiveWorkId,
    string? ErrorCode,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? StartConditionSinceUtc = null);

public sealed record ExtractionResourceSnapshot(
    double CpuUtilization,
    long AvailableRamBytes,
    bool MemoryPressure,
    double GpuUtilization,
    long AvailableVramBytes,
    bool UserActive,
    bool OnBattery,
    int PendingCount,
    IReadOnlySet<string> WorkloadTags,
    double UserIdleSeconds = 0,
    double MemoryPressurePercent = 0,
    bool UserIdleSourceAvailable = true);

public sealed record ResourcePolicyDecision(bool MayRun, string? ErrorCode, string ChineseReason, DateTime? StartConditionSinceUtc = null);

public interface IResourcePolicy
{
    ResourcePolicyDecision Evaluate(ExtractionResourceSnapshot snapshot);
    ResourcePolicyDecision EvaluateWhileRunning(ExtractionResourceSnapshot snapshot) => Evaluate(snapshot);
}

public interface IWorkloadDetector
{
    ExtractionResourceSnapshot Observe(int pendingCount);
}

public interface IPendingExtractionQueue
{
    IDisposable? TryAcquireRunLease();
    int Reconcile(IEnumerable<PendingExtractionWork> discovered);
    PendingExtractionWork? TryLease();
    void Complete(string workId);
    void Release(string workId);
    void MarkObsolete(string workId);
    void RecoverLeases();
    int PendingCount { get; }
    int OutstandingCount { get; }
    int ObsoleteCount { get; }
    IReadOnlyList<PendingExtractionWork> Snapshot();
}

public interface IExtractionControlStore
{
    ExtractionControlState Load();
    void Save(ExtractionControlState state);
    ExtractionControlState Update(Func<ExtractionControlState, ExtractionControlState> update);
}

public interface ICanonicalExtractionSource
{
    int Reconcile();
    ExtractionInput Read(PendingExtractionWork work);
}

public interface IExtractionScheduler
{
    void SetAutoMode();
    void PauseExtraction();
    void ResumeAuto();
    Task<int> RunExtractionNowAsync(int maximumItems, CancellationToken cancellationToken = default);
    Task<int> RunAutoBatchAsync(int maximumItems, CancellationToken cancellationToken = default);
    ExtractionStatusView GetExtractionStatus();
}

public sealed record ExtractionBatchResult(
    int PendingBefore,
    int Eligible,
    int Leased,
    int Scanned,
    int CandidateCreated,
    int MemoryUpdated,
    int Omitted,
    int Failed,
    int Completed,
    int PendingAfter,
    string? BlockedReason,
    int Obsolete = 0,
    ExtractionFailureDetail? FailureDetail = null)
{
    public int DurableCompleted => Completed + Obsolete;
}

public sealed record ExtractionFailureDetail(
    string Code,
    string Category,
    string WorkId,
    string CanonicalRelativePath,
    string ConversationId,
    string MessageId,
    string ExpectedHash,
    string? ActualHash,
    string SourceHash,
    string[] RawRefs);
public sealed record UserFacingError(string Code, string TitleZhCn, string DescriptionZhCn);

public sealed record ExtractionStatusView(
    ExtractionUserMode UserMode,
    ExtractionRuntimeState RuntimeState,
    int PendingCount,
    string ModeTextZhCn,
    string StateTextZhCn,
    string PendingTextZhCn,
    UserFacingError? Error);

public static class ChineseExtractionText
{
    public static string Mode(ExtractionUserMode mode) => mode switch
    {
        ExtractionUserMode.Auto => "自动整理",
        ExtractionUserMode.Paused => "已暂停整理",
        _ => "状态未知"
    };

    public static string State(ExtractionRuntimeState state) => state switch
    {
        ExtractionRuntimeState.Idle => "空闲",
        ExtractionRuntimeState.RunningAuto => "正在自动整理",
        ExtractionRuntimeState.RunningManual => "正在立即整理",
        ExtractionRuntimeState.Pausing => "正在安全暂停",
        ExtractionRuntimeState.BlockedByResource => "等待资源条件",
        ExtractionRuntimeState.Error => "需要处理",
        _ => "状态未知"
    };

    public static UserFacingError Error(string? code) => code switch
    {
        "EXTRACTION_RESOURCE_BUSY" => new("EXTRACTION_RESOURCE_BUSY","记忆整理正在等待","当前系统资源占用较高；原始归档和标准对话仍正常保存，空闲后会自动继续。"),
        "EXTRACTION_USER_ACTIVE" => new("EXTRACTION_USER_ACTIVE","记忆整理正在等待","检测到你正在使用电脑；原始归档和标准对话仍正常保存，空闲后会自动继续。"),
        "EXTRACTION_IDLE_SOURCE_UNAVAILABLE" => new("EXTRACTION_IDLE_SOURCE_UNAVAILABLE","记忆整理正在等待","Windows 暂时无法提供最后输入时间；原始归档和标准对话仍正常保存。"),
        "EXTRACTION_CPU_BUSY" => new("EXTRACTION_CPU_BUSY","记忆整理正在等待","处理器当前较忙；原始归档和标准对话仍正常保存，负载降低后会自动继续。"),
        "EXTRACTION_MEMORY_BUSY" => new("EXTRACTION_MEMORY_BUSY","记忆整理正在等待","当前可用内存较少；原始归档和标准对话仍正常保存，资源恢复后会自动继续。"),
        "EXTRACTION_HEAVY_PROCESS" => new("EXTRACTION_HEAVY_PROCESS","记忆整理正在等待","检测到配置的高负载程序；原始归档和标准对话仍正常保存，结束后会自动继续。"),
        "EXTRACTION_CANONICAL_INTEGRITY_FAILED" => new("EXTRACTION_CANONICAL_INTEGRITY_FAILED","标准对话完整性检查失败","记忆整理已停止读取受影响的标准对话。原始归档仍保持不变。"),
        "EXTRACTION_CANONICAL_STALE_REVISION" => new("EXTRACTION_CANONICAL_STALE_REVISION","已安全跳过旧修订","该队列条目引用了已经换代的标准对话修订；旧条目已隔离，当前修订会重新入队。"),
        "EXTRACTION_QUEUE_NO_PROGRESS" => new("EXTRACTION_QUEUE_NO_PROGRESS","记忆整理未取得队列进度","待整理内容存在，但本轮未能租用任何条目。请检查耐久队列和并发任务。"),
        "EXTRACTION_CRITICAL_MEMORY" => new("EXTRACTION_CRITICAL_MEMORY","可用内存严重不足","为保护当前工作，本轮手动整理未启动。请释放内存后重试。"),
        "EXTRACTION_INTERNAL_ERROR" => new("EXTRACTION_INTERNAL_ERROR","记忆整理遇到错误","本轮整理未完成，待整理内容仍已保留，可以稍后重试。"),
        "EXTRACTION_AGENT_RESTARTED" => new("EXTRACTION_AGENT_RESTARTED","后台整理任务已中断","后台 Agent 曾在手动整理期间重启；未完成条目仍保留在耐久队列中，可以重新开始。"),
        "EXTRACTION_AGENT_IPC_UNAVAILABLE" => new("EXTRACTION_AGENT_IPC_UNAVAILABLE","后台 Agent 暂时未响应","手动整理请求未被后台 Agent 接管，待整理内容仍保持不变。"),
        "EXTRACTION_IPC_STATUS_INVALID" => new("EXTRACTION_IPC_STATUS_INVALID","整理状态记录不可读","实时状态记录未通过校验；待整理队列和原始、标准内容未因此修改。"),
        "AGENT_IPC_NOT_READY" => new("AGENT_IPC_NOT_READY","后台 Agent 尚未就绪","Agent 进程可能存在，但 IPC readiness 尚未完成；本次没有创建手动整理任务。"),
        "AGENT_IPC_PROTOCOL_MISMATCH" => new("AGENT_IPC_PROTOCOL_MISMATCH","Agent 协议不兼容","GUI 与后台 Agent 的 IPC 协议版本不一致；已拒绝创建手动整理任务。"),
        "AGENT_IPC_ENDPOINT_OWNER_MISMATCH" => new("AGENT_IPC_ENDPOINT_OWNER_MISMATCH","Agent 端点归属异常","IPC readiness 不属于当前数据目录或预期 Agent，可安全重启受管 Agent 后重试。"),
        "EXTRACTION_NO_PENDING_WORK" => new("EXTRACTION_NO_PENDING_WORK","当前没有可整理内容","待整理队列为空，没有创建手动整理任务。"),
        "EXTRACTION_NO_ACTIVE_MANUAL_RUN" => new("EXTRACTION_NO_ACTIVE_MANUAL_RUN","当前没有可停止的任务","没有有效的耐久 Run-ID，因此未发送停止请求。"),
        "EXTRACTION_INVALID_PSEUDO_RUN" => new("EXTRACTION_INVALID_PSEUDO_RUN","已清理无效运行状态","未获 Agent 确认的旧 0/0 状态已清理；待整理内容保持不变。"),
        "EXTRACTION_REQUEST_CANCELLED_BEFORE_ACK" => new("EXTRACTION_REQUEST_CANCELLED_BEFORE_ACK","请求未创建","请求在 Agent 确认前已取消，没有创建后台任务。"),
        "AGENT_IPC_COMMAND_UNKNOWN" => new("AGENT_IPC_COMMAND_UNKNOWN","Agent 收到未知命令","未知 IPC 命令已被拒绝，没有创建或停止任何整理任务。"),
        _ => new(code ?? "EXTRACTION_UNKNOWN_ERROR","记忆整理状态异常","待整理内容仍已保留。请运行诊断并根据技术代码排查。")
    };

    public static string WaitingExplanation(string? code) => code switch
    {
        "EXTRACTION_USER_ACTIVE" => "检测到你正在使用电脑，空闲后会自动继续。",
        "EXTRACTION_IDLE_SOURCE_UNAVAILABLE" => "Windows 暂时无法读取最后一次真实键盘或鼠标输入时间；自动整理会安全等待。",
        "EXTRACTION_CPU_BUSY" => "处理器当前较忙，负载降低后会自动继续。",
        "EXTRACTION_MEMORY_BUSY" => "当前可用内存较少，资源恢复后会自动继续。",
        "EXTRACTION_HEAVY_PROCESS" => "检测到配置的高负载程序，结束后会自动继续。",
        "EXTRACTION_MANUAL_ONLY" => "当前设置为仅手动整理，可随时点击“立即整理”。",
        "EXTRACTION_PAUSED_BY_USER" => "整理已按你的选择暂停；原始归档和标准对话仍正常保存。",
        _ => "正在等待适合的后台整理时机。"
    };
    public static ExtractionStatusView Status(ExtractionControlState state, int pending)
    {
        var error = state.RuntimeState == ExtractionRuntimeState.Error ? Error(state.ErrorCode) : null;
        return new ExtractionStatusView(
            state.UserMode,
            state.RuntimeState,
            pending,
            Mode(state.UserMode),
            State(state.RuntimeState),
            $"待整理内容：{pending}",
            error);
    }
}

public sealed class AlwaysAvailableResourcePolicy : IResourcePolicy
{
    public ResourcePolicyDecision Evaluate(ExtractionResourceSnapshot snapshot) =>
        new(true, null, "当前策略允许运行规则化记忆整理。");
}
