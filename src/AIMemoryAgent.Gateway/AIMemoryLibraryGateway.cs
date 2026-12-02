using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AIMemoryAgent.Access;
using AIMemoryAgent.Adapters.OpenAI.Local;
using AIMemoryAgent.Adapters.OpenAI.Raw;
using AIMemoryAgent.Adapters.WebExport.Raw;
using AIMemoryAgent.Canonical;
using AIMemoryAgent.Collector.OpenAI.Local;
using AIMemoryAgent.Collector.WebExport.Local;
using AIMemoryAgent.Extraction;
using AIMemoryAgent.MemoryCore;
using AIMemoryAgent.RawArchive;
using AIMemoryAgent.SearchIndex;

namespace AIMemoryAgent.Gateway;

public sealed partial class AIMemoryLibraryGateway : IAIMemoryLibraryGateway
{
    private const string CanonicalUpgradePendingCode = "CANONICAL_RULE_UPGRADE_PENDING";
    private const string CanonicalUpgradePendingMessage = "请等待标准对话按新版规则重建并更新搜索索引，进度可在状态页查看。";
    private readonly ProductPaths _paths;
    private readonly TimeProvider? _vaultClock;
    private readonly ProductSettingsStore _settings;
    private readonly ModelApiSecretStore _modelSecret;
    private volatile VaultIndex _vaultIndex;
    internal VaultMemoryStore Vault => _vaultIndex.Vault;
    private SqliteSearchIndexService Index => _vaultIndex.Index;
    private readonly SemaphoreSlim _indexWriteGate = new(1, 1);
    private readonly SemaphoreSlim _settingsWriteGate = new(1, 1);
    private readonly FilePendingExtractionQueue _queue;
    private readonly CanonicalExtractionSource _source;
    private readonly FileExtractionControlStore _control;
    private readonly ExtractionScheduler _scheduler;
    private readonly IWorkloadDetector _detector;
    private readonly UserPriorityResourcePolicy _policy;
    private readonly IStartupRegistrar _startup;
    private readonly object _manualRunGate = new();
    private CancellationTokenSource? _manualRunCancellation;
    private readonly string? _codexHome;
    private readonly SemaphoreSlim _maintenanceGate = new(1, 1);
    private readonly HashSet<string> _coordinatedSources = new(StringComparer.Ordinal);
    private bool _extractionSourceCoordinated;
    private string? _coordinatedExtractionVersion;
    private (string? Canonical, string? Memory, string Vault)? _coordinatedIndexVersions;
    private readonly SemaphoreSlim _extractionGate = new(1, 1);
    private Task<UserOperationResult>? _manualTask;
    private volatile ManualRunProgressView? _manualProgress;
    private volatile AutoExtractionProgressView? _autoProgress;
    private volatile MaintenanceSnapshot? _lastMaintenance;
    internal string? DefaultWebExportDirectoryOverride { set => _settings.DefaultWebExportDirectoryOverride = value; }

    public AIMemoryLibraryGateway(ProductPaths paths, string? explicitCodexHome = null,
        bool resetAutoStabilityOnStartup = false, IWorkloadDetector? workloadDetector = null,
        IMemoryCandidateExtractor? candidateExtractor = null, IStartupRegistrar? startupRegistrar = null,
        ModelPromptRules? promptRules = null, TimeProvider? vaultClock = null)
    {
        _paths = paths;
        _vaultClock = vaultClock;
        _codexHome = explicitCodexHome;
        Directory.CreateDirectory(paths.DataRoot);
        Directory.CreateDirectory(paths.ControlRoot);
        _settings = new ProductSettingsStore(paths.SettingsPath, paths.DataRoot);
        _modelSecret = new ModelApiSecretStore(paths.SettingsPath);
        _modelLedger = new ModelCostLedger(paths.ControlRoot);
        _modelPromptRules = promptRules;
        _vaultIndex = CreateVaultIndex(_settings.Load().VaultRoot!);
        _queue = new FilePendingExtractionQueue(paths.MemoryRoot);
        _source = new CanonicalExtractionSource(paths.CanonicalRoot, _queue, SourceLabels.DisplayName);
        _control = new FileExtractionControlStore(paths.MemoryRoot);
        _detector = workloadDetector ?? new WindowsWorkloadDetector(() => _settings.Load());
        _policy = new UserPriorityResourcePolicy(() => _settings.Load());
        _scheduler = new ExtractionScheduler(
            _queue,
            _control,
            _source,
            candidateExtractor ?? new RuleBasedMemoryCandidateExtractor(),
            new MemoryEngine(new CurrentVaultRepository(() => Vault)),
            _detector,
            _policy,
            resetAutoStabilityOnStartup);
        _startup = startupRegistrar ?? new RunStartupRegistrar(Environment.ProcessPath!, canWrite: false);
        _lastMaintenance = ReadMaintenance();
    }

    private VaultMemoryStore CreateVault(string vaultRoot) => new(vaultRoot, _paths.ControlRoot,
        () => CorpusChangeMarker.Mark(_paths.ControlRoot, "memory"), _vaultClock);

    private VaultIndex CreateVaultIndex(string root)
    {
        var vault = CreateVault(root);
        return new VaultIndex(vault, new SqliteSearchIndexService(_paths.IndexRoot, _paths.CanonicalRoot, () => vault));
    }

    private sealed record VaultIndex(VaultMemoryStore Vault, SqliteSearchIndexService Index);

    private sealed class CurrentVaultRepository(Func<VaultMemoryStore> current) : IMemoryRepository
    {
        public string MachineId => current().MachineId;
        public IReadOnlyList<VaultMemory> ReadAll() => current().ReadAll();
        public VaultMemory? ReadMemory(string memoryId) => current().ReadMemory(memoryId);
        public VaultAppendResult Append(VaultRevision revision) => current().Append(revision);
    }

    public ProductPaths Paths => _paths;
    public bool IsManualRunActive { get { lock (_manualRunGate) return _manualRunCancellation is not null; } }
    private string OpenAiRuleVersionPath => Path.Combine(_paths.ControlRoot, "openai-canonical-rule-version-v1.json");

    public bool OpenAiCanonicalUpgradePending
    {
        get
        {
            if (!Directory.Exists(Path.Combine(_paths.RawRoot, "manifests"))) return false;
            try
            {
                return DurableJson.Read<int>(OpenAiRuleVersionPath, FileShare.Read | FileShare.Delete)
                    != OpenAiRawCanonicalAdapter.CanonicalRuleVersion;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException
                       or JsonException or InvalidDataException)
            { return true; }
        }
    }

