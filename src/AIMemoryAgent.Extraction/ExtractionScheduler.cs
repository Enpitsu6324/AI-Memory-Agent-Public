using AIMemoryAgent.MemoryCore;

namespace AIMemoryAgent.Extraction;

public sealed class ExtractionScheduler : IExtractionScheduler
{
    private readonly object _gate = new();
    private readonly IPendingExtractionQueue _queue;
    private readonly IExtractionControlStore _control;
    private readonly ICanonicalExtractionSource _source;
    private readonly IMemoryCandidateExtractor _extractor;
    private readonly MemoryEngine _engine;
    private readonly IWorkloadDetector _detector;
    private readonly IResourcePolicy _policy;
    private CancellationTokenSource? _activeCancellation;

    public ExtractionScheduler(IPendingExtractionQueue queue, IExtractionControlStore control,
        ICanonicalExtractionSource source, IMemoryCandidateExtractor extractor, MemoryEngine engine,
        IWorkloadDetector detector, IResourcePolicy policy, bool resetStabilityOnStartup = false)
    {
        _queue=queue; _control=control; _source=source; _extractor=extractor; _engine=engine; _detector=detector; _policy=policy;
        // FilePendingExtractionQueue only recovers abandoned leases after it acquires the cross-process run lock.
        // Reopening the GUI must never move an Agent-owned live lease back to pending.
        if (resetStabilityOnStartup)
            _control.Update(state => IsRunning(state.RuntimeState) || state.StartConditionSinceUtc is not null
                ? state with { RuntimeState=ExtractionRuntimeState.Idle, ActiveWorkId=null, ErrorCode=null, StartConditionSinceUtc=null } : state);
    }

    public void SetAutoMode() => ResumeAuto();

    public bool RequestManualPriority()
    {
        lock (_gate)
        {
            var yielding = false;
            _control.Update(current =>
            {
                yielding = current.RuntimeState is ExtractionRuntimeState.RunningAuto or ExtractionRuntimeState.Pausing;
                return current.RuntimeState == ExtractionRuntimeState.RunningAuto
                    ? current with { RuntimeState = ExtractionRuntimeState.Pausing, ErrorCode = null }
                    : current;
            });
            if (yielding) _activeCancellation?.Cancel();
            return yielding;
        }
    }

    public ExtractionRuntimeState CurrentRuntimeState => _control.Load().RuntimeState;

    public void PauseExtraction()
    {
        lock(_gate)
        {
            var stoppingAuto=false;
            _control.Update(current =>
            {
                stoppingAuto=current.RuntimeState==ExtractionRuntimeState.RunningAuto;
                var runtime=current.RuntimeState==ExtractionRuntimeState.RunningManual
                    ? ExtractionRuntimeState.RunningManual
                    : stoppingAuto ? ExtractionRuntimeState.Pausing : ExtractionRuntimeState.Idle;
                return current with { UserMode=ExtractionUserMode.Paused, RuntimeState=runtime, ErrorCode=null };
            });
            if(stoppingAuto) _activeCancellation?.Cancel();
        }
    }

    public void ResumeAuto()
    {
        lock(_gate)
        {
            _control.Update(current =>
            {
                if(current.RuntimeState is ExtractionRuntimeState.RunningAuto or ExtractionRuntimeState.Pausing)
                    throw new ExtractionOperationException("EXTRACTION_ALREADY_RUNNING","Cannot change automatic mode while automatic extraction is changing state.");
                var runtime=current.RuntimeState==ExtractionRuntimeState.RunningManual ? ExtractionRuntimeState.RunningManual : ExtractionRuntimeState.Idle;
                return current with { UserMode=ExtractionUserMode.Auto, RuntimeState=runtime, ErrorCode=null };
            });
        }
    }

    public async Task<int> RunExtractionNowAsync(int maximumItems, CancellationToken cancellationToken=default) =>
        (await RunExtractionNowDetailedAsync(maximumItems,cancellationToken).ConfigureAwait(false)).DurableCompleted;

    public async Task<int> RunAutoBatchAsync(int maximumItems, CancellationToken cancellationToken=default) =>
        (await RunAutoBatchDetailedAsync(maximumItems,cancellationToken).ConfigureAwait(false)).DurableCompleted;

    public Task<ExtractionBatchResult> RunExtractionNowDetailedAsync(int maximumItems, CancellationToken cancellationToken=default) =>
        RunExtractionNowDetailedAsync(maximumItems, maximumItems, null, cancellationToken);

