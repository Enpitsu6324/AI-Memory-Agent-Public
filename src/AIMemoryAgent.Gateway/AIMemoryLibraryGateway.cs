using System.Diagnostics;
using System.Text.Json;
using AIMemoryAgent.Access;
using AIMemoryAgent.Adapters.OpenAI.Local;
using AIMemoryAgent.Adapters.OpenAI.Raw;
using AIMemoryAgent.Canonical;
using AIMemoryAgent.Collector.OpenAI.Local;
using AIMemoryAgent.Extraction;
using AIMemoryAgent.MemoryCore;
using AIMemoryAgent.SearchIndex;

namespace AIMemoryAgent.Gateway;

public sealed class AIMemoryLibraryGateway : IAIMemoryLibraryGateway
{
    private readonly ProductPaths _paths;
    private readonly ProductSettingsStore _settings;
    private readonly SqliteSearchIndexService _index;
    private readonly FilePendingExtractionQueue _queue;
    private readonly CanonicalExtractionSource _source;
    private readonly FileExtractionControlStore _control;
    private readonly ExtractionScheduler _scheduler;
    private readonly IWorkloadDetector _detector;
    private readonly UserPriorityResourcePolicy _policy;
    private readonly WindowsStartupRegistrar _startup;
    private readonly object _manualRunGate = new();
    private CancellationTokenSource? _manualRunCancellation;
    private readonly string? _codexHome;
    private readonly SemaphoreSlim _maintenanceGate = new(1, 1);
    private readonly ManualRunIpcStore _manualIpc;
    private readonly AutoExtractionStatusStore _autoIpc;
    private readonly bool _isAgentHost;
    private Task<UserOperationResult>? _agentManualTask;
    private readonly string _agentExecutablePath;
    private readonly string _agentArguments;
    private readonly TimeSpan _ipcAckTimeout;
    private readonly TimeSpan _manualRunStallTimeout;
    private readonly SemaphoreSlim _agentRecoveryGate = new(1, 1);
    private readonly AgentRecoveryGuard _agentRecovery;

    public AIMemoryLibraryGateway(ProductPaths paths, string agentExecutablePath, string? explicitCodexHome = null, bool resetAutoStabilityOnStartup = false, IWorkloadDetector? workloadDetector = null, bool isAgentHost = true, IMemoryCandidateExtractor? candidateExtractor = null, TimeSpan? ipcAckTimeout = null, TimeSpan? manualRunStallTimeout = null)
    {
        _paths = paths;
        _codexHome = explicitCodexHome;
        Directory.CreateDirectory(paths.DataRoot);
        Directory.CreateDirectory(paths.ControlRoot);
        _settings = new ProductSettingsStore(paths.SettingsPath, paths.DataRoot);
        _index = new SqliteSearchIndexService(paths.IndexRoot, paths.CanonicalRoot, paths.MemoryRoot);
        _queue = new FilePendingExtractionQueue(paths.MemoryRoot);
        _source = new CanonicalExtractionSource(paths.CanonicalRoot, _queue);
        _control = new FileExtractionControlStore(paths.MemoryRoot);
        _manualIpc = new ManualRunIpcStore(paths.ControlRoot);
        _autoIpc = new AutoExtractionStatusStore(paths.ControlRoot);
        _isAgentHost = isAgentHost;
        _agentExecutablePath = Path.GetFullPath(agentExecutablePath);
        _agentArguments = "--data-root \"" + paths.DataRoot.Replace("\"", "\\\"") + "\"";
        _ipcAckTimeout = ipcAckTimeout ?? TimeSpan.FromSeconds(10);
        _manualRunStallTimeout = manualRunStallTimeout ?? TimeSpan.FromSeconds(30);
        _agentRecovery = new AgentRecoveryGuard(paths.ControlRoot);
        if (_isAgentHost && resetAutoStabilityOnStartup) _manualIpc.RecoverAfterAgentRestart();
        _detector = workloadDetector ?? new WindowsWorkloadDetector(() => _settings.Load());
        _policy = new UserPriorityResourcePolicy(() => _settings.Load());
        _scheduler = new ExtractionScheduler(
            _queue,
            _control,
            _source,
            candidateExtractor ?? new RuleBasedMemoryCandidateExtractor(),
            new MemoryEngine(new FileMemoryRepository(paths.MemoryRoot)),
            _detector,
            _policy,
            resetAutoStabilityOnStartup);
        _startup = new WindowsStartupRegistrar(_agentExecutablePath, _agentArguments);
    }

    public ProductPaths Paths => _paths;
    public bool IsManualRunActive => _manualIpc.ReadStatus().IsActive;

