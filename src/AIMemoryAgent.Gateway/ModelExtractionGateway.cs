using System.Security.Cryptography;
using AIMemoryAgent.Access;
using AIMemoryAgent.Extraction;
using AIMemoryAgent.MemoryCore;

namespace AIMemoryAgent.Gateway;

public sealed partial class AIMemoryLibraryGateway
{
    private const int EstimatedOutputTokensPerSegment = 300;
    private const int MinimumCachedPrefixTokens = 1024;
    private static readonly HttpClient ModelClient = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private readonly ModelCostLedger _modelLedger;
    private readonly ModelPromptRules? _modelPromptRules;
    private CancellationTokenSource? _modelAutoCancellation;
    private volatile string? _modelNotice;
    private volatile ModelPause? _modelPause;
    private volatile ModelRunProgress? _modelRunProgress;
    private int _modelPending;
    private int _modelCredentialRevision;
    internal Uri ModelCloudEndpoint { get; set; } = new("https://api.openai.com/v1/responses");

    private sealed record ModelPause(string Code, string Month);

    public ValueTask<string?> GetModelPromptRulesVersionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_modelPromptRules?.Version);
    }

    private string ModelInstructions(ModelExtractionOptions options) => options.UseInstalledPonytail && _modelPromptRules is { } rules
        ? ModelSegments.Instructions + "\n\n以下规则用于保持回答精简。仍须遵守上述 JSON 结构。\n" + rules.Text
        : ModelSegments.Instructions;

    private bool UsesModel(ProductSettings settings)
    {
        var options = settings.ModelExtraction;
        return options is { Enabled: true } && options.Provider switch
        {
            MemoryExtractionProvider.OpenAi => File.Exists(_modelSecret.Path),
            MemoryExtractionProvider.Local => !string.IsNullOrWhiteSpace(options.LocalModel),
            _ => false
        };
    }

    private ModelProgressStore OpenModelProgress() => new(_paths.ControlRoot, Vault.Root);

    private int PendingModelConversations(ModelProgress progress, IReadOnlyList<ModelConversationInfo> conversations,
        CancellationToken cancellationToken)
    {
        var count = 0;
        foreach (var info in conversations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (progress.For(info.Id) is not { LastMessageId: not null } cursor) { count++; continue; }
            var dialogue = _source.ReadModelConversation(info.Id);
            if (ModelSegments.NextIndex(dialogue, cursor) < dialogue.Messages.Count) count++;
        }
        return count;
    }

    private int CountModelPending(CancellationToken cancellationToken) =>
        PendingModelConversations(OpenModelProgress().Load(), _source.ListModelConversations(), cancellationToken);

    public ValueTask<ModelExtractionStatus> GetModelExtractionStatusAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(() =>
        {
            var options = _settings.Load().ModelExtraction ?? new();
            var selected = options.Provider switch
            {
                MemoryExtractionProvider.OpenAi => "OpenAI",
                MemoryExtractionProvider.Local => "本地模型",
                _ => "规则提取"
            };
            var budget = _modelLedger.Read(options.MonthlyLimit);
            if (OpenAiCanonicalUpgradePending)
                return new ModelExtractionStatus(selected, budget.Month, budget.Spent, budget.Remaining,
                    0, 0, [], [], CanonicalUpgradePendingMessage, CanonicalUpgradePendingCode);
            var notice = budget.ErrorCode ?? _modelNotice;
            var store = OpenModelProgress();
            try
            {
                var progress = store.Load();
                var conversations = _source.ListModelConversations();
                var pending = PendingModelConversations(progress, conversations, cancellationToken);
                var skipped = progress.Skipped.Select(item => $"对话 {item.ConversationId} 第 {item.Segment} 段连续失败，已跳过。").ToArray();
                var suggestions = Array.Empty<string>();
                var vaultSnapshot = Vault.ReadAll();
                var defensiveWording = vaultSnapshot.Count(memory => memory.Current.Origin == MemoryRevisionOrigin.Model
                    && ModelExtractionRun.HasDefensiveWording(memory.Current.Statement));
                if (progress.Suggestions.Length > 0)
                {
                    var memories = vaultSnapshot.ToDictionary(memory => memory.MemoryId, StringComparer.Ordinal);
                    suggestions = progress.Suggestions.Where(item => memories.ContainsKey(item.MemoryId) && memories.ContainsKey(item.ReplacementId))
                        .Select(item => $"模型建议用「{memories[item.ReplacementId].Current.Statement}」取代「{memories[item.MemoryId].Current.Statement}」。")
                        .ToArray();
                }
                if (UsesModel(_settings.Load())) Volatile.Write(ref _modelPending, pending);
                return new ModelExtractionStatus(selected, budget.Month, budget.Spent, budget.Remaining,
                    conversations.Count - pending, pending, skipped, suggestions,
                    notice is null ? null : ExplainModelCode(notice), notice, defensiveWording);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.Json.JsonException)
            {
                return new ModelExtractionStatus(selected, budget.Month, budget.Spent, budget.Remaining, 0, 0, [], [],
                    "无法读取本机的模型提炼进度或标准对话。", budget.ErrorCode ?? "MODEL_PROGRESS_UNAVAILABLE");
            }
        }, cancellationToken));

    public ValueTask<ModelExtractionEstimate> EstimateModelExtractionAsync(ModelExtractionOptions? options = null,
        CancellationToken cancellationToken = default, string? vaultRoot = null, IProgress<ModelEstimateProgress>? progress = null) =>
        new(Task.Run(async () =>
        {
            RequireCurrentCanonicalRules();
            var selected = ProductSettingsStore.ValidateModelOptions(options ?? _settings.Load().ModelExtraction ?? new());
            var instructions = ModelInstructions(selected);
            var fixedPrefixTokens = ModelSegments.Estimate(instructions);
            var current = _vaultIndex;
            var vault = vaultRoot is null ? current.Vault : CreateVault(VaultPaths.Resolve(_paths.DataRoot, vaultRoot));
            var run = new ModelExtractionRun(new MemoryEngine(vault), current.Index.RecallMemoryIdsAsync, instructions);
            var savedProgress = new ModelProgressStore(_paths.ControlRoot, vault.Root).Load();
            var count = 0;
            var segments = 0;
            long input = 0;
            var reservation = 0m;
            var estimatedActual = 0m;
            var estimatedOutput = Math.Min(EstimatedOutputTokensPerSegment, selected.MaximumOutputTokens);
            var local = selected.Provider == MemoryExtractionProvider.Local;
            var dialogues = _source.ListModelConversations();
            var scanned = 0;
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new ModelEstimateProgress(0, dialogues.Count));
            foreach (var info in dialogues)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dialogue = _source.ReadModelConversation(info.Id);
                var cursor = savedProgress.For(info.Id);
                if (ModelSegments.NextIndex(dialogue, cursor) == dialogue.Messages.Count)
                {
                    progress?.Report(new ModelEstimateProgress(++scanned, dialogues.Count));
                    continue;
                }
                count++;
                while (ModelSegments.Next(dialogue, cursor, local ? selected.LocalSegmentTokens : selected.OpenAiSegmentTokens, instructions) is { } segment)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    cursor = new ModelCursor(segment.LastNew.Evidence.MessageId, ModelSegments.PrefixHash(dialogue, segment.End), 0, null);
                    if (segment.Skip) continue;
                    var prepared = await run.PrepareAsync(segment, cancellationToken).ConfigureAwait(false);
                    input += prepared.Prompt.EstimatedInputTokens;
                    segments++;
                    if (!local)
                    {
                        reservation += ModelCostLedger.EstimateCost(prepared.Prompt, selected.MaximumOutputTokens, selected.EffectivePrices);
                        var cachedInput = segments > 1 && fixedPrefixTokens >= MinimumCachedPrefixTokens ? fixedPrefixTokens : 0;
                        estimatedActual += ModelCostLedger.Cost(new ModelUsage(prepared.Prompt.EstimatedInputTokens, cachedInput, estimatedOutput),
                            selected.EffectivePrices);
                    }
                }
                progress?.Report(new ModelEstimateProgress(++scanned, dialogues.Count));
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new ModelExtractionEstimate(count, segments, input, (long)segments * selected.MaximumOutputTokens,
                reservation, (long)segments * estimatedOutput, estimatedActual);
        }, cancellationToken));

    public ValueTask<UserOperationResult> TestModelConnectionAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(async () =>
        {
            var options = _settings.Load().ModelExtraction ?? new();
            if (options.Provider == MemoryExtractionProvider.Rules)
                return Ok("规则提取可用", "规则提取在本机运行。");
            var model = PrimaryModel(options, out var error);
            if (model is null) return Fail("连接测试未完成", ExplainModelCode(error!), error!);
            var reply = await model.CompleteAsync(new ModelPrompt(ModelInstructions(options),
                "这是连接测试。请返回空的新建和过时列表。"), cancellationToken).ConfigureAwait(false);
            if (reply.Kind != ModelReplyKind.Completed || !IsModelTestReply(reply.Output))
            {
                var code = reply.Code ?? "MODEL_FORMAT";
                RememberModelIssue(code, options);
                return Fail("连接测试未完成", ExplainModelCode(code), code);
            }
            ClearModelBlock();
            return Ok("模型连接可用", "模型已按要求返回结构化结果。");
        }, cancellationToken));

    private static bool IsModelTestReply(string? output)
    {
        if (output is null) return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(output);
            return ModelHttp.Property(document.RootElement, "new").ValueKind == System.Text.Json.JsonValueKind.Array
                && ModelHttp.Property(document.RootElement, "old").ValueKind == System.Text.Json.JsonValueKind.Array;
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    private IMemoryModel? PrimaryModel(ModelExtractionOptions options, out string? error, Action<decimal>? onSettled = null)
    {
        error = null;
        if (options.Provider == MemoryExtractionProvider.Local)
        {
            if (!string.IsNullOrWhiteSpace(options.LocalModel)) return LocalModel(options);
            error = "MODEL_LOCAL_NOT_CONFIGURED";
            return null;
        }
        try
        {
            if (!VaultPaths.Overlaps(Vault.Root, _modelSecret.Path) && _modelSecret.Read() is { Length: > 0 } key)
            {
                var adapter = new OpenAiResponsesAdapter(ModelClient, ModelCloudEndpoint, options.OpenAiModel,
                    options.ReasoningEffort, options.MaximumOutputTokens);
                return ModelCalls.Cloud(_modelLedger, adapter, key, options.MaximumOutputTokens, options.EffectivePrices,
                    options.MonthlyLimit, onSettled: onSettled);
            }
            error = "MODEL_KEY_MISSING";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        { error = "MODEL_KEY_UNAVAILABLE"; }
        return null;
    }

    private static IMemoryModel LocalModel(ModelExtractionOptions options, Func<bool>? allow = null) =>
        ModelCalls.Local(new LocalChatAdapter(ModelClient, new Uri(new Uri(options.LocalAddress), "/v1/chat/completions"),
            options.LocalModel, options.MaximumOutputTokens), allow);

    private bool CanUseLocalFallback(ProductSettings settings)
    {
        var snapshot = _detector.Observe(1);
        return snapshot.UserIdleSourceAvailable && !snapshot.UserActive && snapshot.WorkloadTags.Count == 0
            && snapshot.CpuUtilization < settings.CpuStartThresholdPercent
            && snapshot.AvailableRamBytes >= settings.MinimumAvailableMemoryGb * 1073741824.0
            && snapshot.MemoryPressurePercent < settings.MaximumMemoryPressurePercent;
    }

    private async Task<ExtractionBatchResult> RunAutomaticModelAsync(ProductSettings settings, int maximumSegments,
        Action<ExtractionBatchResult> report, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_manualRunGate) _modelAutoCancellation = linked;
        try { return await RunModelBatchAsync(settings, false, maximumSegments, null, report, linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && linked.IsCancellationRequested)
        { return new ExtractionBatchResult(0, 0, 0, 0, 0, 0, 0, 0, 0, Volatile.Read(ref _modelPending), "EXTRACTION_CANCELLED"); }
        finally { lock (_manualRunGate) _modelAutoCancellation = null; }
    }

    private async Task<ExtractionBatchResult> RunModelBatchAsync(ProductSettings settings, bool manual, int maximumSegments,
        int? initialPending, Action<ExtractionBatchResult> report, CancellationToken cancellationToken)
    {
        try { return await RunModelBatchCoreAsync(settings, manual, maximumSegments, initialPending, report, cancellationToken).ConfigureAwait(false); }
        finally { _modelRunProgress = null; }
    }

    private async Task<ExtractionBatchResult> RunModelBatchCoreAsync(ProductSettings settings, bool manual, int maximumSegments,
        int? initialPending, Action<ExtractionBatchResult> report, CancellationToken cancellationToken)
    {
        var options = settings.ModelExtraction!;
        var store = OpenModelProgress();
        var state = store.Load();
        var dialogues = _source.ListModelConversations();
        var pending = initialPending ?? PendingModelConversations(state, dialogues, cancellationToken);
        Volatile.Write(ref _modelPending, pending);
        var primaryLocal = options.Provider == MemoryExtractionProvider.Local;
        var attempted = 0;
        var created = 0;
        var updated = 0;
        var omitted = 0;
        var failed = 0;
        var completed = 0;
        var remaining = pending;
        ExtractionBatchResult Result(string? code = null) => new(pending, maximumSegments, attempted, attempted,
            created, updated, omitted, failed, completed, remaining, code);
        if (pending == 0) return Result();
        if (!manual)
        {
            if (_control.Load().UserMode != ExtractionUserMode.Auto) return Result("EXTRACTION_PAUSED");
            var decision = _policy.Evaluate(_detector.Observe(pending));
            if (!decision.MayRun) return Result(decision.ErrorCode);
        }
        if (!primaryLocal && _modelPause is { } pause && pause.Month == _modelLedger.Read(options.MonthlyLimit).Month)
            return Result(pause.Code);

        var credentialRevision = Volatile.Read(ref _modelCredentialRevision);
        var spent = 0m;
        var total = 0;
        void PublishProgress() => _modelRunProgress = new ModelRunProgress(manual, attempted, Math.Max(total, attempted), spent);
        var model = PrimaryModel(options, out var configurationError, charge =>
        {
            spent += charge;
            PublishProgress();
        });
        if (model is null)
        {
            RememberModelIssue(configurationError!, options);
            return Result(configurationError);
        }
        var fallback = !primaryLocal && options.AtLimit == ModelBudgetAction.UseLocal && !string.IsNullOrWhiteSpace(options.LocalModel)
            ? LocalModel(options, () => CanUseLocalFallback(settings)) : null;
        var instructions = ModelInstructions(options);
        var limit = primaryLocal ? options.LocalSegmentTokens : options.OpenAiSegmentTokens;
        if (!ModelSegments.FitsPrompt(instructions, limit))
        {
            RememberModelIssue("MODEL_PROMPT_TOO_LARGE", options);
            return Result("MODEL_PROMPT_TOO_LARGE");
        }
        var run = new ModelExtractionRun(new MemoryEngine(Vault), Index.RecallMemoryIdsAsync, instructions);
        var planned = new int[dialogues.Count];
        var plannedThrough = 0;
        var remainingPlan = 0;

        int CountFrom(ModelConversation dialogue, int start, int maximum)
        {
            var count = 0;
            while (count < maximum && ModelSegments.NextAt(dialogue, start, limit, instructions) is { } segment)
            {
                cancellationToken.ThrowIfCancellationRequested();
                start = segment.End;
                count++;
            }
            return count;
        }

        void ExtendPlan()
        {
            while (plannedThrough < dialogues.Count && attempted + remainingPlan < maximumSegments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ModelConversation dialogue;
                try { dialogue = _source.ReadModelConversation(dialogues[plannedThrough].Id); }
                // Execution still handles an unreadable conversation in its original order.
                catch (Exception exception) when (exception is IOException or InvalidDataException) { break; }
                var start = ModelSegments.NextIndex(dialogue, state.For(dialogue.Info.Id));
                var count = CountFrom(dialogue, start, maximumSegments - attempted - remainingPlan);
                planned[plannedThrough++] = count;
                remainingPlan += count;
            }
            total = Math.Min(maximumSegments, attempted + remainingPlan);
        }

        PublishProgress();
        ExtendPlan();
        for (var index = 0; index < dialogues.Count; index++)
        {
            if (attempted >= maximumSegments) break;
            cancellationToken.ThrowIfCancellationRequested();
            var dialogue = _source.ReadModelConversation(dialogues[index].Id);
            while (attempted < maximumSegments && ModelSegments.Next(dialogue, state.For(dialogue.Info.Id), limit, instructions) is { } segment)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_settings.Load().ModelExtraction != options || credentialRevision != Volatile.Read(ref _modelCredentialRevision))
                    return Result("MODEL_SETTINGS_CHANGED");
                if (!manual)
                {
                    if (_control.Load().UserMode != ExtractionUserMode.Auto) return Result("EXTRACTION_PAUSED");
                    var decision = _policy.EvaluateWhileRunning(_detector.Observe(remaining));
                    if (!decision.MayRun) return Result(decision.ErrorCode);
                    if (primaryLocal && !CanUseLocalFallback(settings)) return Result("MODEL_LOCAL_RESOURCE_WAIT");
                }
                if (IsDiskCriticallyLow()) return Result("DISK_SPACE_LOW");
                attempted++;
                if (planned[index] > 0)
                {
                    planned[index]--;
                    remainingPlan--;
                }
                var plannedEnd = segment.End;
                var conversationId = dialogue.Info.Id;
                ModelSkippedSegment? skipped = null;
                IReadOnlyList<ModelReplacementSuggestion> suggestions = [];
                PublishProgress();
                if (segment.Skip)
                {
                    omitted++;
                    state.AdvanceCursor(segment);
                }
                else
                {
                    var prepared = await run.PrepareAsync(segment, cancellationToken).ConfigureAwait(false);
                    var (used, reply) = await ModelCalls.CompleteAsync(model, prepared, fallback,
                        token => run.PrepareAsync(ModelSegments.Next(dialogue, state.For(dialogue.Info.Id), options.LocalSegmentTokens, instructions)!, token),
                        () => CanUseLocalFallback(settings) && ModelSegments.FitsPrompt(instructions, options.LocalSegmentTokens),
                        cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    segment = used.Segment;
                    if (reply.Kind is ModelReplyKind.RetryLater or ModelReplyKind.Paused)
                    {
                        RememberModelIssue(reply.Code ?? "MODEL_TEMPORARY", options);
                        return Result(reply.Code ?? "MODEL_TEMPORARY");
                    }

                    var applied = reply.Kind == ModelReplyKind.Completed && reply.Output is not null
                        ? run.Apply(used, reply.Output) : null;
                    if (applied is null)
                    {
                        skipped = state.RecordContentFailure(segment);
                        failed++;
                        _modelNotice = reply.Code ?? "MODEL_FORMAT";
                        if (skipped is null)
                        {
                            store.SaveConversation(conversationId, state.For(conversationId)!, null, []);
                            remainingPlan -= planned[index];
                            planned[index] = 0;
                            ExtendPlan();
                            report(Result());
                            break;
                        }
                        omitted++;
                    }
                    else
                    {
                        created += applied.Candidates;
                        updated += applied.Superseded;
                        state.AdvanceCursor(segment);
                        suggestions = applied.Suggestions;
                        if (segment.Skip) omitted++;
                        _modelNotice = !primaryLocal && used != prepared ? "MODEL_LOCAL_FALLBACK" : null;
                    }
                }
                store.SaveConversation(conversationId, state.For(conversationId)!, skipped, suggestions);
                if (segment.End != plannedEnd)
                {
                    var left = CountFrom(dialogue, segment.End, maximumSegments - attempted);
                    remainingPlan += left - planned[index];
                    planned[index] = left;
                    ExtendPlan();
                }
                completed++;
                if (segment.End == dialogue.Messages.Count) remaining = Math.Max(0, remaining - 1);
                Volatile.Write(ref _modelPending, remaining);
                report(Result());
            }
        }
        return Result();
    }

    private void ClearModelBlock()
    {
        _modelNotice = null;
        _modelPause = null;
    }

    private void RememberModelIssue(string code, ModelExtractionOptions options)
    {
        _modelNotice = code;
        if (code is "MODEL_QUOTA" or "MODEL_KEY_REJECTED" or "MODEL_REQUEST_REJECTED")
            _modelPause = new ModelPause(code, _modelLedger.Read(options.MonthlyLimit).Month);
    }

    private static string ExplainModelCode(string code) => code switch
    {
        "MODEL_BUDGET" => "本机本月的额度不足以发送下一段，模型提炼已等待。",
        "MODEL_LEDGER_BUSY" => "另一个进程正在使用花费账本，请稍后重试。",
        "MODEL_LEDGER_INVALID" => "本机的花费账本无法校验，已停止云端请求。",
        "MODEL_KEY_REJECTED" or "MODEL_KEY_UNAVAILABLE" or "MODEL_KEY_MISSING" => "OpenAI 密钥不可用，请到设置页检查或重新填写。",
        "MODEL_QUOTA" => "OpenAI 报告项目额度或余额不足，已暂停模型提炼。",
        "MODEL_LOCAL_RESOURCE_WAIT" => "当前有人使用电脑或本机负载较高，正在等待本地模型的运行条件。",
        "MODEL_LOCAL_FALLBACK" => "已达到本机云端额度，当前改用本地模型，会占用本机显卡和算力。",
        "MODEL_PROMPT_TOO_LARGE" => "固定提示超过段上限，请调高段上限或关闭 Ponytail 提示。",
        "MODEL_SETTINGS_CHANGED" => "模型设置已变化，本轮已在安全边界停止。",
        "MODEL_LOCAL_NOT_CONFIGURED" => "请先填写并保存本地模型名称及地址。",
        "MODEL_REFUSAL" => "模型拒绝了这一段的提炼请求。",
        "MODEL_FORMAT" or "MODEL_INCOMPLETE" => "模型没有返回完整的提炼结果。",
        "MODEL_NETWORK" or "MODEL_TEMPORARY" or "MODEL_TIMEOUT" => "模型服务暂时无法连接或响应，内容会保留待重试。",
        _ => "模型服务没有接受请求，请检查提供方与模型设置。"
    };
}
