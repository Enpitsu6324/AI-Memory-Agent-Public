using System.Diagnostics;
using AIMemoryAgent.Access;

namespace AIMemoryAgent.Presentation;

public sealed record StatusPresentationState(
    ProductHealthReport? Health,
    ExtractionControlView? Extraction,
    bool IsFullRefreshRunning,
    bool IsManualRequestRunning,
    UserOperationResult? LastOperation,
    string? ErrorZhCn,
    string? ErrorCode,
    ManualProgressPresentation? ManualProgress = null,
    AutoProgressPresentation? AutoProgress = null,
    SearchIndexStatus? IndexStatus = null,
    bool IsIndexRebuildRunning = false,
    UserOperationResult? IndexOperation = null,
    ModelEstimatePresentation? ModelEstimate = null,
    IReadOnlyList<LibraryOperationProgress>? Operations = null,
    ModelExtractionStatus? ModelStatus = null,
    bool ModelStatusReadFailed = false)
{
    public string ActiveOperationNames => string.Join("、", (Operations ?? []).Where(operation => operation.IsRunning)
        .Select(operation => operation.NameZhCn).Concat(ModelEstimate?.IsRunning == true ? ["只读测算"] : []));
}

public sealed record ModelEstimatePresentation(bool IsRunning, bool IsCancelling = false,
    ModelEstimateProgress? Progress = null, ModelExtractionEstimate? Result = null, TimeSpan Elapsed = default,
    bool Cancelled = false, string? FailureZhCn = null, bool ForSettings = false);

public sealed class StatusController : IDisposable
{
    private const string LightRefreshError = "无法读取实时整理状态。";
    private readonly IAIMemoryLibraryGateway _gateway;
    private readonly SemaphoreSlim _lightRefresh = new(1, 1);
    private readonly SemaphoreSlim _fullRefresh = new(1, 1);
    private readonly SemaphoreSlim _modelStatusRefresh = new(1, 1);
    private readonly SemaphoreSlim _controlOperation = new(1, 1);
    private readonly object _stateGate = new();
    private CancellationTokenSource? _manualRun;
    private CancellationTokenSource? _indexRebuild;
    private CancellationTokenSource? _modelEstimate;
    private readonly ManualProgressTracker _manualProgress = new();
    private readonly AutoProgressTracker _autoProgress = new();
    private readonly Func<DateTime> _utcNow;
    private int _disposed;

    public StatusController(IAIMemoryLibraryGateway gateway, Func<DateTime>? utcNow = null)
    {
        _gateway = gateway;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        State = new StatusPresentationState(null, null, false, false, null, null, null);
    }

    public StatusPresentationState State { get; private set; }
    public event Action<StatusPresentationState>? Changed;

    public void RefreshOperationProgress()
    {
        var operations = _gateway.GetOperationProgress();
        Update(state => (state.Operations ?? []).SequenceEqual(operations) ? null : state with { Operations = operations });
    }

    public void CancelOperation(string key)
    {
        if (key == LibraryOperationProgress.IndexRebuild) CancelIndexRebuild();
        _gateway.CancelOperation(key);
        RefreshOperationProgress();
    }