    public Task<ExtractionBatchResult> RunExtractionNowDetailedAsync(int maximumItems, int progressBatchSize,
        Action<ExtractionBatchResult>? progress, CancellationToken cancellationToken=default,
        Action? executionStarted = null)
    {
        var snapshot=_detector.Observe(_queue.OutstandingCount);
        var hardBlock=ManualHardBlock(snapshot);
        if(hardBlock is not null)
        {
            var pending=_queue.OutstandingCount;
            _control.Update(current => current with { RuntimeState=ExtractionRuntimeState.Error, ActiveWorkId=null, ErrorCode=hardBlock });
            return Task.FromResult(new ExtractionBatchResult(pending,Math.Min(pending,Math.Max(0,maximumItems)),0,0,0,0,0,0,0,pending,hardBlock));
        }
        return RunBatchAsync(maximumItems,true,cancellationToken,Math.Max(1,progressBatchSize),progress,executionStarted);
    }

    public Task<ExtractionBatchResult> RunAutoBatchDetailedAsync(int maximumItems, CancellationToken cancellationToken=default) =>
        RunAutoBatchDetailedAsync(maximumItems, 0, null, cancellationToken);

    public async Task<ExtractionBatchResult> RunAutoBatchDetailedAsync(int maximumItems, int progressBatchSize,
        Action<ExtractionBatchResult>? progress, CancellationToken cancellationToken=default)
    {
        var state=_control.Load();
        var pending=_queue.OutstandingCount;
        if(state.RuntimeState==ExtractionRuntimeState.Error)
            return new ExtractionBatchResult(pending,0,0,0,0,0,0,0,0,pending,state.ErrorCode ?? "EXTRACTION_INTERNAL_ERROR");
        if(state.UserMode==ExtractionUserMode.Paused)
            return new ExtractionBatchResult(pending,0,0,0,0,0,0,0,0,pending,"EXTRACTION_PAUSED_BY_USER");
        var decision=_policy.Evaluate(_detector.Observe(pending));
        if(!decision.MayRun)
        {
            _control.Update(current => current.RuntimeState == ExtractionRuntimeState.Error ? current : current with { RuntimeState=ExtractionRuntimeState.BlockedByResource, ActiveWorkId=null, ErrorCode=decision.ErrorCode ?? "EXTRACTION_RESOURCE_BUSY", StartConditionSinceUtc=decision.StartConditionSinceUtc });
            return new ExtractionBatchResult(pending,Math.Min(pending,Math.Max(0,maximumItems)),0,0,0,0,0,0,0,pending,decision.ErrorCode);
        }
        return await RunBatchAsync(maximumItems,false,cancellationToken,Math.Max(0,progressBatchSize),progress).ConfigureAwait(false);
    }

    public ExtractionStatusView GetExtractionStatus() => ChineseExtractionText.Status(_control.Load(),_queue.OutstandingCount);