    public ValueTask<SearchCapabilities> GetSearchCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        _index.GetSearchCapabilitiesAsync(cancellationToken);
    public ValueTask<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await _index.SearchAsync(request, cancellationToken).ConfigureAwait(false), cancellationToken));
    public ValueTask<ConversationView> OpenConversationAsync(ConversationRequest request, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await _index.OpenConversationAsync(request, cancellationToken).ConfigureAwait(false), cancellationToken));
    public ValueTask<ConversationMatchView?> FindConversationMatchAsync(ConversationMatchRequest request, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await _index.FindConversationMatchAsync(request, cancellationToken).ConfigureAwait(false), cancellationToken));
    public ValueTask<LibraryRecordView> OpenRecordAsync(RecordRequest request, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await _index.OpenRecordAsync(request, cancellationToken).ConfigureAwait(false), cancellationToken));
    public ValueTask<SearchIndexStatus> GetIndexStatusAsync(CancellationToken cancellationToken = default) =>
        _index.GetIndexStatusAsync(cancellationToken);
    public ValueTask<IndexUpdateResult> ReconcileIndexAsync(CancellationToken cancellationToken = default) =>
        _index.ReconcileIndexAsync(cancellationToken);
    public ValueTask<IndexRebuildResult> RebuildIndexAsync(CancellationToken cancellationToken = default) =>
        _index.RebuildIndexAsync(cancellationToken);

    public ValueTask<ProductSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await GetSettingsCoreAsync(cancellationToken).ConfigureAwait(false), cancellationToken));

    private ValueTask<ProductSettings> GetSettingsCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_settings.Load());
    }

    public ValueTask<UserOperationResult> SaveSettingsAsync(ProductSettings settings, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await SaveSettingsCoreAsync(settings, cancellationToken).ConfigureAwait(false), cancellationToken));

    private ValueTask<UserOperationResult> SaveSettingsCoreAsync(ProductSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            _settings.Save(settings);
            var control = _control.Load();
            _control.Save(control with { StartConditionSinceUtc = null });
            return ValueTask.FromResult(Ok("设置已保存", "新的记忆整理设置已生效；自动条件稳定计时已安全重新计算。"));
        }
        catch (ProductGatewayException exception)
        {
            return ValueTask.FromResult(Fail("设置未保存", exception.Message, exception.Code));
        }
    }

    public ValueTask<ExtractionControlView> GetExtractionControlAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await GetExtractionControlCoreAsync(cancellationToken).ConfigureAwait(false), cancellationToken));

    private ValueTask<ExtractionControlView> GetExtractionControlCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var manualStatus = _manualIpc.ReadStatus();
        var ipcHealth = InspectAgentHealth();
        var recovery = _agentRecovery.Inspect(DateTime.UtcNow);
        var queueSnapshot = ReadPendingQueueSnapshot();
        var pending = queueSnapshot.CurrentPending;
        var controlState = _control.Load();
        var status = ChineseExtractionText.Status(controlState, pending);
        var snapshot = _detector.Observe(pending);
        var settings = _settings.Load();
        var plan = AdaptiveExtractionPlanner.Select(settings, snapshot);
        var policyStatus = _policy.Describe(snapshot, controlState.StartConditionSinceUtc);
        var manualOwnsExecution = manualStatus.IsActive
            && manualStatus.ExecutionOwner == ManualRunExecutorOwner.Manual
            && manualStatus.LeaseState == ManualRunLeaseState.Owned;
        var automaticState = manualOwnsExecution ? "已让位给手动整理"
            : status.UserMode == ExtractionUserMode.Paused ? "已暂停"
            : status.RuntimeState == ExtractionRuntimeState.RunningAuto ? plan.UseLowProcessPriority ? "轻负载运行中" : "正常批次运行中"
            : policyStatus.Decision.MayRun ? plan.UseLowProcessPriority ? "当前可轻负载运行" : "当前可运行"
            : policyStatus.Decision.ErrorCode is "EXTRACTION_CPU_BUSY" or "EXTRACTION_MEMORY_BUSY" or "EXTRACTION_HEAVY_PROCESS" ? "已暂停：" + policyStatus.Decision.ChineseReason
            : "等待条件：" + policyStatus.Decision.ChineseReason;
        var automaticMode = status.UserMode == ExtractionUserMode.Paused
            ? "已暂停"
            : UserPriorityResourcePolicy.PolicyName(settings.ExtractionPolicy);
        var manualView = ToManualView(manualStatus, ipcHealth, pending);
        var autoView = ToAutoView(_autoIpc.Read(), ipcHealth, pending, manualOwnsExecution);
        var runtimeBusy = status.RuntimeState is ExtractionRuntimeState.RunningAuto or ExtractionRuntimeState.Pausing;
        var ipcActionsReady = _isAgentHost || ipcHealth.AgentIpcReady;
        var agentView = new AgentIpcHealthView(ipcHealth.AgentProcessAlive, ipcHealth.AgentIpcReady,
            ipcHealth.AgentProtocolCompatible, ipcHealth.AgentHeartbeatFresh, ipcHealth.AgentProcessId,
            ipcHealth.AgentProtocolVersion, ipcHealth.LastReadyUtc, ipcHealth.StateZhCn, ipcHealth.ErrorCode,
            ipcHealth.AgentExecutablePresent, ipcHealth.UnexpectedTerminationSuspected,
            !ipcHealth.AgentProcessAlive && ipcHealth.AgentExecutablePresent ? recovery.StateZhCn : null,
            recovery.AttemptsInWindow, recovery.NextAttemptUtc);
        return ValueTask.FromResult(new ExtractionControlView(
            status.ModeTextZhCn,
            automaticState,
            pending,
            status.UserMode == ExtractionUserMode.Paused,
            status.UserMode == ExtractionUserMode.Auto,
            status.UserMode == ExtractionUserMode.Paused,
            ipcActionsReady && !manualStatus.IsActive && !runtimeBusy,
            status.Error?.Code,
            policyStatus.Conditions,
            policyStatus.EstimatedStartZhCn,
            snapshot.UserIdleSourceAvailable ? snapshot.UserIdleSeconds : null,
            snapshot.UserIdleSourceAvailable,
            automaticMode,
            manualStatus.IsActive ? ManualStateZhCn(manualStatus.State) : "未运行",
            ipcActionsReady && manualStatus.CanStop,
            manualView,
            agentView,
            ExecutionOwnerZhCn(manualStatus.IsActive ? manualStatus.ExecutionOwner : RuntimeOwner(controlState.RuntimeState)),
            LeaseStateZhCn(manualStatus.IsActive ? manualStatus.LeaseState : ManualRunLeaseState.None),
            autoView,
            queueSnapshot));
    }
    public ValueTask<UserOperationResult> PauseExtractionAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await PauseExtractionCoreAsync(cancellationToken).ConfigureAwait(false), cancellationToken));

    private ValueTask<UserOperationResult> PauseExtractionCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _scheduler.PauseExtraction();
        return ValueTask.FromResult(Ok("已暂停记忆整理", "原始归档、标准对话与搜索更新仍会继续。"));
    }

    public ValueTask<UserOperationResult> ResumeAutomaticExtractionAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await ResumeAutomaticExtractionCoreAsync(cancellationToken).ConfigureAwait(false), cancellationToken));

    private ValueTask<UserOperationResult> ResumeAutomaticExtractionCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            _scheduler.ResumeAuto();
            return ValueTask.FromResult(Ok("已恢复自动整理", "系统会按设置的模式，在资源允许时以自适应批次整理。"));
        }
        catch (ExtractionOperationException exception)
        {
            return ValueTask.FromResult(Fail("暂时无法恢复", "当前整理批次仍在安全结束。", exception.Code));
        }
    }

    public ValueTask<UserOperationResult> RunExtractionNowAsync(int maximumItems, CancellationToken cancellationToken = default) =>
        RunExtractionNowAsync(maximumItems, null, cancellationToken);

    public ValueTask<UserOperationResult> RunExtractionNowAsync(int batchSize, IProgress<ExtractionBatchView>? progress, CancellationToken cancellationToken = default)
    {
        var existing = _manualIpc.ReadStatus();
        if (existing.IsActive)
            return ValueTask.FromResult(ExistingManualRunResult(existing));
        return _isAgentHost
            ? RunExtractionDirectAsync(batchSize, progress, null, null, cancellationToken)
            : RequestAgentManualRunAsync(batchSize, progress, cancellationToken);
    }

    public async Task RunManualRunIpcWorkerAsync(CancellationToken cancellationToken = default)
    {
        if (!_isAgentHost) return;
        var instanceId = Guid.NewGuid().ToString("N");
        var startedUtc = DateTime.UtcNow;
        var nextReadinessUtc = DateTime.MinValue;
        _manualIpc.RecoverAfterAgentRestart();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (DateTime.UtcNow >= nextReadinessUtc)
                    {
                        WriteAgentHeartbeat();
                        _manualIpc.WriteReadiness(instanceId, startedUtc, _agentExecutablePath);
                        nextReadinessUtc = DateTime.UtcNow.AddSeconds(1);
                    }
                    await ProcessManualRunCommandsAsync(cancellationToken).ConfigureAwait(false);
                    _manualIpc.MarkStalledIfNeeded(_manualRunStallTimeout);
                    lock (_manualRunGate)
                    {
                        if (_agentManualTask?.IsCompleted == true) _agentManualTask = null;
                        if (_agentManualTask is null)
                        {
                            var durable = _manualIpc.ReadStatus();
                            if (durable.IsActive && durable.State is ManualRunIpcState.Requested or ManualRunIpcState.WaitingForLease or ManualRunIpcState.Running or ManualRunIpcState.Stalled)
                                _agentManualTask = RunExtractionDirectAsync(durable.BatchSize, null, null, durable, CancellationToken.None).AsTask();
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                catch
                {
                    try { _manualIpc.WriteReadiness(instanceId, startedUtc, _agentExecutablePath, "recovering"); } catch { }
                }
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
        }
        finally { try { _manualIpc.ClearReadiness(instanceId); } catch { } }
    }

    public ValueTask ProcessManualRunCommandsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_isAgentHost) return ValueTask.CompletedTask;
        foreach (var command in _manualIpc.ReadCommands())
        {
            if (command.ProtocolVersion != ManualRunIpcStore.CurrentProtocolVersion)
            {
                WriteCommandAck(command, false, null, 0, 0, "AGENT_IPC_PROTOCOL_MISMATCH");
                _manualIpc.CompleteCommand(command.CommandId);
                continue;
            }

            if (command.Kind == "start")
            {
                if (_manualIpc.ReadAck(command.CommandId) is not null)
                {
                    _manualIpc.CompleteCommand(command.CommandId);
                    continue;
                }
                var current = _manualIpc.ReadStatus();
                if (current.IsActive)
                {
                    WriteCommandAck(command, true, current.RunId, current.TargetAtStart, current.PendingAtStart, null);
                    _manualIpc.CompleteCommand(command.CommandId);
                    continue;
                }
                lock (_manualRunGate)
                {
                    if (_manualRunCancellation is not null || _agentManualTask is { IsCompleted: false })
                    {
                        // The first request is between task dispatch and durable Run creation. Keep this duplicate
                        // command queued; the next worker pass will attach it to the same Run instead of rejecting it.
                        continue;
                    }
                    _agentManualTask = RunExtractionDirectAsync(command.BatchSize, null, command, null, CancellationToken.None).AsTask();
                    _ = _agentManualTask.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
            else if (command.Kind == "stop")
            {
                var current = _manualIpc.ReadStatus();
                var accepted = current.IsValidDurableRun && current.RunId == command.RunId && current.CanStop;
                if (accepted)
                {
                    _manualIpc.MarkStopping(command.RunId!);
                    CancelActiveManualRun();
                }
                WriteCommandAck(command, accepted, accepted ? current.RunId : null,
                    accepted ? current.TargetAtStart : 0, accepted ? current.PendingAtStart : 0,
                    accepted ? null : "EXTRACTION_NO_ACTIVE_MANUAL_RUN");
                _manualIpc.CompleteCommand(command.CommandId);
            }
            else
            {
                WriteCommandAck(command, false, null, 0, 0, "AGENT_IPC_COMMAND_UNKNOWN");
                _manualIpc.CompleteCommand(command.CommandId);
            }
        }
        return ValueTask.CompletedTask;
    }

    private async ValueTask<UserOperationResult> RequestAgentManualRunAsync(int batchSize, IProgress<ExtractionBatchView>? progress, CancellationToken cancellationToken)
    {
        var health = await EnsureAgentIpcReadyAsync(cancellationToken).ConfigureAwait(false);
        if (!health.AgentIpcReady)
            return Fail("后台 Agent 尚未就绪", "正在尝试恢复 IPC 连接；本次未创建手动整理任务，待整理内容保持不变。", health.ErrorCode ?? "AGENT_IPC_NOT_READY");

        var settings = _settings.Load();
        var boundedBatch = Math.Clamp(batchSize, 1, settings.ExtractionBatchSize);
        var command = _manualIpc.EnqueueStart(boundedBatch);
        var deadline = DateTime.UtcNow + _ipcAckTimeout;
        ManualRunIpcAck? ack = null;
        var delay = 100;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ack = _manualIpc.ReadAck(command.CommandId);
            if (ack is not null) break;
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            delay = Math.Min(800, delay * 2);
        }
        if (ack is null)
        {
            var cancelled = _manualIpc.CancelUnacknowledgedCommand(command.CommandId);
            if (!cancelled) ack = _manualIpc.ReadAck(command.CommandId);
            if (ack is null)
                return Fail("后台 Agent 未确认请求", "本次请求未获得 Agent 确认，因此没有创建手动整理任务，也不会显示 0/0 的伪进度。", "EXTRACTION_AGENT_IPC_UNAVAILABLE");
        }
        _manualIpc.CompleteAck(command.CommandId);
        if (!ack.Accepted || string.IsNullOrWhiteSpace(ack.RunId) || ack.TargetAtStart <= 0)
        {
            var error = ChineseExtractionText.Error(ack.ErrorCode);
            return Fail(error.TitleZhCn, error.DescriptionZhCn, ack.ErrorCode ?? "EXTRACTION_AGENT_IPC_UNAVAILABLE");
        }

        ManualRunIpcStatus? lastKnown = null;
        DateTime? reportedUpdate = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = _manualIpc.ReadStatus();
            if (status.RunId == ack.RunId && status.IsValidDurableRun)
            {
                lastKnown = status;
                if (reportedUpdate != status.UpdatedUtc)
                {
                    reportedUpdate = status.UpdatedUtc;
                    progress?.Report(ToBatchView(status));
                }
                if (!status.IsActive) return OperationFromManualStatus(status);
            }
            var currentHealth = InspectAgentHealth();
            if (!currentHealth.AgentIpcReady && lastKnown is not null)
            {
                progress?.Report(ToBatchView(lastKnown));
                if (!currentHealth.AgentProcessAlive)
                    _ = await EnsureAgentIpcReadyAsync(cancellationToken).ConfigureAwait(false);
            }
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<AgentIpcHealthSnapshot> EnsureAgentIpcReadyAsync(CancellationToken cancellationToken)
    {
        var current = InspectAgentHealth();
        if (current.AgentIpcReady || _isAgentHost) return current;
        await _agentRecoveryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var delays = new[] { 100, 200, 400, 800, 1200 };
            foreach (var delay in delays)
            {
                current = InspectAgentHealth();
                if (current.AgentIpcReady) return current;
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }

            if (!current.AgentExecutablePresent || current.AgentProcessAlive) return current;
            var decision = _agentRecovery.TryBeginAttempt(DateTime.UtcNow);
            if (!decision.Allowed)
                return current with { StateZhCn = decision.StateZhCn, ErrorCode = decision.ErrorCode };
            if (!StartAgentProcess())
                return current with { StateZhCn = "后台 Agent 启动失败，已进入安全退避", ErrorCode = "AGENT_START_FAILED" };

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(8);
            while (DateTime.UtcNow < deadline)
            {
                current = InspectAgentHealth();
                if (current.AgentIpcReady)
                {
                    _agentRecovery.RecordReady(DateTime.UtcNow);
                    return current;
                }
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
            return current;
        }
        finally { _agentRecoveryGate.Release(); }
    }

    private bool StartAgentProcess()
    {
        if (!File.Exists(_agentExecutablePath)) return false;
        try
        {
            return Process.Start(new ProcessStartInfo(_agentExecutablePath, _agentArguments)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(_agentExecutablePath)!,
                WindowStyle = ProcessWindowStyle.Hidden
            }) is not null;
        }
        catch
        {
            return false;
        }
    }

    private AgentIpcHealthSnapshot InspectAgentHealth()
    {
        var health = _manualIpc.InspectHealth(_agentExecutablePath, AgentHeartbeatPath());
        if (health.AgentIpcReady)
        {
            _agentRecovery.RecordReady(DateTime.UtcNow);
            return health;
        }
        if (!health.AgentProcessAlive && health.AgentExecutablePresent)
        {
            var decision = _agentRecovery.Inspect(DateTime.UtcNow);
            if (!decision.Allowed)
                return health with { StateZhCn = decision.StateZhCn, ErrorCode = decision.ErrorCode };
        }
        return health;
    }

    private async ValueTask<UserOperationResult> RunExtractionDirectAsync(int batchSize, IProgress<ExtractionBatchView>? progress,
        ManualRunIpcCommand? command, ManualRunIpcStatus? resume, CancellationToken cancellationToken)
    {
        CancellationTokenSource manualCancellation;
        lock (_manualRunGate)
        {
            if (_manualRunCancellation is not null)
            {
                var existing = _manualIpc.ReadStatus();
                return existing.IsActive ? ExistingManualRunResult(existing)
                    : Ok("手动整理正在建立", "正在连接到同一轮手动整理，请稍候查看当前进度。");
            }
            manualCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _manualRunCancellation = manualCancellation;
        }

        var runId = resume?.RunId ?? Guid.NewGuid().ToString("N");
        var requestId = resume?.RequestId ?? command?.CommandId ?? "direct-" + Guid.NewGuid().ToString("N");
        var started = resume?.StartedUtc ?? DateTime.UtcNow;
        var pendingAtStart = resume?.PendingAtStart ?? 0;
        var boundedBatch = Math.Max(1, resume?.BatchSize ?? batchSize);
        var target = resume?.TargetAtStart ?? 0;
        var baseline = resume;
        var acknowledged = resume is not null || command is null;
        try
        {
            return await Task.Run(async () =>
            {
                if (resume is null)
                {
                    var pendingBeforeReconcile = _queue.OutstandingCount;
                    ReconcileExtractionSource();
                    pendingAtStart = Math.Max(pendingBeforeReconcile, _queue.OutstandingCount);
                    var settings = _settings.Load();
                    boundedBatch = Math.Clamp(batchSize, 1, settings.ExtractionBatchSize);
                    var budget = Math.Max(boundedBatch, settings.ManualRunItemBudget);
                    target = Math.Min(pendingAtStart, budget);
                    if (target <= 0)
                    {
                        if (command is not null)
                        {
                            WriteCommandAck(command, false, null, 0, pendingAtStart, "EXTRACTION_NO_PENDING_WORK");
                            _manualIpc.CompleteCommand(command.CommandId);
                        }
                        _manualIpc.WriteStatus(_manualIpc.Empty());
                        return new UserOperationResult(true, "当前没有可整理内容", "待整理队列当前为空，没有创建手动整理任务。", null,
                            new ExtractionBatchView(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, 0));
                    }
                    var hardBlock = ManualPreflightBlock(_detector.Observe(_queue.OutstandingCount));
                    if (hardBlock is not null)
                    {
                        if (command is not null)
                        {
                            WriteCommandAck(command, false, null, 0, pendingAtStart, hardBlock);
                            _manualIpc.CompleteCommand(command.CommandId);
                        }
                        _manualIpc.WriteStatus(_manualIpc.Empty(hardBlock));
                        var error = ChineseExtractionText.Error(hardBlock);
                        return Fail(error.TitleZhCn, error.DescriptionZhCn, hardBlock);
                    }

                    _scheduler.RequestManualPriority();
                    var created = NewManualStatus(runId!, requestId!, ManualRunIpcState.Requested, started, target, pendingAtStart, boundedBatch)
                        with { ExecutionOwner = RuntimeOwner(_scheduler.CurrentRuntimeState), LeaseState = ManualRunLeaseState.Waiting };
                    if (command is not null)
                    {
                        var ackValue = new ManualRunIpcAck(2, ManualRunIpcStore.CurrentProtocolVersion, command.CommandId,
                            true, runId, target, pendingAtStart, null, Environment.ProcessId, DateTime.UtcNow);
                        if (!_manualIpc.TryCommitRunAndAck(command, created, ackValue))
                        {
                            _manualIpc.CompleteCancellation(command.CommandId);
                            return Fail("本次请求未创建", "GUI 已在 Agent 确认前取消请求；没有创建手动整理任务。", "EXTRACTION_REQUEST_CANCELLED_BEFORE_ACK");
                        }
                    }
                    else _manualIpc.WriteStatus(created);
                    baseline = created;
                    acknowledged = true;
                }

                var remaining = Math.Max(0, target - (baseline?.DurableCompleted ?? 0));
                if (remaining == 0)
                {
                    var complete = baseline! with
                    {
                        State = ManualRunIpcState.Completed,
                        UpdatedUtc = DateTime.UtcNow,
                        ExecutionOwner = ManualRunExecutorOwner.None,
                        LeaseState = ManualRunLeaseState.Released
                    };
                    _manualIpc.WriteStatus(complete);
                    return OperationFromManualStatus(complete);
                }

                ExtractionBatchResult result;
                if (IsDiskCriticallyLow())
                {
                    var pending = _queue.OutstandingCount;
                    result = new ExtractionBatchResult(pending, Math.Min(pending, remaining), 0, 0, 0, 0, 0, 0, 0, pending, "EXTRACTION_CRITICAL_DISK");
                }
                else
                {
                    while (true)
                    {
                        manualCancellation.Token.ThrowIfCancellationRequested();
                        _scheduler.RequestManualPriority();
                        var owner = RuntimeOwner(_scheduler.CurrentRuntimeState);
                        baseline = _manualIpc.UpdateStatus(shared => shared.RunId == runId && shared.State != ManualRunIpcState.Stopping
                            ? shared with
                            {
                                State = ManualRunIpcState.WaitingForLease,
                                UpdatedUtc = DateTime.UtcNow,
                                ExecutionOwner = owner,
                                LeaseState = ManualRunLeaseState.Waiting,
                                BlockedReason = null
                            }
                            : shared);
                        try
                        {
                            result = await _scheduler.RunExtractionNowDetailedAsync(remaining, boundedBatch, partial =>
                            {
                                var merged = MergeBatch(baseline!, ToView(partial));
                                _manualIpc.UpdateStatus(shared => StatusFromBatch(baseline!,
                                    shared.RunId == runId && shared.State == ManualRunIpcState.Stopping ? ManualRunIpcState.Stopping : ManualRunIpcState.Running,
                                    merged));
                                progress?.Report(merged);
                            }, manualCancellation.Token, () =>
                            {
                                _manualIpc.UpdateStatus(shared => shared.RunId == runId
                                    ? shared with
                                    {
                                        State = shared.State == ManualRunIpcState.Stopping ? ManualRunIpcState.Stopping : ManualRunIpcState.Running,
                                        UpdatedUtc = DateTime.UtcNow,
                                        ExecutionOwner = ManualRunExecutorOwner.Manual,
                                        LeaseState = ManualRunLeaseState.Owned,
                                        LastProgressUtc = DateTime.UtcNow,
                                        BlockedReason = null
                                    }
                                    : shared);
                            }).ConfigureAwait(false);
                            break;
                        }
                        catch (ExtractionOperationException exception) when (exception.Code == "EXTRACTION_ALREADY_RUNNING")
                        {
                            await Task.Delay(200, manualCancellation.Token).ConfigureAwait(false);
                        }
                    }
                }

                if (result.Scanned > 0) QueueIndexRefresh();
                var view = MergeBatch(baseline!, ToView(result));
                var terminalState = result.BlockedReason == "EXTRACTION_CANCELLED" ? ManualRunIpcState.Stopped
                    : result.BlockedReason is null ? ManualRunIpcState.Completed
                    : result.Scanned == 0 ? ManualRunIpcState.Blocked : ManualRunIpcState.Failed;
                var terminalStatus = StatusFromBatch(baseline!, terminalState, view) with
                {
                    ExecutionOwner = ManualRunExecutorOwner.None,
                    LeaseState = ManualRunLeaseState.Released,
                    LastProgressUtc = DateTime.UtcNow
                };
                _manualIpc.WriteStatus(terminalStatus);
                progress?.Report(view);
                return OperationFromManualStatus(terminalStatus);
            }).ConfigureAwait(false);
        }
        catch (ExtractionOperationException exception)
        {
            if (!acknowledged && command is not null)
            {
                WriteCommandAck(command, false, null, 0, pendingAtStart, exception.Code);
                _manualIpc.CompleteCommand(command.CommandId);
                _manualIpc.WriteStatus(_manualIpc.Empty(exception.Code));
            }
            else WriteManualFailure(runId!, requestId!, started, target, pendingAtStart, boundedBatch, exception.Code, baseline);
            var error = ChineseExtractionText.Error(exception.Code);
            return Fail(error.TitleZhCn, error.DescriptionZhCn, exception.Code);
        }
        catch (OperationCanceledException)
        {
            if (!acknowledged)
            {
                if (command is not null) _manualIpc.CompleteCommand(command.CommandId);
                _manualIpc.WriteStatus(_manualIpc.Empty("EXTRACTION_CANCELLED"));
                return Fail("本次请求已取消", "Agent 尚未创建手动整理任务。", "EXTRACTION_CANCELLED");
            }
            var current = _manualIpc.ReadStatus();
            var stopped = current.IsValidDurableRun ? current with
            {
                State = ManualRunIpcState.Stopped,
                UpdatedUtc = DateTime.UtcNow,
                BlockedReason = "EXTRACTION_CANCELLED",
                ExecutionOwner = ManualRunExecutorOwner.None,
                LeaseState = ManualRunLeaseState.Released
            } : _manualIpc.Empty("EXTRACTION_CANCELLED");
            _manualIpc.WriteStatus(stopped);
            return stopped.IsValidDurableRun ? OperationFromManualStatus(stopped) : Fail("本次请求已取消", "没有创建手动整理任务。", "EXTRACTION_CANCELLED");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            var code = CodeOf(exception, "EXTRACTION_INTERNAL_ERROR");
            if (!acknowledged && command is not null)
            {
                WriteCommandAck(command, false, null, 0, pendingAtStart, code);
                _manualIpc.CompleteCommand(command.CommandId);
                _manualIpc.WriteStatus(_manualIpc.Empty(code));
            }
            else WriteManualFailure(runId!, requestId!, started, target, pendingAtStart, boundedBatch, code, baseline);
            return Fail("本轮整理未完成", "待整理内容仍已耐久保留，可以稍后重试。", code);
        }
        finally
        {
            lock (_manualRunGate)
            {
                if (ReferenceEquals(_manualRunCancellation, manualCancellation)) _manualRunCancellation = null;
            }
            manualCancellation.Dispose();
        }
    }
    public ValueTask<UserOperationResult> StopExtractionNowAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var current = _manualIpc.ReadStatus();
        if (!current.IsValidDurableRun || !current.CanStop)
            return ValueTask.FromResult(Ok("当前没有可停止的手动整理", "没有有效的耐久 Run-ID，因此未发送停止请求。"));
        if (_isAgentHost)
        {
            if (!_manualIpc.MarkStopping(current.RunId!))
                return ValueTask.FromResult(Ok("当前没有可停止的手动整理", "运行状态已经变化，未发送停止请求。"));
            CancelActiveManualRun();
            return ValueTask.FromResult(Ok("正在安全停止", "当前条目会在耐久事务边界结束，随后停止继续领取新批次。"));
        }
        return StopExtractionThroughAgentAsync(current, cancellationToken);
    }

    private async ValueTask<UserOperationResult> StopExtractionThroughAgentAsync(ManualRunIpcStatus current, CancellationToken cancellationToken)
    {
        var health = InspectAgentHealth();
        if (!health.AgentIpcReady)
            return Fail("IPC 连接中断", "正在重新连接；已保留最后一次耐久进度，恢复连接前不会发送未知停止请求。", health.ErrorCode ?? "AGENT_IPC_NOT_READY");
        var command = _manualIpc.EnqueueStop(current.RunId!);
        var deadline = DateTime.UtcNow + _ipcAckTimeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ack = _manualIpc.ReadAck(command.CommandId);
            if (ack is not null)
            {
                _manualIpc.CompleteAck(command.CommandId);
                if (ack.Accepted && ack.RunId == current.RunId)
                    return Ok("正在安全停止", "Agent 已确认停止请求；当前条目会在耐久事务边界结束。 ");
                var error = ChineseExtractionText.Error(ack.ErrorCode);
                return Fail(error.TitleZhCn, error.DescriptionZhCn, ack.ErrorCode ?? "EXTRACTION_NO_ACTIVE_MANUAL_RUN");
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        _manualIpc.CancelUnacknowledgedCommand(command.CommandId);
        return Fail("停止请求未获确认", "已保留最后一次耐久进度；没有把未知任务标记为正在停止。", "EXTRACTION_AGENT_IPC_UNAVAILABLE");
    }
    private void CancelActiveManualRun()
    {
        lock (_manualRunGate) _manualRunCancellation?.Cancel();
    }

    private void WriteCommandAck(ManualRunIpcCommand command, bool accepted, string? runId, int target, int pending, string? errorCode) =>
        _manualIpc.WriteAck(new ManualRunIpcAck(2, ManualRunIpcStore.CurrentProtocolVersion, command.CommandId,
            accepted, runId, target, pending, errorCode, Environment.ProcessId, DateTime.UtcNow));

    private string AgentHeartbeatPath() => Path.Combine(_paths.ControlRoot, "agent-heartbeat-v1.json");

    private DurableQueueSnapshotView ReadPendingQueueSnapshot() =>
        new(Math.Max(0, _queue.OutstandingCount), DateTime.UtcNow);

    private static ManualRunIpcStatus NewManualStatus(string runId, string requestId, ManualRunIpcState state, DateTime started,
        int target, int pendingAtStart, int batchSize) => new(2, runId, state, started, DateTime.UtcNow,
        target, pendingAtStart, batchSize, 0, 0, 0, 0, 0, 0, 0, 0, pendingAtStart, 0, null, 0,
        ManualRunIpcStore.CurrentProtocolVersion, requestId);

    private static ManualRunIpcStatus StatusFromBatch(ManualRunIpcStatus baseline, ManualRunIpcState state, ExtractionBatchView batch)
    {
        var completed = Math.Clamp(batch.DurableCompleted, 0, baseline.TargetAtStart);
        var added = Math.Max(0, batch.PendingAfter + completed - baseline.PendingAtStart);
        var currentBatch = batch.Scanned == 0 ? 0 : (batch.Scanned - 1) / Math.Max(1, baseline.BatchSize) + 1;
        return baseline with
        {
            State = state,
            UpdatedUtc = DateTime.UtcNow,
            CurrentBatch = currentBatch,
            Leased = batch.Leased,
            Scanned = batch.Scanned,
            CandidateCreated = batch.CandidateCreated,
            MemoryUpdated = batch.MemoryUpdated,
            Omitted = batch.Omitted,
            Failed = batch.Failed,
            DurableCompleted = completed,
            PendingAfter = batch.PendingAfter,
            DuringRunAdded = added,
            BlockedReason = batch.BlockedReason,
            ElapsedMilliseconds = Math.Max(0, (long)(DateTime.UtcNow - baseline.StartedUtc!.Value).TotalMilliseconds),
            ExecutionOwner = state is ManualRunIpcState.Running or ManualRunIpcState.Stopping ? ManualRunExecutorOwner.Manual : ManualRunExecutorOwner.None,
            LeaseState = state is ManualRunIpcState.Running or ManualRunIpcState.Stopping ? ManualRunLeaseState.Owned : ManualRunLeaseState.Released,
            LastProgressUtc = DateTime.UtcNow
        };
    }

    private static ExtractionBatchView MergeBatch(ManualRunIpcStatus baseline, ExtractionBatchView current) => new(
        baseline.PendingAtStart,
        baseline.TargetAtStart,
        baseline.Leased + current.Leased,
        baseline.Scanned + current.Scanned,
        baseline.CandidateCreated + current.CandidateCreated,
        baseline.MemoryUpdated + current.MemoryUpdated,
        baseline.Omitted + current.Omitted,
        baseline.Failed + current.Failed,
        current.Obsolete,
        current.PendingAfter,
        current.BlockedReason,
        baseline.DurableCompleted + current.DurableCompleted);

    private void WriteManualFailure(string runId, string requestId, DateTime started, int target, int pendingAtStart,
        int batchSize, string code, ManualRunIpcStatus? baseline)
    {
        var pending = _queue.OutstandingCount;
        var status = baseline ?? NewManualStatus(runId, requestId, ManualRunIpcState.Failed, started,
            Math.Max(1, target), Math.Max(1, pendingAtStart), batchSize);
        _manualIpc.WriteStatus(status with
        {
            State = ManualRunIpcState.Failed,
            UpdatedUtc = DateTime.UtcNow,
            PendingAfter = pending,
            BlockedReason = code,
            ElapsedMilliseconds = Math.Max(0, (long)(DateTime.UtcNow - started).TotalMilliseconds),
            ExecutionOwner = ManualRunExecutorOwner.None,
            LeaseState = ManualRunLeaseState.Released
        });
    }

    private static AutoExtractionProgressView? ToAutoView(
        AutoExtractionIpcStatus? value,
        AgentIpcHealthSnapshot health,
        int authoritativePending,
        bool manualOwnsExecution)
    {
        if (value?.IsValid != true) return null;
        var interrupted = value.IsActive && !health.AgentIpcReady;
        var state = interrupted ? "连接中断，保留最后进度" : manualOwnsExecution ? "已让位给手动整理" : value.State switch
        {
            AutoExtractionCycleState.Running => "正在进行",
            AutoExtractionCycleState.Completed => "已完成",
            AutoExtractionCycleState.Paused => "已暂停",
            AutoExtractionCycleState.Failed => "失败",
            AutoExtractionCycleState.YieldedToManual => "已让位给手动整理",
            AutoExtractionCycleState.WaitingForEligibility => "等待下一轮自动整理",
            _ => "状态未知"
        };
        var elapsed = Math.Max(value.ElapsedMilliseconds,
            value.IsActive ? (long)Math.Max(0, (DateTime.UtcNow - value.StartedUtc).TotalMilliseconds) : 0);
        return new AutoExtractionProgressView(
            value.CycleId, state, value.IsActive, value.StartedUtc, value.UpdatedUtc, value.BatchSize,
            value.CurrentBatch, value.Scanned, value.CandidateCreated, value.MemoryUpdated, value.Omitted,
            value.Failed, value.DurableCompleted, value.PendingAtStart, Math.Max(0, authoritativePending), value.BlockedReason,
            TimeSpan.FromMilliseconds(elapsed), value.LastProgressUtc, interrupted, value.Obsolete,
            ToFailureView(value.FailureDetail));
    }

    private static ManualRunProgressView ToManualView(ManualRunIpcStatus value, AgentIpcHealthSnapshot health, int authoritativePending)
    {
        var elapsed = Math.Max(0, value.ElapsedMilliseconds);
        if (value.IsActive && value.StartedUtc is not null)
            elapsed = Math.Max(elapsed, (long)(DateTime.UtcNow - value.StartedUtc.Value).TotalMilliseconds);
        var interrupted = value.IsActive && !health.AgentIpcReady;
        var state = interrupted ? "连接中断，正在重新连接" : ManualStateZhCn(value.State);
        var currentPending = Math.Max(0, authoritativePending);
        var duringRunAdded = value.IsValidDurableRun
            ? Math.Max(value.DuringRunAdded, currentPending + value.DurableCompleted - value.PendingAtStart)
            : 0;
        return new ManualRunProgressView(
            value.RunId, state, value.IsActive, value.CanStop && health.AgentIpcReady, value.StartedUtc, value.UpdatedUtc,
            value.TargetAtStart, value.PendingAtStart, value.BatchSize, value.CurrentBatch, value.Leased, value.Scanned,
            value.CandidateCreated, value.MemoryUpdated, value.Omitted, value.Failed, value.DurableCompleted,
            currentPending, duringRunAdded, value.BlockedReason, TimeSpan.FromMilliseconds(elapsed),
            health.StateZhCn, value.IsValidDurableRun ? value.LastProgressUtc : null, interrupted,
            ExecutionOwnerZhCn(value.ExecutionOwner), LeaseStateZhCn(value.LeaseState), value.State == ManualRunIpcState.Stalled,
            value.Obsolete, ToFailureView(value.FailureDetail));
    }

    private static ExtractionFailureView? ToFailureView(ExtractionFailureDetail? value) => value is null ? null : new(
        value.Code, value.Category, value.WorkId, value.CanonicalRelativePath, value.ConversationId,
        value.MessageId, value.ExpectedHash, value.ActualHash, value.SourceHash, value.RawRefs);

    private static ExtractionBatchView ToBatchView(ManualRunIpcStatus value) => new(
        value.PendingAtStart, value.TargetAtStart, value.Leased, value.Scanned, value.CandidateCreated,
        value.MemoryUpdated, value.Omitted, value.Failed, 0, value.PendingAfter, value.BlockedReason, value.DurableCompleted);

    private static string ManualStateZhCn(ManualRunIpcState state) => state switch
    {
        ManualRunIpcState.Requested => "已请求，正在准备",
        ManualRunIpcState.WaitingForLease => "正在等待当前整理任务结束",
        ManualRunIpcState.Running => "正在进行",
        ManualRunIpcState.Stalled => "进度停滞，正在恢复",
        ManualRunIpcState.Stopping => "正在停止",
        ManualRunIpcState.Completed => "已完成",
        ManualRunIpcState.Stopped => "已停止",
        ManualRunIpcState.Failed => "失败",
        ManualRunIpcState.Blocked => "受阻",
        _ => "未运行"
    };

    private static ManualRunExecutorOwner RuntimeOwner(ExtractionRuntimeState state) => state switch
    {
        ExtractionRuntimeState.RunningAuto or ExtractionRuntimeState.Pausing => ManualRunExecutorOwner.Auto,
        ExtractionRuntimeState.RunningManual => ManualRunExecutorOwner.Manual,
        _ => ManualRunExecutorOwner.None
    };

    private static string ExecutionOwnerZhCn(ManualRunExecutorOwner owner) => owner switch
    {
        ManualRunExecutorOwner.Auto => "自动整理",
        ManualRunExecutorOwner.Manual => "手动整理",
        _ => "无"
    };

    private static string LeaseStateZhCn(ManualRunLeaseState state) => state switch
    {
        ManualRunLeaseState.Waiting => "等待执行权",
        ManualRunLeaseState.Owned => "已持有",
        ManualRunLeaseState.Released => "已释放",
        _ => "未持有"
    };

    private static UserOperationResult ExistingManualRunResult(ManualRunIpcStatus status) => new(
        true,
        "手动整理已在进行",
        $"已显示现有任务。Run-ID：{status.RunId}；{ManualStateZhCn(status.State)}；不会创建第二轮任务。",
        null,
        ToBatchView(status));
    private static UserOperationResult OperationFromManualStatus(ManualRunIpcStatus status)
    {
        var view = ToBatchView(status);
        var explanation = FormatManualResult(view, status.TargetAtStart, status.DuringRunAdded, status.ElapsedMilliseconds);
        return status.State switch
        {
            ManualRunIpcState.Completed => new(true, status.Scanned == 0 ? "当前没有可整理内容" : "本次整理已完成", explanation, null, view),
            ManualRunIpcState.Stopped => new(true, "已停止整理", explanation + Environment.NewLine + "已在耐久事务边界安全停止。", null, view),
            ManualRunIpcState.Blocked or ManualRunIpcState.Failed => new(false, "本轮整理未完成",
                ChineseExtractionText.Error(status.BlockedReason).DescriptionZhCn + Environment.NewLine + Environment.NewLine + explanation,
                status.BlockedReason ?? "EXTRACTION_INTERNAL_ERROR", view),
            _ => new(false, "手动整理状态异常", explanation, "EXTRACTION_IPC_STATUS_INVALID", view)
        };
    }

    private static string FormatManualResult(ExtractionBatchView result, int target, int duringRunAdded, long elapsedMilliseconds) => string.Join(Environment.NewLine,
        $"本轮目标 {target:N0} 条",
        $"实际检查 {result.Scanned:N0} 条（已检查 {result.Scanned:N0} 条）",
        $"新增候选记忆 {result.CandidateCreated:N0} 条",
        $"更新记忆 {result.MemoryUpdated:N0} 条",
        $"无需记录 {result.Omitted:N0} 条",
        $"失败 {result.Failed:N0} 条",
        $"期间新增 {duringRunAdded:N0} 条",
        $"当前剩余 {result.PendingAfter:N0} 条",
        $"耗时 {TimeSpan.FromMilliseconds(Math.Max(0, elapsedMilliseconds)):hh\\:mm\\:ss}");

    private static string? ManualPreflightBlock(ExtractionResourceSnapshot snapshot)
    {
        if (snapshot.AvailableRamBytes > 0 && snapshot.AvailableRamBytes < 512L * 1024 * 1024 || snapshot.MemoryPressurePercent >= 97)
            return "EXTRACTION_CRITICAL_MEMORY";
        return null;
    }
    public ValueTask<StartupRegistrationView> GetStartupRegistrationAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await GetStartupRegistrationCoreAsync(cancellationToken).ConfigureAwait(false), cancellationToken));

    private ValueTask<StartupRegistrationView> GetStartupRegistrationCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_startup.Query());
    }

    public ValueTask<UserOperationResult> SetStartupRegistrationAsync(bool enabled, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await SetStartupRegistrationCoreAsync(enabled, cancellationToken).ConfigureAwait(false), cancellationToken));

    private ValueTask<UserOperationResult> SetStartupRegistrationCoreAsync(bool enabled, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            _startup.Set(enabled);
            var settings = _settings.Load() with { StartupEnabled = enabled };
            _settings.Save(settings);
            return ValueTask.FromResult(Ok(enabled ? "已启用开机自动启动" : "已关闭开机自动启动",
                enabled ? "AI Memory Agent 将在当前用户登录后静默运行，不会自动打开记忆馆。" : "已移除当前用户的登录启动任务。"));
        }
        catch (ProductGatewayException exception)
        {
            return ValueTask.FromResult(Fail("开机启动设置未更改", exception.Message, exception.Code));
        }
    }

    public ValueTask<ProductHealthReport> GetHealthAsync(bool runDailyChecks = false, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await GetHealthCoreAsync(runDailyChecks, cancellationToken).ConfigureAwait(false), cancellationToken));

    private async Task<ProductHealthReport> GetHealthCoreAsync(bool runDailyChecks, CancellationToken cancellationToken)
    {
        var components = new List<ProductHealthComponent>();
        var maintenance = ReadMaintenance();
        AddSourceHealth(components, runDailyChecks);
        AddDirectoryHealth(components, "raw", "原始归档", _paths.RawRoot, ProductHealthLevel.Orange, "RAW_ARCHIVE_UNAVAILABLE");
        AddCanonicalHealth(components, runDailyChecks);
        var index = await _index.GetIndexStatusAsync(cancellationToken).ConfigureAwait(false);
        components.Add(index.Readable
            ? Component("index", "搜索索引", IndexLagLevel(index.Lag), index.Lag is { TotalMinutes: > 10 } ? "更新稍有延迟" : "正常", index.Lag is { TotalMinutes: > 10 } ? "INDEX_LAGGING" : null,
                $"已索引 {index.IndexedConversations} 段对话、{index.IndexedMessages} 条消息。")
            : Component("index", "搜索索引", ProductHealthLevel.Yellow, "需要重新建立", index.ErrorCode ?? "INDEX_MISSING", "标准对话和长期记忆仍安全，可从文本重新建立索引。"));
        AddQueueHealth(components);
        var extraction = _scheduler.GetExtractionStatus();
        var extractionFailure = extraction.RuntimeState == ExtractionRuntimeState.Error;
        var persistedControl = _control.Load();
        var policyHealth = _policy.Describe(_detector.Observe(extraction.PendingCount), persistedControl.StartConditionSinceUtc);
        var extractionCode = extraction.RuntimeState == ExtractionRuntimeState.BlockedByResource ? persistedControl.ErrorCode
            : extraction.UserMode == ExtractionUserMode.Paused ? "EXTRACTION_PAUSED_BY_USER"
            : policyHealth.Decision.MayRun ? null : policyHealth.Decision.ErrorCode;
        var extractionState = extraction.UserMode == ExtractionUserMode.Paused ? "已暂停整理"
            : extraction.RuntimeState is ExtractionRuntimeState.RunningAuto or ExtractionRuntimeState.RunningManual ? extraction.StateTextZhCn
            : extractionFailure ? extraction.StateTextZhCn
            : policyHealth.Decision.MayRun ? "自动条件已满足" : "等待条件满足";
        components.Add(Component("extraction", "记忆整理", extractionFailure ? ProductHealthLevel.Yellow : ProductHealthLevel.Green,
            extractionState,
            extractionFailure ? extraction.Error?.Code : null,
            extractionFailure ? extraction.Error?.DescriptionZhCn ?? "记忆整理遇到实际故障。" : extraction.UserMode == ExtractionUserMode.Paused || extraction.RuntimeState == ExtractionRuntimeState.BlockedByResource
                ? ChineseExtractionText.WaitingExplanation(extractionCode) : policyHealth.Decision.ChineseReason));
        var startup = _startup.Query();
        var settings = _settings.Load();
        if (_settings.LastWarningZhCn is { } settingsWarning)
            components.Add(Component("settings", "整理设置", ProductHealthLevel.Yellow, "已使用安全默认值", "SETTINGS_INTEGRITY_FAILED", settingsWarning));
        else
            components.Add(Component("settings", "整理设置", ProductHealthLevel.Green, "配置有效", null, $"配置 schema v{settings.SchemaVersion} 已验证，重启后仍会保留。"));
        components.Add(Component("startup", "开机启动",
            settings.StartupEnabled && !startup.Registered ? ProductHealthLevel.Yellow : ProductHealthLevel.Green,
            startup.StatusZhCn, settings.StartupEnabled && !startup.Registered ? startup.ErrorCode ?? "STARTUP_MISSING" : null,
            settings.StartupEnabled ? "当前用户登录后后台 Agent 应保持单实例运行。" : "当前由用户选择不在登录时自动启动。"));
        AddAgentHealth(components);
        AddDiskHealth(components);
        components.Add(Component("coverage", "当前馆藏范围", ProductHealthLevel.Green, "本地 Work / Codex 已收录", null, "普通 ChatGPT 云端对话与 iPhone 对话尚未接入；本状态不代表完整 ChatGPT 历史。"));
        components.Add(Component("sync", "远程同步", ProductHealthLevel.Green, "尚未配置", null, "远程同步不属于 Phase E，当前为纯本地模式。"));
        if (maintenance?.UnresolvedGaps > 0)
            components.Add(Component("gaps", "数据缺口", ProductHealthLevel.Red, maintenance.UnresolvedGaps.ToString(), "RAW_UNRESOLVED_GAP", "采集记录了尚未恢复的数据缺口。"));
        else
            components.Add(Component("gaps", "数据缺口", ProductHealthLevel.Green, "0", null, "未记录不可恢复的数据缺口。"));

        var level = components.Max(item => item.Level);
        var compatibility = components.FirstOrDefault(item => item.Key == "compatibility")?.StatusZhCn ?? "兼容";
        return new ProductHealthReport(level, DateTime.UtcNow, components, extraction.PendingCount,
            maintenance?.UnresolvedGaps ?? 0, index.Lag, compatibility, "尚未配置");
    }

    public async Task<MaintenanceCycleResult> RunMaintenanceCycleAsync(bool includeCollection, bool runExtraction, CancellationToken cancellationToken = default)
    {
        if (!await _maintenanceGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return new MaintenanceCycleResult(false, 0, 0, 0, "MAINTENANCE_ALREADY_RUNNING");
        try
        {
            var rawBytes = 0L;
            var conversations = 0;
            var gaps = 0;
            if (includeCollection)
            {
                var summary = await Task.Run(() => new OpenAiRawCollector(_paths.RawRoot).ReconcileAll(_codexHome), cancellationToken).ConfigureAwait(false);
                rawBytes = summary.RawBytesCommitted;
                gaps = summary.UnresolvedGaps.Count;
                var canonicalConversations = Path.Combine(_paths.CanonicalRoot, "conversations");
                if (summary.RawBytesCommitted > 0 || !Directory.Exists(canonicalConversations))
                {
                    var build = await Task.Run(() => new OpenAiRawCanonicalAdapter(_paths.RawRoot).Build(), cancellationToken).ConfigureAwait(false);
                    conversations = build.Conversations;
                    await Task.Run(() => new CanonicalWriter(_paths.CanonicalRoot).WriteAll(build.Items, build.RawSnapshotId), cancellationToken).ConfigureAwait(false);
                }
            }

            var queued = ReconcileExtractionSource();
            await _index.ReconcileIndexAsync(cancellationToken).ConfigureAwait(false);
            var processed = 0;
            if (runExtraction)
            {
                var settings = _settings.Load();
                var snapshot = _detector.Observe(_queue.OutstandingCount);
                var plan = AdaptiveExtractionPlanner.Select(settings, snapshot);
                var startedUtc = DateTime.UtcNow;
                var autoStatus = new AutoExtractionIpcStatus(
                    AutoExtractionStatusStore.CurrentSchemaVersion,
                    Guid.NewGuid().ToString("N"),
                    AutoExtractionCycleState.Running,
                    startedUtc,
                    startedUtc,
                    Math.Max(1, plan.MaximumItems),
                    0, 0, 0, 0, 0, 0, 0,
                    Math.Max(0, snapshot.PendingCount),
                    Math.Max(0, snapshot.PendingCount),
                    null, 0, null);
                _autoIpc.TryWrite(autoStatus);
                try
                {
                    using var priority = AutoProcessPriorityScope.Enter(plan.UseLowProcessPriority);
                    var progressBatchSize = Math.Clamp(plan.MaximumItems / 5, 1, 5);
                    var result = await _scheduler.RunAutoBatchDetailedAsync(plan.MaximumItems, progressBatchSize, partial =>
                    {
                        autoStatus = AutoStatusFromBatch(autoStatus, AutoExtractionCycleState.Running, partial);
                        _autoIpc.TryWrite(autoStatus);
                    }, cancellationToken).ConfigureAwait(false);
                    processed = result.DurableCompleted;
                    autoStatus = AutoStatusFromBatch(autoStatus, AutoTerminalState(result), result);
                    _autoIpc.TryWrite(autoStatus);
                    if (processed > 0) await _index.ReconcileIndexAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    var now = DateTime.UtcNow;
                    _autoIpc.TryWrite(autoStatus with
                    {
                        State = AutoExtractionCycleState.Failed,
                        UpdatedUtc = now,
                        BlockedReason = CodeOf(exception, "AUTO_EXTRACTION_FAILED"),
                        ElapsedMilliseconds = Math.Max(0, (long)(now - startedUtc).TotalMilliseconds)
                    });
                    throw;
                }
            }

            WriteMaintenance(new MaintenanceSnapshot(DateTime.UtcNow, gaps, rawBytes, conversations));
            return new MaintenanceCycleResult(true, queued, processed, gaps, null);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            WriteMaintenance(new MaintenanceSnapshot(DateTime.UtcNow, ReadMaintenance()?.UnresolvedGaps ?? 0, 0, 0, CodeOf(exception, "MAINTENANCE_FAILED")));
            return new MaintenanceCycleResult(false, 0, 0, 0, CodeOf(exception, "MAINTENANCE_FAILED"));
        }
        finally { _maintenanceGate.Release(); }
    }

    public void WriteAgentHeartbeat()
    {
        Directory.CreateDirectory(_paths.ControlRoot);
        var path = Path.Combine(_paths.ControlRoot, "agent-heartbeat-v1.json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new { schemaVersion = 1, processId = Environment.ProcessId, utc = DateTime.UtcNow }) + Environment.NewLine);
        File.Move(temporary, path, true);
    }

    private sealed class AutoProcessPriorityScope : IDisposable
    {
        private readonly Process? _process;
        private readonly ProcessPriorityClass? _original;

        private AutoProcessPriorityScope(Process? process, ProcessPriorityClass? original)
        {
            _process = process;
            _original = original;
        }

        public static AutoProcessPriorityScope Enter(bool lowerPriority)
        {
            if (!lowerPriority) return new(null, null);
            try
            {
                var process = Process.GetCurrentProcess();
                var original = process.PriorityClass;
                process.PriorityClass = ProcessPriorityClass.BelowNormal;
                return new(process, original);
            }
            catch
            {
                return new(null, null);
            }
        }

        public void Dispose()
        {
            if (_process is null || _original is null) return;
            try { _process.PriorityClass = _original.Value; }
            catch { }
            finally { _process.Dispose(); }
        }
    }
    private void AddSourceHealth(List<ProductHealthComponent> components, bool deep)
    {
        try
        {
            if (deep)
            {
                var report = new DoctorService().Run(_codexHome, false);
                var ratio = report.Probe.CompleteLines == 0 ? 0 : (double)report.Probe.EventKinds.GetValueOrDefault("unknown") / report.Probe.CompleteLines;
                var level = report.Health switch { "RED" => ProductHealthLevel.Red, "ORANGE" => ProductHealthLevel.Orange, "YELLOW" => ProductHealthLevel.Yellow, _ => ProductHealthLevel.Green };
                components.Add(Component("compatibility", "来源兼容性", level, level == ProductHealthLevel.Green ? "兼容" : "需要注意",
                    level == ProductHealthLevel.Green ? null : "SOURCE_COMPATIBILITY_WARNING", $"适配器 {report.Runtime.AdapterVersion}；未知事件比例 {ratio:P2}。"));
            }
            else
            {
                var home = new CodexHomeDiscovery().Discover(_codexHome);
                components.Add(Directory.Exists(home.ResolvedPath)
                    ? Component("compatibility", "来源兼容性", ProductHealthLevel.Green, "兼容", null, "本地来源可访问；每日自检会核对版本和格式指纹。")
                    : Component("compatibility", "来源兼容性", ProductHealthLevel.Orange, "来源不可用", "SOURCE_HOME_MISSING", "后台仍会保留已有原始归档。"));
            }
        }
        catch
        {
            components.Add(Component("compatibility", "来源兼容性", ProductHealthLevel.Orange, "来源不可用", "SOURCE_DISCOVERY_FAILED", "无法读取本地来源；已有归档不会被删除。"));
        }
    }

    private void AddCanonicalHealth(List<ProductHealthComponent> components, bool fullAudit)
    {
        try
        {
            var root = Path.Combine(_paths.CanonicalRoot, "conversations");
            var directories = Directory.Exists(root) ? Directory.EnumerateDirectories(root, "conv_*").Order(StringComparer.Ordinal).ToArray() : [];
            var sample = directories.FirstOrDefault();
            var affected = fullAudit ? directories.Count(directory => !new CanonicalIntegrityVerifier().VerifyConversation(directory).Passed) : 0;
            if (fullAudit && affected > 0)
                components.Add(Component("canonical", "标准对话", ProductHealthLevel.Red, $"{affected} 个对象完整性失败", "CANONICAL_INTEGRITY_FAILED", "受影响内容不会被自动覆盖；请从固定 Raw 快照安全重建。"));
            else if (fullAudit && directories.Length > 0)
                components.Add(Component("canonical", "标准对话", ProductHealthLevel.Green, "全量完整性校验通过", null, $"{directories.Length:N0} 个 Canonical 对象全部通过；未修改任何证据。"));
            else if (!CanWriteDirectory(_paths.CanonicalRoot))
                components.Add(Component("canonical", "标准对话", ProductHealthLevel.Orange, "无法写入", "CANONICAL_NOT_WRITABLE", "后台无法提交新的标准对话，请检查磁盘或权限。"));
            else if (sample is null)
                components.Add(Component("canonical", "标准对话", ProductHealthLevel.Yellow, "尚无内容", "CANONICAL_EMPTY", "等待后台将原始归档转换为可读标准文本。"));
            else if (new CanonicalIntegrityVerifier().VerifyConversation(sample).Passed)
                components.Add(Component("canonical", "标准对话", ProductHealthLevel.Green, "正常", null, "完整性抽样与写入探针通过。"));
            else
                components.Add(Component("canonical", "标准对话", ProductHealthLevel.Red, "完整性失败", "CANONICAL_INTEGRITY_FAILED", "受影响内容不会被自动覆盖。"));
        }
        catch
        {
            components.Add(Component("canonical", "标准对话", ProductHealthLevel.Red, "无法读取", "CANONICAL_READ_FAILED", "标准文本读取失败，需要检查磁盘。"));
        }
    }

    private void AddQueueHealth(List<ProductHealthComponent> components)
    {
        try
        {
            var count = _queue.OutstandingCount;
            components.Add(Component("pending", "待整理内容", ProductHealthLevel.Green, count.ToString("N0"), null, "队列按磁盘条目保存，不会一次性载入全部积压。"));
        }
        catch
        {
            components.Add(Component("pending", "待整理内容", ProductHealthLevel.Red, "无法读取", "EXTRACTION_QUEUE_INTEGRITY_FAILED", "待整理队列完整性检查失败。"));
        }
    }

    private void AddAgentHealth(List<ProductHealthComponent> components)
    {
        var health = InspectAgentHealth();
        var abnormalTermination = health.ErrorCode is
            "AGENT_EXECUTABLE_MISSING_OR_QUARANTINED" or
            "AGENT_PROCESS_TERMINATED_UNEXPECTEDLY" or
            "AGENT_RESTART_LIMIT_REACHED" or
            "AGENT_RESTART_STATE_INVALID";
        var degradedLevel = abnormalTermination ? ProductHealthLevel.Orange : ProductHealthLevel.Yellow;
        var guidance = health.ErrorCode == "AGENT_EXECUTABLE_MISSING_OR_QUARANTINED"
            ? "后台 Agent 可能被安全软件阻止或隔离，请检查安全软件事件记录；程序不会反复自动重启。"
            : "RunNow 只有在 readiness 新鲜、端点归属正确、协议兼容且心跳新鲜时才可用。";
        components.Add(Component("agent", "后台 Agent",
            health.AgentIpcReady ? ProductHealthLevel.Green : degradedLevel,
            health.AgentIpcReady ? "IPC 已就绪" : health.StateZhCn,
            health.AgentIpcReady ? null : health.ErrorCode,
            $"进程：{YesNo(health.AgentProcessAlive)}；心跳：{YesNo(health.AgentHeartbeatFresh)}；协议：{YesNo(health.AgentProtocolCompatible)}；IPC：{YesNo(health.AgentIpcReady)}。"));
        components.Add(Component("agent-process", "Agent 进程",
            health.AgentProcessAlive ? ProductHealthLevel.Green : degradedLevel,
            health.AgentProcessAlive ? "正在运行" : abnormalTermination ? "异常终止" : "未运行",
            health.AgentProcessAlive ? null : health.ErrorCode ?? "AGENT_PROCESS_NOT_RUNNING",
            health.AgentProcessId is int pid ? $"检测到受管 Agent PID {pid}。" : guidance));
        components.Add(Component("agent-heartbeat", "Agent 心跳",
            health.AgentHeartbeatFresh ? ProductHealthLevel.Green : ProductHealthLevel.Yellow,
            health.AgentHeartbeatFresh ? "新鲜" : "过期或缺失",
            health.AgentHeartbeatFresh ? null : "AGENT_HEARTBEAT_STALE",
            "心跳与 IPC readiness 分别检查；只有进程存在不代表 Agent 可接收命令。"));
        components.Add(Component("agent-protocol", "Agent IPC 协议",
            health.AgentProtocolCompatible ? ProductHealthLevel.Green : ProductHealthLevel.Yellow,
            health.AgentProtocolCompatible ? $"兼容 v{ManualRunIpcStore.CurrentProtocolVersion}" : "不兼容或未握手",
            health.AgentProtocolCompatible ? null : "AGENT_IPC_PROTOCOL_MISMATCH",
            $"GUI 需要协议 v{ManualRunIpcStore.CurrentProtocolVersion}；Agent 报告 {(health.AgentProtocolVersion?.ToString() ?? "—")}。"));
        components.Add(Component("agent-ipc", "Agent IPC",
            health.AgentIpcReady ? ProductHealthLevel.Green : degradedLevel,
            health.StateZhCn,
            health.AgentIpcReady ? null : health.ErrorCode ?? "AGENT_IPC_NOT_READY",
            guidance));
    }

    private static string YesNo(bool value) => value ? "正常" : "未就绪";
    private void AddDiskHealth(List<ProductHealthComponent> components)
    {
        try
        {
            var root = Path.GetPathRoot(_paths.DataRoot)!;
            var free = new DriveInfo(root).AvailableFreeSpace;
            components.Add(free >= 1024L * 1024 * 1024
                ? Component("disk", "磁盘空间", ProductHealthLevel.Green, "正常", null, $"可用空间 {free / 1024 / 1024 / 1024:N1} GB。")
                : Component("disk", "磁盘空间", ProductHealthLevel.Orange, "空间不足", "DISK_SPACE_LOW", "可用空间低于 1 GB，采集可能无法继续。"));
        }
        catch { components.Add(Component("disk", "磁盘空间", ProductHealthLevel.Yellow, "无法确认", "DISK_STATUS_UNKNOWN", "无法读取数据盘可用空间。")); }
    }

    private static void AddDirectoryHealth(List<ProductHealthComponent> components, string key, string name, string path, ProductHealthLevel missingLevel, string code)
    {
        if (!Directory.Exists(path))
            components.Add(Component(key, name, missingLevel, "尚不可用", code, "后台会在下一次维护时再次尝试。"));
        else if (!CanWriteDirectory(path))
            components.Add(Component(key, name, ProductHealthLevel.Orange, "无法写入", code, "目录可读但无法写入，请检查磁盘或权限。"));
        else
            components.Add(Component(key, name, ProductHealthLevel.Green, "正常", null, "本地目录可访问，瞬时写入探针通过。"));
    }

    private static bool CanWriteDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, ".aimemory-health-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose | FileOptions.WriteThrough))
            {
                stream.WriteByte(0);
                stream.Flush(true);
            }
            return !File.Exists(probe);
        }
        catch { return false; }
    }

    private int ReconcileExtractionSource()
    {
        var added = _source.Reconcile();
        var state = _control.Load();
        if (state.RuntimeState == ExtractionRuntimeState.Error
            && state.ErrorCode == "EXTRACTION_CANONICAL_INTEGRITY_FAILED")
        {
            _control.Save(state with { RuntimeState = ExtractionRuntimeState.Idle, ActiveWorkId = null, ErrorCode = null });
        }
        return added;
    }
    private void QueueIndexRefresh()
    {
        _ = Task.Run(async () =>
        {
            try { await _index.ReconcileIndexAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { }
        });
    }
    private bool IsDiskCriticallyLow()
    {
        try { return new DriveInfo(Path.GetPathRoot(_paths.DataRoot)!).AvailableFreeSpace < 256L * 1024 * 1024; }
        catch { return false; }
    }

    private static AutoExtractionIpcStatus AutoStatusFromBatch(
        AutoExtractionIpcStatus baseline,
        AutoExtractionCycleState state,
        ExtractionBatchResult batch)
    {
        var now = DateTime.UtcNow;
        return baseline with
        {
            State = state,
            UpdatedUtc = now,
            CurrentBatch = batch.Scanned > 0 ? 1 : 0,
            Scanned = Math.Max(baseline.Scanned, batch.Scanned),
            CandidateCreated = Math.Max(baseline.CandidateCreated, batch.CandidateCreated),
            MemoryUpdated = Math.Max(baseline.MemoryUpdated, batch.MemoryUpdated),
            Omitted = Math.Max(baseline.Omitted, batch.Omitted),
            Failed = Math.Max(baseline.Failed, batch.Failed),
            DurableCompleted = Math.Max(baseline.DurableCompleted, batch.DurableCompleted),
            PendingAfter = Math.Max(0, batch.PendingAfter),
            BlockedReason = batch.BlockedReason,
            ElapsedMilliseconds = Math.Max(0, (long)(now - baseline.StartedUtc).TotalMilliseconds),
            LastProgressUtc = batch.DurableCompleted > baseline.DurableCompleted ? now : baseline.LastProgressUtc
        };
    }

    private static AutoExtractionCycleState AutoTerminalState(ExtractionBatchResult result) =>
        result.Failed > 0 || result.BlockedReason is "EXTRACTION_QUEUE_NO_PROGRESS" or "EXTRACTION_INTERNAL_ERROR"
            ? AutoExtractionCycleState.Failed
            : result.BlockedReason is null ? AutoExtractionCycleState.Completed : AutoExtractionCycleState.Paused;

    private static ExtractionBatchView ToView(ExtractionBatchResult value) => new(
        value.PendingBefore, value.Eligible, value.Leased, value.Scanned, value.CandidateCreated,
        value.MemoryUpdated, value.Omitted, value.Failed, 0, value.PendingAfter, value.BlockedReason, value.Completed);
    private static ProductHealthLevel IndexLagLevel(TimeSpan? lag) => lag is { TotalHours: > 1 } ? ProductHealthLevel.Orange : lag is { TotalMinutes: > 10 } ? ProductHealthLevel.Yellow : ProductHealthLevel.Green;
    private static ProductHealthComponent Component(string key, string name, ProductHealthLevel level, string status, string? code, string explanation) => new(key, name, level, status, code, explanation);
    private static UserOperationResult Ok(string title, string explanation) => new(true, title, explanation, null);
    private static UserOperationResult Fail(string title, string explanation, string code) => new(false, title, explanation, code);
    private static string CodeOf(Exception exception, string fallback) => exception switch { ProductGatewayException value => value.Code, SearchIndexException value => value.Code, ExtractionSourceException value => value.Code, _ => fallback };

    private string MaintenancePath => Path.Combine(_paths.ControlRoot, "maintenance-status-v1.json");
    private MaintenanceSnapshot? ReadMaintenance()
    {
        try { return File.Exists(MaintenancePath) ? JsonSerializer.Deserialize<MaintenanceSnapshot>(File.ReadAllText(MaintenancePath)) : null; }
        catch { return null; }
    }
    private void WriteMaintenance(MaintenanceSnapshot value)
    {
        Directory.CreateDirectory(_paths.ControlRoot);
        var temp = MaintenancePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value) + Environment.NewLine);
        File.Move(temp, MaintenancePath, true);
    }
    private sealed record MaintenanceSnapshot(DateTime CheckedUtc, int UnresolvedGaps, long RawBytesCommitted, int CanonicalConversations, string? ErrorCode = null);
}

public sealed record MaintenanceCycleResult(bool Succeeded, int Queued, int Processed, int UnresolvedGaps, string? ErrorCode);