    public async Task RefreshLightAsync(CancellationToken cancellationToken = default)
    {
        if (CannotStart(cancellationToken)) return;
        if (!await _lightRefresh.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var extraction = await _gateway.GetExtractionControlAsync(cancellationToken).ConfigureAwait(false);
            Update(state =>
            {
                var clearError = state.ErrorZhCn == LightRefreshError;
                var next = WithExtraction(clearError ? state with { ErrorZhCn = null, ErrorCode = null } : state, extraction);
                return !ExtractionEquivalent(state.Extraction, extraction) ||
                    !Equals(state.ManualProgress, next.ManualProgress) ||
                    !Equals(state.AutoProgress, next.AutoProgress) ||
                    clearError ? next : null;
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { PublishError(LightRefreshError, exception, "CONTROL_REFRESH_FAILED"); }
        finally { _lightRefresh.Release(); }
    }

    public Task RefreshFullAsync(bool diagnostics, CancellationToken cancellationToken = default) =>
        Task.WhenAll(RefreshModelStatusAsync(cancellationToken), RefreshHealthAsync(diagnostics, cancellationToken));

    public async Task RefreshModelStatusAsync(CancellationToken cancellationToken = default)
    {
        if (CannotStart(cancellationToken)) return;
        try
        {
            await _modelStatusRefresh.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        try
        {
            if (CannotStart(cancellationToken)) return;
            var status = await _gateway.GetModelExtractionStatusAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Update(state => state with { ModelStatus = status, ModelStatusReadFailed = false });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception)
        {
            Update(state => state with { ModelStatus = null, ModelStatusReadFailed = true });
        }
        finally { _modelStatusRefresh.Release(); }
    }

    private async Task RefreshHealthAsync(bool diagnostics, CancellationToken cancellationToken)
    {
        if (CannotStart(cancellationToken) || State.IsIndexRebuildRunning) return;
        var entered = false;
        try
        {
            await _fullRefresh.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            if (CannotStart(cancellationToken)) return;
            Update(state => state with { IsFullRefreshRunning = true });
            var health = await _gateway.GetHealthAsync(diagnostics, cancellationToken).ConfigureAwait(false);
            var extraction = await _gateway.GetExtractionControlAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed) != 0) return;
            var index = await _gateway.GetIndexStatusAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Update(state => WithExtraction(state with
            {
                Health = health, IndexStatus = index, IsFullRefreshRunning = false, ErrorZhCn = null, ErrorCode = null
            }, extraction));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { if (entered) Update(state => state with { IsFullRefreshRunning = false }); }
        catch (Exception exception)
        { PublishError("完整状态检查失败。", exception, "HEALTH_REFRESH_FAILED", false); }
        finally { if (entered) _fullRefresh.Release(); }
    }

    public async Task<bool> RebuildIndexAsync(CancellationToken cancellationToken = default)
    {
        if (CannotStart(cancellationToken)) return false;
        // Share the full-refresh gate so an older status read cannot overwrite a rebuild result.
        if (!await _fullRefresh.WaitAsync(0).ConfigureAwait(false)) return false;
        CancellationTokenSource? operation = null;
        try
        {
            lock (_stateGate)
            {
                if (CannotStart(cancellationToken)) return false;
                operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _indexRebuild = operation;
                Update(state => state with { IsIndexRebuildRunning = true, IndexOperation = null });
            }
            var token = operation.Token;
            var result = await Task.Run(async () =>
                await _gateway.RebuildIndexAsync(token).ConfigureAwait(false), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (CannotStart(token)) return false;
            var ready = result.Status.Exists && result.Status.Readable && !result.Status.NeedsRebuild;
            Update(state => state with
            {
                IndexStatus = result.Status,
                IndexOperation = new UserOperationResult(ready, ready ? "索引已建立" : "索引仍不可用",
                    ready ? "已更新搜索索引，可以返回馆藏检索。" : result.Status.StatusTextZhCn, result.Status.ErrorCode)
            });
            return ready;
        }
        catch (OperationCanceledException) when (operation?.IsCancellationRequested == true)
        {
            Update(state => state with { IndexStatus = null, IndexOperation = new UserOperationResult(false,
                "索引操作已取消", "请刷新状态确认当前索引；取消不会撤回已完成的索引替换。", null) });
            return false;
        }
        catch (Exception exception)
        {
            Update(state => state with { IndexOperation = new UserOperationResult(false,
                "索引建立失败", "请刷新状态后重试。原有馆藏不会被改写。", ErrorCode(exception, "INDEX_REBUILD_FAILED")) });
            return false;
        }
        finally
        {
            lock (_stateGate)
            {
                _indexRebuild = null;
                operation?.Dispose();
                Update(state => state with { IsIndexRebuildRunning = false });
            }
            _fullRefresh.Release();
            RefreshOperationProgress();
        }
    }

    public void CancelIndexRebuild()
    {
        lock (_stateGate) { _indexRebuild?.Cancel(); }
    }

    public async Task<ModelExtractionEstimate?> EstimateModelAsync(CancellationToken cancellationToken = default,
        ModelExtractionOptions? options = null, string? vaultRoot = null)
    {
        CancellationTokenSource operation;
        var forSettings = options is not null;
        lock (_stateGate)
        {
            if (CannotStart(cancellationToken) || _modelEstimate is not null) return null;
            _modelEstimate = operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Update(state => state with { ModelEstimate = new ModelEstimatePresentation(IsRunning: true, ForSettings: forSettings) });
        }

        var timer = Stopwatch.StartNew();
        ModelExtractionEstimate? result = null;
        string? failure = null;
        var cancelled = false;
        try
        {
            var token = operation.Token;
            result = await _gateway.EstimateModelExtractionAsync(options, token, vaultRoot, new EstimateReporter(value =>
                Update(state => token.IsCancellationRequested ? null
                    : state with { ModelEstimate = state.ModelEstimate! with { Progress = value } }))).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { cancelled = true; }
        catch (Exception exception)
        {
            failure = ErrorCode(exception, "") switch
            {
                "MODEL_SETTINGS_INVALID" => "模型设置无效，请检查模型、分段上限和价格。",
                "EXTRACTION_CANONICAL_INTEGRITY_FAILED" => "标准对话完整性校验失败。",
                "CANONICAL_RULE_UPGRADE_PENDING" => "标准对话正在等待升级。请在状态页确认重建完成后重新测算。",
                _ => exception switch
                {
                    UnauthorizedAccessException => "没有读取测算所需文件的权限。",
                    InvalidDataException or System.Text.Json.JsonException => "标准对话、提炼进度或分段设置无法解析。",
                    IOException => "测算所需的文件缺失或暂时无法读取。",
                    _ => $"测算时发生意外错误（{ErrorCode(exception, exception.GetType().Name)}）。"
                }
            };
        }
        finally
        {
            lock (_stateGate)
            {
                _modelEstimate = null;
                operation.Dispose();
                Update(state => state with
                {
                    ModelEstimate = new ModelEstimatePresentation(false, Progress: state.ModelEstimate?.Progress,
                        Result: cancelled ? null : result, Elapsed: timer.Elapsed, Cancelled: cancelled,
                        FailureZhCn: failure, ForSettings: forSettings)
                });
            }
        }
        return cancelled ? null : result;
    }

    public void CancelModelEstimate()
    {
        lock (_stateGate)
        {
            if (_modelEstimate is null || _modelEstimate.IsCancellationRequested) return;
            Update(state => state with { ModelEstimate = state.ModelEstimate! with { IsCancelling = true } });
            _modelEstimate.Cancel();
        }
    }

    private sealed class EstimateReporter(Action<ModelEstimateProgress> report) : IProgress<ModelEstimateProgress>
    {
        public void Report(ModelEstimateProgress value) => report(value);
    }

    public Task PauseAsync(CancellationToken cancellationToken = default) => OperateAsync(
        token => _gateway.PauseExtractionAsync(token), cancellationToken);
    public Task ResumeAsync(CancellationToken cancellationToken = default) => OperateAsync(
        token => _gateway.ResumeAutomaticExtractionAsync(token), cancellationToken);
    public Task StopManualAsync(CancellationToken cancellationToken = default) => OperateAsync(
        token => _gateway.StopExtractionNowAsync(token), cancellationToken);

    public async Task RunManualAsync(int batchSize, CancellationToken cancellationToken = default)
    {
        if (CannotStart(cancellationToken)) return;
        if (State.IsManualRequestRunning || State.Extraction?.ManualRun?.IsActive == true)
        {
            await RefreshLightAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        _manualRun?.Cancel(); _manualRun?.Dispose();
        _manualRun = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Update(state => state with { IsManualRequestRunning = true, LastOperation = null, ErrorZhCn = null, ErrorCode = null });
        try
        {
            var result = await _gateway.RunExtractionNowAsync(Math.Max(1, batchSize), null, _manualRun.Token).ConfigureAwait(false);
            Update(state => state with { IsManualRequestRunning = false, LastOperation = result });
            await RefreshLightAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_manualRun.IsCancellationRequested)
        { Update(state => state with { IsManualRequestRunning = false }); }
        catch (Exception exception)
        { PublishError("无法启动手动整理。", exception, "MANUAL_RUN_FAILED", false, false); }
    }

    private async Task OperateAsync(Func<CancellationToken, ValueTask<UserOperationResult>> operation, CancellationToken cancellationToken)
    {
        if (CannotStart(cancellationToken)) return;
        if (!await _controlOperation.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var result = await operation(cancellationToken).ConfigureAwait(false);
            Update(state => state with { LastOperation = result, ErrorZhCn = null, ErrorCode = result.ErrorCode });
            await RefreshLightAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { PublishError("整理控制操作失败。", exception, "EXTRACTION_CONTROL_FAILED"); }
        finally { _controlOperation.Release(); }
    }

    private void PublishError(string message, Exception exception, string fallback, bool? full = null, bool? manual = null) =>
        Update(state => state with { ErrorZhCn = message, ErrorCode = ErrorCode(exception, fallback),
            IsFullRefreshRunning = full ?? state.IsFullRefreshRunning, IsManualRequestRunning = manual ?? state.IsManualRequestRunning });
    private void Update(Func<StatusPresentationState, StatusPresentationState?> update)
    {
        lock (_stateGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var state = update(State);
            if (state is null) return;
            State = state; Changed?.Invoke(state);
        }
    }

    private StatusPresentationState WithExtraction(StatusPresentationState state, ExtractionControlView extraction)
    {
        var now = _utcNow();
        return state with
        {
            Extraction = extraction,
            ManualProgress = _manualProgress.Observe(extraction.ManualRun, now),
            AutoProgress = _autoProgress.Observe(extraction.AutoProgress, extraction.PendingCount, now)
        };
    }

    private static bool ExtractionEquivalent(ExtractionControlView? left, ExtractionControlView? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        return Equals(left with { Conditions = null }, right with { Conditions = null }) &&
            ConditionsEquivalent(left.Conditions, right.Conditions);
    }

    private static bool ConditionsEquivalent(IReadOnlyList<ExtractionConditionView>? left, IReadOnlyList<ExtractionConditionView>? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Count != right.Count) return false;
        for (var index = 0; index < left.Count; index++)
            if (!Equals(left[index], right[index])) return false;
        return true;
    }

    private static string ErrorCode(Exception exception, string fallback) =>
        exception.GetType().GetProperty("Code")?.GetValue(exception) as string ?? fallback;
    private bool CannotStart(CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_stateGate) { _manualRun?.Cancel(); _manualRun?.Dispose(); _indexRebuild?.Cancel(); _modelEstimate?.Cancel(); }
    }
}

public sealed record SettingsPresentationState(
    ProductSettings? Settings,
    StartupRegistrationView? Startup,
    bool IsBusy,
    UserOperationResult? LastOperation,
    string? ErrorZhCn,
    string? ErrorCode);

public sealed class SettingsController
{
    private readonly IAIMemoryLibraryGateway _gateway;
    public SettingsController(IAIMemoryLibraryGateway gateway)
    {
        _gateway = gateway;
        State = new SettingsPresentationState(null, null, false, null, null, null);
    }
    public SettingsPresentationState State { get; private set; }
    public event Action<SettingsPresentationState>? Changed;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (State.IsBusy) return;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Publish(State with { IsBusy = true, ErrorZhCn = null, ErrorCode = null });
            var settings = await _gateway.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var startup = await _gateway.GetStartupRegistrationAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Publish(new SettingsPresentationState(settings, startup, false, null, null, null));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { Publish(State with { IsBusy = false, ErrorZhCn = "无法读取设置。", ErrorCode = ErrorCode(exception, "SETTINGS_LOAD_FAILED") }); }
    }

    public async Task SaveAsync(ProductSettings settings, bool startupEnabled, CancellationToken cancellationToken = default)
    {
        if (State.IsBusy) return;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Publish(State with { IsBusy = true, LastOperation = null, ErrorZhCn = null, ErrorCode = null });
            var currentStartup = State.Startup;
            var settingsToSave = currentStartup is { CanChange: false }
                ? settings with { StartupEnabled = State.Settings?.StartupEnabled ?? settings.StartupEnabled }
                : currentStartup is not null ? settings with { StartupEnabled = currentStartup.Enabled } : settings;
            var result = await _gateway.SaveSettingsAsync(settingsToSave, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Succeeded && currentStartup?.Enabled != startupEnabled)
                result = await _gateway.SetStartupRegistrationAsync(startupEnabled, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var current = await _gateway.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var startup = await _gateway.GetStartupRegistrationAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Succeeded && startup.Enabled != startupEnabled)
                result = new UserOperationResult(false, "开机启动状态未应用", startup.StatusZhCn,
                    startup.ErrorCode ?? "STARTUP_STATE_MISMATCH");
            Publish(new SettingsPresentationState(current, startup, false, result, null, result.ErrorCode));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { Publish(State with { IsBusy = false, ErrorZhCn = "保存设置失败。", ErrorCode = ErrorCode(exception, "SETTINGS_SAVE_FAILED") }); }
    }

    private void Publish(SettingsPresentationState state) { State = state; Changed?.Invoke(state); }
    private static string ErrorCode(Exception exception, string fallback) =>
        exception.GetType().GetProperty("Code")?.GetValue(exception) as string ?? fallback;
}