    private async Task<ExtractionBatchResult> RunBatchAsync(int maximumItems,bool manual,CancellationToken cancellationToken,int progressBatchSize=0,Action<ExtractionBatchResult>? progress=null,Action? executionStarted=null)
    {
        if(maximumItems<=0) throw new ArgumentOutOfRangeException(nameof(maximumItems),"Maximum items must be positive.");
        using var runLease=_queue.TryAcquireRunLease() ?? throw new ExtractionOperationException("EXTRACTION_ALREADY_RUNNING","An extraction batch is already running in another process.");
        var pendingBefore=_queue.OutstandingCount;
        var eligible=Math.Min(pendingBefore,maximumItems);
        CancellationTokenSource active;
        lock(_gate)
        {
            _control.Update(current =>
            {
                if(IsRunning(current.RuntimeState)) throw new ExtractionOperationException("EXTRACTION_ALREADY_RUNNING","An extraction batch is already running.");
                return current with { RuntimeState=manual ? ExtractionRuntimeState.RunningManual : ExtractionRuntimeState.RunningAuto, ActiveWorkId=null, ErrorCode=null };
            });
            active=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeCancellation=active;
        }
        executionStarted?.Invoke();

        await Task.Yield();
        var leased=0; var scanned=0; var candidateCreated=0; var memoryUpdated=0; var omitted=0; var failed=0; var completed=0; var obsolete=0;
        string? blockedReason=null;
        ExtractionFailureDetail? failureDetail=null;
        var known=_engine.List().Select(item=>item.MemoryId).ToHashSet(StringComparer.Ordinal);
        try
        {
            while(completed + obsolete < maximumItems)
            {
                if(active.IsCancellationRequested){blockedReason="EXTRACTION_CANCELLED";break;}
                if(!manual && scanned>0)
                {
                    var runningDecision=_policy.EvaluateWhileRunning(_detector.Observe(_queue.OutstandingCount));
                    if(!runningDecision.MayRun){blockedReason=runningDecision.ErrorCode ?? "EXTRACTION_RESOURCE_BUSY";break;}
                }
                var work=_queue.TryLease();
                if(work is null) break;
                leased++;
                _control.Update(current => current with { ActiveWorkId=work.WorkId });
                try
                {
                    var input=_source.Read(work);
                    var candidates=_extractor.Extract(input);
                    scanned++;
                    candidateCreated+=candidates.Count;
                    active.Token.ThrowIfCancellationRequested();
                    if(candidates.Count==0) omitted++;
                    else
                    {
                        var documents=_engine.RegisterCandidates(candidates);
                        foreach(var document in documents) if(known.Add(document.MemoryId)) memoryUpdated++;
                    }
                    _queue.Complete(work.WorkId); completed++;
                    if(progress is not null && progressBatchSize>0 && (completed+obsolete)%progressBatchSize==0)
                        progress(new ExtractionBatchResult(pendingBefore,eligible,leased,scanned,candidateCreated,memoryUpdated,omitted,failed,completed,_queue.OutstandingCount,null,obsolete,failureDetail));
                }
                catch(OperationCanceledException)
                {
                    _queue.Release(work.WorkId); blockedReason="EXTRACTION_CANCELLED"; break;
                }
                catch(ExtractionSourceException exception) when(exception.Code=="EXTRACTION_CANONICAL_STALE_REVISION")
                {
                    _queue.MarkObsolete(work.WorkId);
                    obsolete++;
                    failureDetail=exception.FailureDetail;
                    try { _source.Reconcile(); }
                    catch(ExtractionSourceException refreshFailure)
                    {
                        failed++;
                        blockedReason=refreshFailure.Code;
                        failureDetail=refreshFailure.FailureDetail ?? failureDetail;
                        break;
                    }
                    if(progress is not null && progressBatchSize>0 && (completed+obsolete)%progressBatchSize==0)
                        progress(new ExtractionBatchResult(pendingBefore,eligible,leased,scanned,candidateCreated,memoryUpdated,omitted,failed,completed,_queue.OutstandingCount,null,obsolete,failureDetail));
                }
                catch(ExtractionSourceException exception)
                {
                    _queue.Release(work.WorkId); failed++; blockedReason=exception.Code; failureDetail=exception.FailureDetail; break;
                }
                catch(Exception) when(!cancellationToken.IsCancellationRequested)
                {
                    _queue.Release(work.WorkId); failed++; blockedReason="EXTRACTION_INTERNAL_ERROR"; break;
                }
                await Task.Yield();
            }
            if(pendingBefore>0 && leased==0 && blockedReason is null) blockedReason="EXTRACTION_QUEUE_NO_PROGRESS";
        }
        finally
        {
            lock(_gate)
            {
                var actualFailure=failed>0 || blockedReason=="EXTRACTION_QUEUE_NO_PROGRESS";
                var softAutoBlock=!manual && IsSoftAutoBlock(blockedReason);
                _control.Update(current => current with { RuntimeState=actualFailure ? ExtractionRuntimeState.Error : softAutoBlock ? ExtractionRuntimeState.BlockedByResource : ExtractionRuntimeState.Idle, ActiveWorkId=null, ErrorCode=actualFailure || softAutoBlock ? blockedReason : null });
                _activeCancellation?.Dispose(); _activeCancellation=null;
            }
        }
        return new ExtractionBatchResult(pendingBefore,eligible,leased,scanned,candidateCreated,memoryUpdated,omitted,failed,completed,_queue.OutstandingCount,blockedReason,obsolete,failureDetail);
    }

    private static string? ManualHardBlock(ExtractionResourceSnapshot snapshot)
    {
        if(snapshot.AvailableRamBytes>0 && snapshot.AvailableRamBytes<512L*1024*1024 || snapshot.MemoryPressurePercent>=97) return "EXTRACTION_CRITICAL_MEMORY";
        return null;
    }

    private static bool IsSoftAutoBlock(string? code) => code is "EXTRACTION_USER_ACTIVE" or "EXTRACTION_CPU_BUSY" or "EXTRACTION_MEMORY_BUSY" or "EXTRACTION_HEAVY_PROCESS" or "EXTRACTION_START_STABILIZING" or "EXTRACTION_MANUAL_ONLY" or "EXTRACTION_RESOURCE_BUSY" or "EXTRACTION_IDLE_SOURCE_UNAVAILABLE";

    private static bool IsRunning(ExtractionRuntimeState state) => state is ExtractionRuntimeState.RunningAuto or ExtractionRuntimeState.RunningManual or ExtractionRuntimeState.Pausing;
}

public sealed class NeutralWorkloadDetector : IWorkloadDetector
{
    public ExtractionResourceSnapshot Observe(int pendingCount) => new(0,long.MaxValue,false,0,long.MaxValue,false,false,pendingCount,new HashSet<string>(StringComparer.Ordinal));
}

public sealed class ExtractionOperationException(string code,string message) : InvalidOperationException(message)
{
    public string Code { get; }=code;
}
