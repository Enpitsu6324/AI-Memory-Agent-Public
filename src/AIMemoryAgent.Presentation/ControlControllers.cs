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
    AutoProgressPresentation? AutoProgress = null);

public sealed class StatusController : IDisposable
{
    private readonly IAIMemoryLibraryGateway _gateway;
    private readonly SemaphoreSlim _lightRefresh = new(1, 1);
    private readonly SemaphoreSlim _fullRefresh = new(1, 1);
    private CancellationTokenSource? _manualRun;
    private readonly ManualProgressTracker _manualProgress = new();
    private readonly AutoProgressTracker _autoProgress = new();
    private readonly Func<DateTime> _utcNow;

    public StatusController(IAIMemoryLibraryGateway gateway, Func<DateTime>? utcNow = null)
    {
        _gateway = gateway;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        State = new StatusPresentationState(null, null, false, false, null, null, null);
    }

    public StatusPresentationState State { get; private set; }
    public event Action<StatusPresentationState>? Changed;

    public async Task RefreshLightAsync(CancellationToken cancellationToken = default)
    {
        if (!await _lightRefresh.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        try
        {
            var extraction = await _gateway.GetExtractionControlAsync(cancellationToken).ConfigureAwait(false);
            var next = WithExtraction(State with { ErrorZhCn = null, ErrorCode = null }, extraction);
            if (!ExtractionEquivalent(State.Extraction, extraction) ||
                !Equals(State.ManualProgress, next.ManualProgress) ||
                !Equals(State.AutoProgress, next.AutoProgress) ||
                State.ErrorZhCn is not null || State.ErrorCode is not null)
                Publish(next);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { PublishError("无法读取实时整理状态。", exception, "CONTROL_REFRESH_FAILED"); }
        finally { _lightRefresh.Release(); }
    }

    public async Task RefreshFullAsync(bool diagnostics, CancellationToken cancellationToken = default)
    {
        if (!await _fullRefresh.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        Publish(State with { IsFullRefreshRunning = true, ErrorZhCn = null, ErrorCode = null });
        try
        {
            var health = await _gateway.GetHealthAsync(diagnostics, cancellationToken).ConfigureAwait(false);
            var extraction = await _gateway.GetExtractionControlAsync(cancellationToken).ConfigureAwait(false);
            Publish(WithExtraction(State with { Health = health, IsFullRefreshRunning = false }, extraction));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { Publish(State with { IsFullRefreshRunning = false }); }
        catch (Exception exception)
        { PublishError("完整状态检查失败。", exception, "HEALTH_REFRESH_FAILED", false); }
        finally { _fullRefresh.Release(); }
    }

    public Task PauseAsync(CancellationToken cancellationToken = default) => OperateAsync(
        token => _gateway.PauseExtractionAsync(token), cancellationToken);
    public Task ResumeAsync(CancellationToken cancellationToken = default) => OperateAsync(
        token => _gateway.ResumeAutomaticExtractionAsync(token), cancellationToken);
    public Task StopManualAsync(CancellationToken cancellationToken = default) => OperateAsync(
        token => _gateway.StopExtractionNowAsync(token), cancellationToken);

    public async Task RunManualAsync(int batchSize, CancellationToken cancellationToken = default)
    {
        if (State.Extraction?.ManualRun?.IsActive == true)
        {
            await RefreshLightAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        _manualRun?.Cancel(); _manualRun?.Dispose();
        _manualRun = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Publish(State with { IsManualRequestRunning = true, LastOperation = null, ErrorZhCn = null, ErrorCode = null });
        try
        {
            var result = await _gateway.RunExtractionNowAsync(Math.Max(1, batchSize), null, _manualRun.Token).ConfigureAwait(false);
            Publish(State with { IsManualRequestRunning = false, LastOperation = result });
            await RefreshLightAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_manualRun.IsCancellationRequested)
        { Publish(State with { IsManualRequestRunning = false }); }
        catch (Exception exception)
        { PublishError("无法启动手动整理。", exception, "MANUAL_RUN_FAILED", false, false); }
    }

    private async Task OperateAsync(Func<CancellationToken, ValueTask<UserOperationResult>> operation, CancellationToken cancellationToken)
    {
        try
        {
            var result = await operation(cancellationToken).ConfigureAwait(false);
            Publish(State with { LastOperation = result, ErrorZhCn = null, ErrorCode = result.ErrorCode });
            await RefreshLightAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { PublishError("整理控制操作失败。", exception, "EXTRACTION_CONTROL_FAILED"); }
    }

    private void PublishError(string message, Exception exception, string fallback, bool? full = null, bool? manual = null) =>
        Publish(State with { ErrorZhCn = message, ErrorCode = ErrorCode(exception, fallback),
            IsFullRefreshRunning = full ?? State.IsFullRefreshRunning, IsManualRequestRunning = manual ?? State.IsManualRequestRunning });
    private void Publish(StatusPresentationState state) { State = state; Changed?.Invoke(state); }

    private StatusPresentationState WithExtraction(StatusPresentationState state, ExtractionControlView extraction)
    {
        var agentReady = extraction.AgentIpc is
        {
            AgentProcessAlive: true,
            AgentIpcReady: true,
            AgentProtocolCompatible: true,
            AgentHeartbeatFresh: true
        };
        var now = _utcNow();
        return state with
        {
            Extraction = extraction,
            ManualProgress = _manualProgress.Observe(extraction.ManualRun, agentReady, now),
            AutoProgress = _autoProgress.Observe(extraction.AutoProgress, extraction.PendingCount, agentReady, now)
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
    public void Dispose() { _manualRun?.Cancel(); _manualRun?.Dispose(); _lightRefresh.Dispose(); _fullRefresh.Dispose(); }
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
        Publish(State with { IsBusy = true, ErrorZhCn = null, ErrorCode = null });
        try
        {
            var settings = await _gateway.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            var startup = await _gateway.GetStartupRegistrationAsync(cancellationToken).ConfigureAwait(false);
            Publish(new SettingsPresentationState(settings, startup, false, null, null, null));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { Publish(State with { IsBusy = false, ErrorZhCn = "无法读取设置。", ErrorCode = ErrorCode(exception, "SETTINGS_LOAD_FAILED") }); }
    }

    public async Task SaveAsync(ProductSettings settings, bool startupEnabled, CancellationToken cancellationToken = default)
    {
        Publish(State with { IsBusy = true, LastOperation = null, ErrorZhCn = null, ErrorCode = null });
        try
        {
            var result = await _gateway.SaveSettingsAsync(settings, cancellationToken).ConfigureAwait(false);
            if (result.Succeeded && State.Startup?.Enabled != startupEnabled)
                result = await _gateway.SetStartupRegistrationAsync(startupEnabled, cancellationToken).ConfigureAwait(false);
            var current = await _gateway.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            var startup = await _gateway.GetStartupRegistrationAsync(cancellationToken).ConfigureAwait(false);
            Publish(new SettingsPresentationState(current, startup, false, result, null, result.ErrorCode));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        { Publish(State with { IsBusy = false, ErrorZhCn = "保存设置失败。", ErrorCode = ErrorCode(exception, "SETTINGS_SAVE_FAILED") }); }
    }

    private void Publish(SettingsPresentationState state) { State = state; Changed?.Invoke(state); }
    private static string ErrorCode(Exception exception, string fallback) =>
        exception.GetType().GetProperty("Code")?.GetValue(exception) as string ?? fallback;
}