    private void RequireCurrentCanonicalRules()
    {
        if (OpenAiCanonicalUpgradePending)
            throw new ProductGatewayException(CanonicalUpgradePendingCode, CanonicalUpgradePendingMessage);
    }

    public ValueTask<SearchCapabilities> GetSearchCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        Index.GetSearchCapabilitiesAsync(cancellationToken);
    public ValueTask<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () =>
        {
            RequireCurrentCanonicalRules();
            return await Index.SearchAsync(request, cancellationToken).ConfigureAwait(false);
        }, cancellationToken));
    public ValueTask<ConversationView> OpenConversationAsync(ConversationRequest request, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () =>
        {
            RequireCurrentCanonicalRules();
            return await Index.OpenConversationAsync(request, cancellationToken).ConfigureAwait(false);
        }, cancellationToken));
    public ValueTask<ConversationMatchView?> FindConversationMatchAsync(ConversationMatchRequest request, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await Index.FindConversationMatchAsync(request, cancellationToken).ConfigureAwait(false), cancellationToken));
    public ValueTask<LibraryRecordView> OpenRecordAsync(RecordRequest request, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await Index.OpenRecordAsync(request, cancellationToken).ConfigureAwait(false), cancellationToken));
    public ValueTask<UserOperationResult> ResolveMemoryConflictAsync(MemoryConflictRequest request, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () =>
        {
            await _maintenanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _extractionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    new MemoryEngine(Vault).ResolveConflict(request.MemoryId, request.SelectedHash, request.ExpectedManualHeads);
                }
                finally { _extractionGate.Release(); }
                return Ok("并发修改已合并", "已保存所选记忆修订。");
            }
            catch (Exception exception) when (exception is MemoryDomainException or IOException or UnauthorizedAccessException)
            {
                return Fail("并发修改未合并", exception.Message, CodeOf(exception, "VAULT_MERGE_FAILED"));
            }
            finally { _maintenanceGate.Release(); }
        }, cancellationToken));

    public ValueTask<UserOperationResult> MigrateMemoryAsync(string vaultRoot, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () =>
        {
            using var progress = BeginProgress(LibraryOperationProgress.MemoryMigration, "迁移现有记忆",
                "正在等待后台维护和整理结束。", cancellationToken);
            var token = progress.Token;
            var enteredMaintenance = false;
            try
            {
                await _maintenanceGate.WaitAsync(token).ConfigureAwait(false);
                enteredMaintenance = true;
                await _extractionGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var root = VaultPaths.Resolve(_paths.DataRoot, vaultRoot);
                    var target = Path.TrimEndingDirectorySeparator(root).Equals(Path.TrimEndingDirectorySeparator(Vault.Root),
                        StringComparison.OrdinalIgnoreCase) ? Vault : CreateVault(root);
                    progress.Report("正在校验旧记忆库。");
                    var result = MemoryVaultMigration.Migrate(_paths.DataRoot, target, SourceLabels.DisplayName, token,
                        progress: (scanned, total) => progress.Report($"已处理 {scanned:N0} 条记忆，共 {total:N0} 条。", scanned, total));
                    progress.Result = $"已处理 {result.Memories:N0} 条记忆，新增 {result.RevisionsWritten:N0} 份修订，跳过 {result.RevisionsAlreadyPresent:N0} 份已有修订。";
                    return Ok("记忆迁移完成",
                        $"记忆 {result.Memories} 条，新增修订 {result.RevisionsWritten} 份，已存在 {result.RevisionsAlreadyPresent} 份。");
                }
                finally { _extractionGate.Release(); }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                progress.Result = "迁移已取消。已写入的修订会保留，下次可继续迁移。";
                return Fail("记忆迁移已取消", progress.Result, "MEMORY_MIGRATION_CANCELLED");
            }
            catch (Exception exception) when (exception is MemoryDomainException or IOException or InvalidDataException
                       or UnauthorizedAccessException or ArgumentException)
            {
                progress.Result = "记忆迁移未完成。" + exception.Message;
                return Fail("记忆迁移未完成", exception.Message, CodeOf(exception, "MEMORY_MIGRATION_FAILED"));
            }
            finally { if (enteredMaintenance) _maintenanceGate.Release(); }
        }, cancellationToken));

    public ValueTask<UserOperationResult> SetCloudApiKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        var trimmed = key.Trim();
        if (trimmed.Length is < 8 or > 4096 || trimmed.Any(character => character is < '!' or > '~'))
            return ValueTask.FromResult(Fail("密钥未保存", "请输入完整的 OpenAI API 密钥。", "MODEL_KEY_INVALID_FORMAT"));
        return ChangeCloudKeyAsync(() => _modelSecret.Save(trimmed), "密钥已保存", cancellationToken);
    }

    public ValueTask<UserOperationResult> ClearCloudApiKeyAsync(CancellationToken cancellationToken = default) =>
        ChangeCloudKeyAsync(_modelSecret.Clear, "密钥已清除", cancellationToken);

    public ValueTask<CloudApiKeyStatus> GetCloudApiKeyStatusAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (VaultPaths.Overlaps(Vault.Root, _modelSecret.Path)) return new CloudApiKeyStatus(false, ErrorCode: "MODEL_KEY_VAULT_PATH");
                var key = _modelSecret.Read();
                return key is { Length: >= 8 } ? new CloudApiKeyStatus(true, key[^4..]) : new CloudApiKeyStatus(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
            {
                return new CloudApiKeyStatus(false, ErrorCode: "MODEL_KEY_UNAVAILABLE");
            }
        }, cancellationToken));

    private ValueTask<UserOperationResult> ChangeCloudKeyAsync(Action change, string success, CancellationToken cancellationToken) =>
        new(Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (VaultPaths.Overlaps(Vault.Root, _modelSecret.Path))
                return Fail("密钥未更改", "请将记忆库目录与本机设置目录分开。", "MODEL_KEY_VAULT_PATH");
            try
            {
                change();
                Interlocked.Increment(ref _modelCredentialRevision);
                ClearModelBlock();
                return Ok(success, "密钥仅保存在当前 Windows 用户的本机设置目录。");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
            {
                return Fail("密钥未更改", "无法更新本机密钥。", "MODEL_KEY_UNAVAILABLE");
            }
        }, cancellationToken));

    public ValueTask<SearchIndexStatus> GetIndexStatusAsync(CancellationToken cancellationToken = default) =>
        Index.GetIndexStatusAsync(cancellationToken);
    public ValueTask<IndexUpdateResult> ReconcileIndexAsync(CancellationToken cancellationToken = default, Action<int, int>? progress = null) =>
        WithIndexWriterAsync((index, token) => index.ReconcileIndexAsync(token, progress), cancellationToken);

    public async ValueTask<IndexRebuildResult> RebuildIndexAsync(CancellationToken cancellationToken = default, Action<int, int>? progress = null)
    {
        using var operation = BeginProgress(LibraryOperationProgress.IndexRebuild, "重建搜索索引",
            "正在等待索引可用。", cancellationToken);
        try
        {
            var result = await WithIndexWriterAsync((index, token) => index.RebuildIndexAsync(token, (processed, total) =>
            {
                ReportIndexProgress(operation, processed, total);
                progress?.Invoke(processed, total);
            }), operation.Token).ConfigureAwait(false);
            operation.Result = result.Status.Exists && result.Status.Readable && !result.Status.NeedsRebuild ? "已重建搜索索引。"
                : "索引重建未完成。" + result.Status.StatusTextZhCn;
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            operation.Result = $"索引重建未完成（{CodeOf(exception, "INDEX_REBUILD_FAILED")}）。";
            throw;
        }
    }

    private static void ReportIndexProgress(ProgressRun progress, int processed, int total) =>
        progress.Report($"已为 {processed:N0} 个对话或记忆更新索引，共 {total:N0} 个。", processed, total);

    private async ValueTask<T> WithIndexWriterAsync<T>(
        Func<SqliteSearchIndexService, CancellationToken, ValueTask<T>> operation, CancellationToken cancellationToken)
    {
        await _indexWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await operation(Index, cancellationToken).ConfigureAwait(false); }
        finally { _indexWriteGate.Release(); }
    }

    public ValueTask<ProductSettings> GetSettingsAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await GetSettingsCoreAsync(cancellationToken).ConfigureAwait(false), cancellationToken));

    private ValueTask<ProductSettings> GetSettingsCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_settings.Load());
    }

    public ValueTask<UserOperationResult> SaveSettingsAsync(ProductSettings settings, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await SaveSettingsCoreAsync(settings, cancellationToken).ConfigureAwait(false), cancellationToken));

    private async ValueTask<UserOperationResult> SaveSettingsCoreAsync(ProductSettings settings, CancellationToken cancellationToken)
    {
        await _settingsWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var enteredMaintenance = false;
        var enteredExtraction = false;
        var enteredIndex = false;
        ProgressRun? progress = null;
        try
        {
            string root;
            try { root = VaultPaths.Resolve(_paths.DataRoot, settings.VaultRoot); }
            catch (ArgumentException exception)
            { return Fail("设置未保存", exception.Message, "SETTINGS_VAULT_ROOT_INVALID"); }
            if (VaultPaths.Overlaps(root, _modelSecret.Path))
                return Fail("设置未保存", "记忆库目录不能包含本机密钥文件。", "MODEL_KEY_VAULT_PATH");
            var switchVault = !Path.TrimEndingDirectorySeparator(root).Equals(
                Path.TrimEndingDirectorySeparator(Vault.Root), StringComparison.OrdinalIgnoreCase);
            if (switchVault)
            {
                progress = BeginProgress(LibraryOperationProgress.VaultSwitch, "切换记忆库",
                    "正在等待后台维护、整理和索引写入结束。", cancellationToken);
                var token = progress.Token;
                var timeout = TimeSpan.FromSeconds(30);
                var wait = Stopwatch.StartNew();
                TimeSpan Remaining() => TimeSpan.FromTicks(Math.Max(0, (timeout - wait.Elapsed).Ticks));

                enteredMaintenance = await _maintenanceGate.WaitAsync(Remaining(), token).ConfigureAwait(false);
                if (enteredMaintenance)
                    enteredExtraction = await _extractionGate.WaitAsync(Remaining(), token).ConfigureAwait(false);
                if (enteredExtraction)
                    enteredIndex = await _indexWriteGate.WaitAsync(Remaining(), token).ConfigureAwait(false);
                if (!enteredIndex)
                {
                    progress.Result = "等待后台结束超时。请在本轮维护和整理结束后切换记忆库。";
                    return Fail("设置未保存", "请在本轮维护和记忆整理结束后切换记忆库。", "VAULT_BUSY");
                }
                progress.Report("正在准备重建新记忆库的搜索索引。");
            }

            var target = switchVault ? CreateVaultIndex(root) : null;
            (string? Canonical, string? Memory, string Vault)? versions =
                target is null ? null : ReadIndexVersions(target.Vault);
            var previousSettings = _settings.Load();
            var control = _control.Load();
            progress?.Report("正在重建新记忆库的搜索索引。", canCancel: false);
            (progress?.Token ?? cancellationToken).ThrowIfCancellationRequested();
            _settings.Save(settings);
            try
            {
                _control.Save(control with { StartConditionSinceUtc = null });
                if (target is not null)
                {
                    // Once settings are saved, finish the switch even if the caller stops waiting.
                    await target.Index.ReconcileIndexAsync(CancellationToken.None,
                        (processed, total) => ReportIndexProgress(progress!, processed, total)).ConfigureAwait(false);
                    _vaultIndex = target;
                    _coordinatedIndexVersions = versions;
                }
            }
            catch
            {
                if (switchVault) _settings.Save(previousSettings);
                throw;
            }
            if (switchVault || previousSettings.ModelExtraction != _settings.Load().ModelExtraction)
                ClearModelBlock();
            if (progress is not null) progress.Result = "已切换记忆库，并更新了搜索索引。";
            return Ok("设置已保存", "新的记忆整理设置已生效；自动条件稳定计时已安全重新计算。");
        }
        catch (OperationCanceledException) when (progress?.Token.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
        {
            progress.Result = "已取消切换，当前记忆库保持原样。";
            return Fail("记忆库切换已取消", progress.Result, "VAULT_SWITCH_CANCELLED");
        }
        catch (Exception exception) when (exception is ProductGatewayException or SearchIndexException
                   or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (progress is not null) progress.Result = "记忆库切换未完成。" + exception.Message;
            return Fail("设置未保存", exception.Message, CodeOf(exception, "SETTINGS_SAVE_FAILED"));
        }
        finally
        {
            progress?.Dispose();
            if (enteredIndex) _indexWriteGate.Release();
            if (enteredExtraction) _extractionGate.Release();
            if (enteredMaintenance) _maintenanceGate.Release();
            _settingsWriteGate.Release();
        }
    }

    public ValueTask<ExtractionControlView> GetExtractionControlAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await GetExtractionControlCoreAsync(cancellationToken).ConfigureAwait(false), cancellationToken));

    private ValueTask<ExtractionControlView> GetExtractionControlCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = _settings.Load();
        var pendingCount = UsesModel(settings) ? Volatile.Read(ref _modelPending) : _queue.OutstandingCount;
        var queueSnapshot = new DurableQueueSnapshotView(pendingCount, DateTime.UtcNow);
        var pending = queueSnapshot.CurrentPending;
        var controlState = _control.Load();
        var status = ChineseExtractionText.Status(controlState, pending);
        var snapshot = _detector.Observe(pending);
        var plan = AdaptiveExtractionPlanner.Select(settings, snapshot);
        var policyStatus = _policy.Describe(snapshot, controlState.StartConditionSinceUtc);
        ManualRunProgressView? manual;
        lock (_manualRunGate)
        {
            manual = _manualProgress;
            if (manual is { IsActive: true } && _manualRunCancellation?.IsCancellationRequested == true)
                manual = manual with { CanStop = false, StateZhCn = "正在停止" };
        }
        var manualOwnsExecution = controlState.RuntimeState == ExtractionRuntimeState.RunningManual;
        var automaticState = manualOwnsExecution ? "已让位给手动整理"
            : status.UserMode == ExtractionUserMode.Paused ? "已暂停"
            : status.RuntimeState == ExtractionRuntimeState.RunningAuto ? plan.UseLowProcessPriority ? "轻负载运行中" : "正常批次运行中"
            : policyStatus.Decision.MayRun ? plan.UseLowProcessPriority ? "当前可轻负载运行" : "当前可运行"
            : policyStatus.Decision.ErrorCode is "EXTRACTION_CPU_BUSY" or "EXTRACTION_MEMORY_BUSY" or "EXTRACTION_HEAVY_PROCESS" ? "已暂停：" + policyStatus.Decision.ChineseReason
            : "等待条件：" + policyStatus.Decision.ChineseReason;
        var automaticMode = status.UserMode == ExtractionUserMode.Paused
            ? "已暂停"
            : UserPriorityResourcePolicy.PolicyName(settings.ExtractionPolicy);
        var last = _lastMaintenance;
        return ValueTask.FromResult(new ExtractionControlView(
            status.ModeTextZhCn,
            automaticState,
            pending,
            status.UserMode == ExtractionUserMode.Paused,
            status.UserMode == ExtractionUserMode.Auto,
            status.UserMode == ExtractionUserMode.Paused,
            !IsManualRunActive,
            status.Error?.Code,
            policyStatus.Conditions,
            policyStatus.EstimatedStartZhCn,
            snapshot.UserIdleSourceAvailable ? snapshot.UserIdleSeconds : null,
            snapshot.UserIdleSourceAvailable,
            automaticMode,
            manual?.StateZhCn ?? "未运行",
            manual?.CanStop == true,
            manual,
            _autoProgress,
            queueSnapshot,
            new BackgroundMaintenanceView(_maintenanceGate.CurrentCount == 0, last?.CheckedUtc, last?.ErrorCode),
            _modelRunProgress));
    }

    public ValueTask<UserOperationResult> PauseExtractionAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await PauseExtractionCoreAsync(cancellationToken).ConfigureAwait(false), cancellationToken));

    private ValueTask<UserOperationResult> PauseExtractionCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _scheduler.PauseExtraction();
        lock (_manualRunGate) _modelAutoCancellation?.Cancel();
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
            ClearModelBlock();
            return ValueTask.FromResult(Ok("已恢复自动整理", "系统会按设置的模式，在资源允许时以自适应批次整理。"));
        }
        catch (ExtractionOperationException exception)
        {
            return ValueTask.FromResult(Fail("暂时无法恢复", "当前整理批次仍在安全结束。", exception.Code));
        }
    }

    public ValueTask<UserOperationResult> RunExtractionNowAsync(int maximumItems, CancellationToken cancellationToken = default) =>
        RunExtractionNowAsync(maximumItems, null, cancellationToken);

    public ValueTask<UserOperationResult> RunExtractionNowAsync(int batchSize, IProgress<ExtractionBatchView>? progress,
        CancellationToken cancellationToken = default)
    {
        lock (_manualRunGate)
        {
            if (_manualRunCancellation is not null)
                return ValueTask.FromResult(Fail("正在整理", "当前手动整理已在运行。", "EXTRACTION_ALREADY_RUNNING"));
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _manualRunCancellation = cancellation;
            _manualProgress = null;
            _manualTask = Task.Run(() => RunManualAsync(batchSize, progress, cancellation));
            return new ValueTask<UserOperationResult>(_manualTask);
        }
    }

    private async Task<UserOperationResult> RunManualAsync(int batchSize, IProgress<ExtractionBatchView>? progress,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var started = DateTime.UtcNow;
        var runId = Guid.NewGuid().ToString("N");
        var entered = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (OpenAiCanonicalUpgradePending)
                return Fail("整理等待标准对话升级", CanonicalUpgradePendingMessage, CanonicalUpgradePendingCode);
            _scheduler.RequestManualPriority();
            lock (_manualRunGate) _modelAutoCancellation?.Cancel();
            await _extractionGate.WaitAsync(token).ConfigureAwait(false);
            entered = true;

            var settings = _settings.Load();
            var useModel = UsesModel(settings);
            if (useModel) await ReconcileIndexAsync(token).ConfigureAwait(false);
            else ReconcileExtractionSource();
            var pending = useModel ? CountModelPending(token) : _queue.OutstandingCount;
            var batch = Math.Clamp(batchSize, 1, settings.ExtractionBatchSize);
            var budget = Math.Max(batch, settings.ManualRunItemBudget);
            var target = useModel ? budget : Math.Min(pending, budget);
            if (pending == 0)
                return new UserOperationResult(true, "当前没有可整理内容", "待整理队列当前为空。", null,
                    new ExtractionBatchView(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null));

            void Publish(ExtractionBatchView value, string state, bool active)
            {
                var now = DateTime.UtcNow;
                var added = Math.Max(0, value.PendingAfter + value.DurableCompleted + value.Obsolete - pending);
                if (active && token.IsCancellationRequested) state = "正在停止";
                var previous = _manualProgress;
                var advanced = value.DurableCompleted > (previous?.DurableCompleted ?? 0);
                _manualProgress = new ManualRunProgressView(runId, state, active, active && !token.IsCancellationRequested,
                    started, now, target, pending, batch, (value.DurableCompleted + value.Obsolete + batch - 1) / batch,
                    value.Leased, value.Scanned, value.CandidateCreated, value.MemoryUpdated, value.Omitted, value.Failed,
                    value.DurableCompleted, value.PendingAfter, added, value.BlockedReason, now - started,
                    advanced ? now : previous?.LastProgressAt, value.Obsolete, value.FailureDetail);
            }

            Publish(new ExtractionBatchView(pending, target, 0, 0, 0, 0, 0, 0, 0, pending, null), "运行中", true);
            void Report(ExtractionBatchResult partial)
            {
                var view = ToView(partial) with { PendingBefore = pending, Eligible = target };
                Publish(view, "运行中", true);
                progress?.Report(view);
            }

            var priorMemoryVersion = useModel ? CorpusChangeMarker.Read(_paths.ControlRoot, "memory") : null;
            var result = useModel
                ? await RunModelBatchAsync(settings, true, target, pending, Report, token).ConfigureAwait(false)
                : await _scheduler.RunExtractionNowDetailedAsync(target, batch, Report, token).ConfigureAwait(false);

            if (useModel ? priorMemoryVersion != CorpusChangeMarker.Read(_paths.ControlRoot, "memory") : result.Scanned > 0)
                QueueIndexRefresh();
            var final = ToView(result) with { PendingBefore = pending, Eligible = target };
            var stopped = final.BlockedReason == "EXTRACTION_CANCELLED";
            var succeeded = final.BlockedReason is null || stopped;
            var label = stopped ? "已停止" : succeeded ? "已完成" : "未完成";
            Publish(final, label, false);
            progress?.Report(final);
            var explanation = useModel && final.BlockedReason is { } modelError && !stopped
                ? ExplainModelCode(modelError)
                : FormatManualResult(final, target, _manualProgress!.DuringRunAdded, (long)_manualProgress.Elapsed.TotalMilliseconds);
            return new UserOperationResult(succeeded, "手动整理" + label, explanation,
                stopped ? null : final.BlockedReason, final);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            CompleteManualState("已停止", "EXTRACTION_CANCELLED");
            return Ok("手动整理已停止", "本轮尚未处理的内容仍在队列中。");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ExtractionOperationException or ExtractionSourceException or SearchIndexException)
        {
            var code = CodeOf(exception, "EXTRACTION_INTERNAL_ERROR");
            CompleteManualState("未完成", code);
            return Fail("本轮整理未完成", ChineseExtractionText.Error(code).DescriptionZhCn, code);
        }
        finally
        {
            if (entered) _extractionGate.Release();
            lock (_manualRunGate)
            {
                if (_manualProgress is { IsActive: true })
                    CompleteManualState("未完成", token.IsCancellationRequested ? "EXTRACTION_CANCELLED" : "EXTRACTION_INTERNAL_ERROR");
                _manualRunCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    private void CompleteManualState(string state, string code)
    {
        if (_manualProgress is { } progress)
        {
            var now = DateTime.UtcNow;
            _manualProgress = progress with { IsActive = false, CanStop = false, StateZhCn = state, BlockedReason = code,
                UpdatedUtc = now, Elapsed = progress.StartedUtc is { } started ? now - started : progress.Elapsed };
        }
    }

    public ValueTask<UserOperationResult> StopExtractionNowAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_manualRunGate)
        {
            if (_manualRunCancellation is null) return ValueTask.FromResult(Ok("当前没有活动整理", "没有需要停止的手动任务。"));
            _manualRunCancellation.Cancel();
        }
        return ValueTask.FromResult(Ok("正在停止本轮", "正在结束当前整理，已提交的记忆会保留。"));
    }

    public async Task StopAndWaitForManualRunAsync()
    {
        Task? task;
        lock (_manualRunGate)
        {
            _manualRunCancellation?.Cancel();
            task = _manualTask;
        }
        if (task is not null) await task.ConfigureAwait(false);
    }

    private static ExtractionFailureView? ToFailureView(ExtractionFailureDetail? value) => value is null ? null : new(
        value.Code, value.Category, value.WorkId, value.CanonicalRelativePath, value.ConversationId, value.MessageId,
        value.ExpectedHash, value.ActualHash, value.SourceHash, value.RawRefs);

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

    public ValueTask<StartupRegistrationView> GetStartupRegistrationAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await GetStartupRegistrationCoreAsync(cancellationToken).ConfigureAwait(false), cancellationToken));

    private ValueTask<StartupRegistrationView> GetStartupRegistrationCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _startup.QueryAsync(cancellationToken);
    }

    public ValueTask<UserOperationResult> SetStartupRegistrationAsync(bool enabled, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await SetStartupRegistrationCoreAsync(enabled, cancellationToken).ConfigureAwait(false), cancellationToken));

    private async ValueTask<UserOperationResult> SetStartupRegistrationCoreAsync(bool enabled, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var startup = await _startup.ApplyAsync(enabled, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!startup.CanChange)
                return Fail("开机启动状态未更改", startup.StatusZhCn, startup.ErrorCode ?? "STARTUP_STATE_AUTHORITATIVE");
            if (startup.Enabled != enabled)
                return Fail("开机启动状态未更改", startup.StatusZhCn, startup.ErrorCode ?? "STARTUP_STATE_MISMATCH");

            await _settingsWriteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var settings = _settings.Load();
                if (settings.StartupEnabled != startup.Enabled)
                    _settings.Save(settings with { StartupEnabled = startup.Enabled });
            }
            finally { _settingsWriteGate.Release(); }
            return Ok(enabled ? "已启用开机自动启动" : "已关闭开机自动启动",
                enabled ? "AI Memory Agent 将在当前用户登录后静默运行，不会自动打开记忆馆。" : "已关闭当前用户的登录启动。");
        }
        catch (ProductGatewayException exception)
        {
            return Fail("开机启动设置未更改", exception.Message, exception.Code);
        }
    }

    public ValueTask<ProductHealthReport> GetHealthAsync(bool runDailyChecks = false, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () => await GetHealthCoreAsync(runDailyChecks, cancellationToken).ConfigureAwait(false), cancellationToken));

    private async Task<ProductHealthReport> GetHealthCoreAsync(bool runDailyChecks, CancellationToken cancellationToken)
    {
        var components = new List<ProductHealthComponent>();
        var maintenance = ReadMaintenance();
        var settings = _settings.Load();
        await AddSourceHealthAsync(components, settings, runDailyChecks, cancellationToken).ConfigureAwait(false);
        AddDirectoryHealth(components, "raw", "原始归档", _paths.RawRoot, ProductHealthLevel.Orange, "RAW_ARCHIVE_UNAVAILABLE");
        AddCanonicalHealth(components, runDailyChecks);
        var index = await Index.GetIndexStatusAsync(cancellationToken).ConfigureAwait(false);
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
        var startup = await _startup.QueryAsync(cancellationToken).ConfigureAwait(false);
        if (_settings.LastWarningZhCn is { } settingsWarning)
            components.Add(Component("settings", "整理设置", ProductHealthLevel.Yellow, "已使用安全默认值", "SETTINGS_INTEGRITY_FAILED", settingsWarning));
        else
            components.Add(Component("settings", "整理设置", ProductHealthLevel.Green, "配置有效", null, $"配置 schema v{settings.SchemaVersion} 已验证，重启后仍会保留。"));
        var startupMismatch = startup.State == StartupRegistrationState.Unknown || settings.StartupEnabled != startup.Enabled;
        var startupExplanation = startup.State switch
        {
            StartupRegistrationState.Unknown => "无法确认当前用户的登录启动状态。",
            StartupRegistrationState.DisabledByUser => "登录启动已由用户在系统设置中禁用。",
            StartupRegistrationState.DisabledByPolicy => "登录启动已由系统策略禁用。",
            StartupRegistrationState.EnabledByPolicy => "登录启动已由系统策略启用。",
            _ => settings.StartupEnabled ? "当前用户登录后应自动运行后台维护。" : "当前由用户选择不在登录时自动启动。"
        };
        components.Add(Component("startup", "开机启动",
            startupMismatch ? ProductHealthLevel.Yellow : ProductHealthLevel.Green,
            startup.StatusZhCn, startupMismatch ? startup.ErrorCode ?? (!startup.Registered && settings.StartupEnabled ? "STARTUP_MISSING" : "STARTUP_STATE_MISMATCH") : null,
            startupExplanation));
        AddDiskHealth(components);
        var vaultDiagnostics = runDailyChecks ? Vault.ReadSnapshot().Diagnostics : Index.VaultDiagnostics;
        var vaultIssue = vaultDiagnostics.FirstOrDefault(item => item.Code == "VAULT_PLACEHOLDER")
            ?? vaultDiagnostics.FirstOrDefault();
        components.Add(Component("vault", "长期记忆库", vaultIssue is null ? ProductHealthLevel.Green : ProductHealthLevel.Yellow,
            vaultIssue is null ? "可用" : $"{vaultDiagnostics.Count} 个文件需要注意", vaultIssue?.Code,
            vaultIssue?.Explanation ?? "长期记忆从当前记忆库读取。"));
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
            string? collectionError = null;
            var upgradePending = OpenAiCanonicalUpgradePending;
            var openAiBuilt = false;
            if (includeCollection || upgradePending)
            {
                var canonicalMissing = !Directory.Exists(Path.Combine(_paths.CanonicalRoot, "conversations"));
                foreach (var source in CollectionSources(_settings.Load()))
                {
                    try
                    {
                        var openAi = source.Key == "openai-local";
                        var rebuildForRules = openAi && upgradePending;
                        if (!includeCollection && !rebuildForRules) continue;
                        var directory = includeCollection ? source.Directory() : null;
                        var collect = Directory.Exists(directory);
                        if (!collect && !rebuildForRules) continue;
                        var markerName = openAi ? "openai" : source.Key;
                        var pendingPath = Path.Combine(_paths.ControlRoot, markerName + "-canonical-pending-v1");
                        var interrupted = File.Exists(pendingPath);
                        var rawChanged = false;
                        if (collect)
                        {
                            if (!interrupted) File.WriteAllText(pendingPath, "pending");
                            var summary = await CollectWithProgressAsync(source, directory!, cancellationToken).ConfigureAwait(false);
                            rawBytes += summary.RawBytesCommitted;
                            gaps += summary.UnresolvedGaps.Count;
                            rawChanged = summary.RawBytesCommitted > 0 || summary.ManifestsCreated > 0;
                        }
                        if ((rawChanged || interrupted || rebuildForRules
                                || (canonicalMissing && !_coordinatedSources.Contains(source.Key)))
                            && Directory.Exists(Path.Combine(_paths.RawRoot, "manifests")))
                        {
                            conversations += await BuildCanonicalWithProgressAsync(source, canonicalMissing, cancellationToken)
                                .ConfigureAwait(false);
                            openAiBuilt |= openAi;
                        }
                        File.Delete(pendingPath);
                        _coordinatedSources.Add(source.Key);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        collectionError ??= "SOURCE_COLLECTION_CANCELLED";
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        collectionError ??= CodeOf(exception, "SOURCE_COLLECTION_FAILED");
                    }
                }
            }

            if (!openAiBuilt && OpenAiCanonicalUpgradePending)
            {
                if (collectionError is not null)
                {
                    WriteMaintenance(new MaintenanceSnapshot(DateTime.UtcNow, gaps, rawBytes, conversations, collectionError));
                    return new MaintenanceCycleResult(false, 0, 0, gaps, collectionError);
                }
                // A new web-only archive can appear after the OpenAI source was checked.
                conversations += await BuildCanonicalWithProgressAsync(OpenAiCollectionSource(), false, cancellationToken).ConfigureAwait(false);
                openAiBuilt = true;
            }
            var canonicalVersion = CorpusChangeMarker.Read(_paths.ControlRoot, "canonical");
            var queued = 0;
            if (!UsesModel(_settings.Load()) && (!_extractionSourceCoordinated || _coordinatedExtractionVersion != canonicalVersion))
            {
                queued = ReconcileExtractionSource();
                _coordinatedExtractionVersion = canonicalVersion;
                _extractionSourceCoordinated = true;
            }
            var indexReady = await ReconcileChangedIndexAsync(cancellationToken).ConfigureAwait(false);
            if (openAiBuilt && indexReady && OpenAiCanonicalUpgradePending)
                DurableJson.WriteAtomic(OpenAiRuleVersionPath, OpenAiRawCanonicalAdapter.CanonicalRuleVersion);
            var processed = 0;
            if (runExtraction && !IsManualRunActive && !OpenAiCanonicalUpgradePending)
            {
                await _extractionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (!IsManualRunActive)
                    {
                        var settings = _settings.Load();
                        var useModel = UsesModel(settings);
                        var snapshot = _detector.Observe(useModel ? Volatile.Read(ref _modelPending) : _queue.OutstandingCount);
                        var plan = AdaptiveExtractionPlanner.Select(settings, snapshot);
                        var started = DateTime.UtcNow;
                        var cycle = new AutoExtractionProgressView(Guid.NewGuid().ToString("N"), "运行中",
                            true, started, started, Math.Max(1, plan.MaximumItems), 0,
                            0, 0, 0, 0, 0, 0, snapshot.PendingCount, snapshot.PendingCount, null, TimeSpan.Zero);
                        _autoProgress = cycle;
                        var progressBatch = Math.Clamp(plan.MaximumItems / 5, 1, 5);
                        try
                        {
                            void Report(ExtractionBatchResult partial) => _autoProgress = UpdateAutoProgress(cycle, partial, true);
                            var result = useModel
                                ? await RunAutomaticModelAsync(settings, plan.MaximumItems, Report, cancellationToken).ConfigureAwait(false)
                                : await _scheduler.RunAutoBatchDetailedAsync(plan.MaximumItems, progressBatch, Report, cancellationToken)
                                    .ConfigureAwait(false);
                            processed = result.DurableCompleted;
                            _autoProgress = UpdateAutoProgress(cycle, result, false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            _autoProgress = _autoProgress with { IsActive = false, StateZhCn = "已停止" };
                            throw;
                        }
                        catch (Exception exception)
                        {
                            _autoProgress = _autoProgress with { IsActive = false, StateZhCn = "未完成",
                                BlockedReason = CodeOf(exception, "AUTO_EXTRACTION_FAILED") };
                            throw;
                        }
                    }
                }
                finally { _extractionGate.Release(); }
                await ReconcileChangedIndexAsync(cancellationToken).ConfigureAwait(false);
            }

            WriteMaintenance(new MaintenanceSnapshot(DateTime.UtcNow, gaps, rawBytes, conversations, collectionError));
            return new MaintenanceCycleResult(collectionError is null, queued, processed, gaps, collectionError);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            WriteMaintenance(new MaintenanceSnapshot(DateTime.UtcNow, ReadMaintenance()?.UnresolvedGaps ?? 0, 0, 0, CodeOf(exception, "MAINTENANCE_FAILED")));
            return new MaintenanceCycleResult(false, 0, 0, 0, CodeOf(exception, "MAINTENANCE_FAILED"));
        }
        finally { _maintenanceGate.Release(); }
    }

    private (string? Canonical, string? Memory, string Vault) ReadIndexVersions(VaultMemoryStore vault) =>
        (CorpusChangeMarker.Read(_paths.ControlRoot, "canonical"),
            CorpusChangeMarker.Read(_paths.ControlRoot, "memory"), vault.ChangeStamp());

    private async ValueTask<bool> ReconcileChangedIndexAsync(CancellationToken cancellationToken)
    {
        var versions = ReadIndexVersions(Vault);
        if (_coordinatedIndexVersions == versions) return true;

        using var progress = BeginProgress("index-maintenance", "更新搜索索引", "正在准备对话和记忆清单。", cancellationToken);
        try
        {
            await ReconcileIndexAsync(progress.Token, (processed, total) => ReportIndexProgress(progress, processed, total))
                .ConfigureAwait(false);
            _coordinatedIndexVersions = versions;
            progress.Result = "搜索索引已更新。";
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && progress.Token.IsCancellationRequested)
        { return false; }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            progress.Result = $"搜索索引未更新（{CodeOf(exception, "INDEX_UPDATE_FAILED")}）。";
            throw;
        }
    }

    private async Task<RawCollectionSummary> CollectWithProgressAsync(CollectionSource source, string directory, CancellationToken cancellationToken)
    {
        using var progress = BeginProgress("collect-" + source.Key, "收录 " + source.DisplayName, "正在列出待处理的文件。", cancellationToken);
        try
        {
            var showSkipped = source.Key == "openai-local";
            var result = await Task.Run(() => source.Collect(directory,
                (processed, total, skipped) => progress.Report(
                    $"已处理 {processed:N0} 个文件，共 {total:N0} 个。"
                    + (showSkipped ? $"已跳过 {skipped:N0} 个内部会话。" : ""), processed, total),
                progress.Token), progress.Token).ConfigureAwait(false);
            progress.Token.ThrowIfCancellationRequested();
            progress.Result = $"已处理 {result.SourceFilesObserved:N0} 个文件。";
            if (showSkipped) progress.Result += $"已跳过 {result.InternalSessionsSkipped:N0} 个内部会话。";
            if (result.UnresolvedGaps.Count > 0) progress.Result += $"其中 {result.UnresolvedGaps.Count:N0} 项需要重试。";
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            progress.Result = $"收录未完成（{CodeOf(exception, "SOURCE_COLLECTION_FAILED")}）。";
            throw;
        }
    }

    private async Task<int> BuildCanonicalWithProgressAsync(CollectionSource source, bool firstBuild, CancellationToken cancellationToken)
    {
        var name = firstBuild ? "首次数据升级" : "重建标准对话";
        using var progress = BeginProgress("canonical-" + source.Key, $"{name} · {source.DisplayName}",
            "正在读取只读归档。", cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                var build = source.Build((processed, total) =>
                    progress.Report($"已读取 {processed:N0} 份归档来源，共 {total:N0} 份。", processed, total), progress.Token);
                new CanonicalWriter(_paths.CanonicalRoot, controlRoot: _paths.ControlRoot)
                    .WriteAll(build.Items, build.RawSnapshotId, (processed, total) =>
                        progress.Report($"已处理 {processed:N0} 个对话，共 {total:N0} 个。", processed, total), progress.Token);
                progress.Token.ThrowIfCancellationRequested();
                progress.Result = $"已完成 {build.Conversations:N0} 个标准对话的重建。";
                return build.Conversations;
            }, progress.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            progress.Result = $"标准对话未完成重建（{CodeOf(exception, "CANONICAL_BUILD_FAILED")}）。";
            throw;
        }
    }

    private CollectionSource OpenAiCollectionSource() =>
        new("openai-local", SourceLabels.DisplayName("openai-local"),
            () => new CodexHomeDiscovery().Discover(_codexHome).ResolvedPath,
            (directory, report, token) => new OpenAiRawCollector(_paths.RawRoot).ReconcileAllWithProgress(directory, report, token),
            (report, token) => new OpenAiRawCanonicalAdapter(_paths.RawRoot).Build(report, token));

    private CollectionSource[] CollectionSources(ProductSettings settings) =>
    [
        OpenAiCollectionSource(),
        new("web-export", SourceLabels.DisplayName("web-export"),
            () => settings.WebExportDirectory,
            (directory, report, token) => new WebExportRawCollector(_paths.RawRoot)
                .ReconcileAll(directory, (processed, total) => report(processed, total, 0), token),
            (report, token) => new WebExportCanonicalAdapter(_paths.RawRoot).Build(report, token))
    ];

    public ValueTask<IReadOnlyList<ProductHealthComponent>> GetSourceCoverageAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(() => ReadSourceCoverageAsync(_settings.Load(), cancellationToken), cancellationToken));

    private async Task<IReadOnlyList<ProductHealthComponent>> ReadSourceCoverageAsync(ProductSettings settings, CancellationToken cancellationToken)
    {
        var indexed = (await Index.GetIndexedConversationSourcesAsync(cancellationToken).ConfigureAwait(false))
            .Select(SourceLabels.CollectionKey).ToHashSet(StringComparer.Ordinal);
        var components = new List<ProductHealthComponent>();
        foreach (var source in CollectionSources(settings))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = "source-" + source.Key;
            var explanation = source.Key == "web-export"
                ? "仅收录已导出的可见对话，不代表完整的网页平台历史。"
                : "仅收录本地 Work / Codex 对话。";
            try
            {
                var directory = source.Directory();
                var status = string.IsNullOrWhiteSpace(directory) ? "未配置"
                    : !Directory.Exists(directory) ? "目录不存在"
                    : indexed.Contains(source.Key) ? "已收录" : "待收录";
                components.Add(Component(key, source.DisplayName, ProductHealthLevel.Green, status, null, explanation));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                components.Add(Component(key, source.DisplayName, ProductHealthLevel.Orange, "来源不可用", "SOURCE_DISCOVERY_FAILED", explanation));
            }
        }
        return components;
    }

    private sealed record CollectionSource(string Key, string DisplayName, Func<string?> Directory,
        Func<string, Action<int, int, int>, CancellationToken, RawCollectionSummary> Collect,
        Func<Action<int, int>, CancellationToken, CanonicalBuildResult> Build);

    private async Task AddSourceHealthAsync(List<ProductHealthComponent> components, ProductSettings settings, bool deep,
        CancellationToken cancellationToken)
    {
        components.AddRange(await ReadSourceCoverageAsync(settings, cancellationToken).ConfigureAwait(false));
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
            try { await ReconcileIndexAsync(CancellationToken.None).ConfigureAwait(false); }
            catch { }
        });
    }
    private bool IsDiskCriticallyLow()
    {
        try { return new DriveInfo(Path.GetPathRoot(_paths.DataRoot)!).AvailableFreeSpace < 256L * 1024 * 1024; }
        catch { return false; }
    }

    private AutoExtractionProgressView UpdateAutoProgress(
        AutoExtractionProgressView cycle, ExtractionBatchResult batch, bool active)
    {
        var now = DateTime.UtcNow;
        var previous = _autoProgress;
        var state = active ? "运行中" : batch.Failed > 0 ? "未完成" : batch.BlockedReason is null ? "已完成" : "已暂停";
        return cycle with
        {
            IsActive = active, StateZhCn = state, UpdatedUtc = now, Elapsed = now - cycle.StartedUtc,
            CurrentBatch = batch.Scanned > 0 ? 1 : 0, Scanned = batch.Scanned, CandidateCreated = batch.CandidateCreated,
            MemoryUpdated = batch.MemoryUpdated, Omitted = batch.Omitted, Failed = batch.Failed,
            DurableCompleted = batch.DurableCompleted, PendingAfter = batch.PendingAfter, BlockedReason = batch.BlockedReason,
            LastProgressAt = batch.DurableCompleted > (previous?.DurableCompleted ?? 0) ? now : previous?.LastProgressAt,
            Obsolete = batch.Obsolete, FailureDetail = ToFailureView(batch.FailureDetail)
        };
    }

    private static ExtractionBatchView ToView(ExtractionBatchResult value) => new(
        value.PendingBefore, value.Eligible, value.Leased, value.Scanned, value.CandidateCreated,
        value.MemoryUpdated, value.Omitted, value.Failed, value.Obsolete, value.PendingAfter, value.BlockedReason, value.Completed,
        ToFailureView(value.FailureDetail));
    private static ProductHealthLevel IndexLagLevel(TimeSpan? lag) => lag is { TotalHours: > 1 } ? ProductHealthLevel.Orange : lag is { TotalMinutes: > 10 } ? ProductHealthLevel.Yellow : ProductHealthLevel.Green;
    private static ProductHealthComponent Component(string key, string name, ProductHealthLevel level, string status, string? code, string explanation) => new(key, name, level, status, code, explanation);
    private static UserOperationResult Ok(string title, string explanation) => new(true, title, explanation, null);
    private static UserOperationResult Fail(string title, string explanation, string code) => new(false, title, explanation, code);
    private static string CodeOf(Exception exception, string fallback) => exception switch { ProductGatewayException value => value.Code, SearchIndexException value => value.Code, ExtractionSourceException value => value.Code, ExtractionOperationException value => value.Code, MemoryDomainException value => value.Code, _ => fallback };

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
        _lastMaintenance = value;
    }
    private sealed record MaintenanceSnapshot(DateTime CheckedUtc, int UnresolvedGaps, long RawBytesCommitted, int CanonicalConversations, string? ErrorCode = null);
}

public sealed record MaintenanceCycleResult(bool Succeeded, int Queued, int Processed, int UnresolvedGaps, string? ErrorCode);
