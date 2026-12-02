using AIMemoryAgent.Access;
using AIMemoryAgent.Extraction;
using AIMemoryAgent.MemoryCore;

namespace AIMemoryAgent.Gateway;

public sealed partial class AIMemoryLibraryGateway
{
    private const int MergeTopConversations = 15;
    private readonly SemaphoreSlim _reviewGate = new(1, 1);
    private string ReviewUndoPath => Path.Combine(_paths.ControlRoot, "candidate-review-undo-v1.json");

    private sealed record ReviewUndoEntry(string MemoryId, MemoryStatus? Previous);
    private sealed record ReviewUndoJournal(string VaultRoot, string Description, DateTime CreatedUtc, ReviewUndoEntry[] Entries);

    public ValueTask<IReadOnlyList<CandidateGroupView>> GetCandidateGroupsAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run<IReadOnlyList<CandidateGroupView>>(() => Vault.ReadAll()
            .Where(memory => memory.Current.Status == MemoryStatus.Candidate)
            .GroupBy(ModelCandidateMerge.ConversationOf, StringComparer.Ordinal)
            .Select(group =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = group.Select(memory => memory.Current.Source).FirstOrDefault(item => item.Title.Length > 0)
                    ?? group.First().Current.Source;
                return new CandidateGroupView(group.Key, source.Source, SourceLabels.DisplayName(source.Source),
                    source.Title.Length > 0 ? source.Title : "（无标题对话）", group.Count(),
                    group.Count(ModelCandidateMerge.IsEligible), group.Max(memory => memory.Current.CreatedUtc));
            })
            .OrderByDescending(group => group.Count).ThenBy(group => group.ConversationId, StringComparer.Ordinal)
            .ToArray(), cancellationToken));

    public ValueTask<IReadOnlyList<CandidateItemView>> GetCandidatesAsync(string conversationId, CancellationToken cancellationToken = default) =>
        new(Task.Run<IReadOnlyList<CandidateItemView>>(() => CandidatesOf(conversationId)
            .Select(memory => new CandidateItemView(memory.MemoryId, KindText(memory.Kind), memory.Current.Statement,
                OriginText(memory.Current.Origin), memory.Revisions[0].CreatedUtc, memory.HasManualRevision))
            .ToArray(), cancellationToken));

    private IEnumerable<VaultMemory> CandidatesOf(string conversationId) => Vault.ReadAll()
        .Where(memory => memory.Current.Status == MemoryStatus.Candidate && ModelCandidateMerge.ConversationOf(memory) == conversationId)
        .OrderBy(memory => memory.Revisions[0].CreatedUtc).ThenBy(memory => memory.MemoryId, StringComparer.Ordinal);

    public ValueTask<UserOperationResult> ReviewCandidatesAsync(CandidateReviewRequest request,
        IProgress<CandidateWorkProgress>? progress = null, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () =>
        {
            await _reviewGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var conversations = (request.ConversationIds ?? []).ToHashSet(StringComparer.Ordinal);
                var requested = (request.MemoryIds ?? []).ToHashSet(StringComparer.Ordinal);
                var targets = Vault.ReadAll().Where(memory => memory.Current.Status == MemoryStatus.Candidate
                        && (requested.Contains(memory.MemoryId) || conversations.Contains(ModelCandidateMerge.ConversationOf(memory))))
                    .Select(memory => memory.MemoryId).ToArray();
                var confirm = request.Action == CandidateReviewAction.Confirm;
                var verb = confirm ? "确认" : "拒绝";
                if (targets.Length == 0) return Fail($"没有可{verb}的候选", "所选记忆已不是候选状态，请刷新列表。", "REVIEW_NOTHING_TO_DO");

                var engine = new MemoryEngine(Vault, _vaultClock);
                var done = new List<ReviewUndoEntry>(targets.Length);
                var cancelled = false;
                progress?.Report(new(0, targets.Length));
                try
                {
                    foreach (var id in targets)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (confirm) engine.Activate(id); else engine.Reject(id);
                        done.Add(new(id, MemoryStatus.Candidate));
                        progress?.Report(new(done.Count, targets.Length));
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { cancelled = true; }
                SaveUndo($"{verb} {done.Count:N0} 条候选", done);
                var summary = $"已{verb} {done.Count:N0} 条候选" + (cancelled ? $"，其余 {targets.Length - done.Count:N0} 条未处理。" : "。");
                return cancelled ? Fail($"{verb}已取消", summary + "可以撤销已完成的部分。", "REVIEW_CANCELLED")
                    : Ok($"{verb}完成", summary + "如有误操作，可以撤销这一次。");
            }
            catch (Exception exception) when (exception is MemoryDomainException or IOException or UnauthorizedAccessException)
            {
                return Fail("审核未完成", exception.Message, CodeOf(exception, "REVIEW_FAILED"));
            }
            finally { _reviewGate.Release(); }
        }, CancellationToken.None));

    public ValueTask<UserOperationResult> EditMemoryStatementAsync(string memoryId, string statement,
        CancellationToken cancellationToken = default) =>
        new(Task.Run(async () =>
        {
            statement = statement.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            if (statement.Length == 0) return Fail("陈述未保存", "陈述不能为空。", "MEMORY_EMPTY_STATEMENT");
            await _reviewGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var engine = new MemoryEngine(Vault, _vaultClock);
                var current = Vault.ReadMemory(memoryId)
                    ?? throw new MemoryDomainException("MEMORY_NOT_FOUND", "这条记忆已不存在，请刷新列表。");
                if (current.Current.Status == MemoryStatus.Superseded)
                    return Fail("陈述未保存", "这条记忆已被取代，请刷新列表。", "MEMORY_SUPERSEDED");
                if (current.Current.Statement == statement) return Ok("陈述未变化", "内容与原来相同，没有写入新修订。");
                engine.ApplyManualOverride(memoryId, statement, current.Current.Status);
                return Ok("陈述已保存", "已写入一条人工修订，之后模型不会再改动这条记忆。");
            }
            catch (Exception exception) when (exception is MemoryDomainException or IOException or UnauthorizedAccessException)
            {
                return Fail("陈述未保存", exception.Message, CodeOf(exception, "MEMORY_EDIT_FAILED"));
            }
            finally { _reviewGate.Release(); }
        }, cancellationToken));

    public ValueTask<CandidateUndoView?> GetLastReviewUndoAsync(CancellationToken cancellationToken = default) =>
        new(Task.Run(() => ReadUndo() is { } journal
            ? new CandidateUndoView(journal.Description, journal.Entries.Length, journal.CreatedUtc) : null, cancellationToken));

    public ValueTask<UserOperationResult> UndoLastReviewAsync(IProgress<CandidateWorkProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        new(Task.Run(async () =>
        {
            await _reviewGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (ReadUndo() is not { } journal) return Fail("没有可撤销的操作", "最近没有批量审核或合并精简。", "REVIEW_NO_UNDO");
                var engine = new MemoryEngine(Vault, _vaultClock);
                var remaining = new List<ReviewUndoEntry>(journal.Entries);
                var restored = 0;
                var cancelled = false;
                progress?.Report(new(0, journal.Entries.Length));
                try
                {
                    foreach (var entry in journal.Entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (Vault.ReadMemory(entry.MemoryId) is { } memory)
                        {
                            // A memory the merge created has no earlier state; reject it to take it out of review.
                            var target = entry.Previous ?? MemoryStatus.Rejected;
                            if (memory.Current.Status != target || memory.Current.Origin != MemoryRevisionOrigin.Manual)
                                engine.ApplyManualOverride(entry.MemoryId, memory.Current.Statement, target);
                        }
                        remaining.Remove(entry);
                        progress?.Report(new(++restored, journal.Entries.Length));
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { cancelled = true; }
                if (remaining.Count == 0) File.Delete(ReviewUndoPath);
                else DurableJson.WriteAtomic(ReviewUndoPath, journal with { Entries = remaining.ToArray() });
                return cancelled
                    ? Fail("撤销已取消", $"已恢复 {restored:N0} 条，剩余 {remaining.Count:N0} 条仍可继续撤销。", "REVIEW_UNDO_CANCELLED")
                    : Ok("已撤销", $"已撤销“{journal.Description}”，恢复 {restored:N0} 条记忆。");
            }
            catch (Exception exception) when (exception is MemoryDomainException or IOException or UnauthorizedAccessException)
            {
                return Fail("撤销未完成", exception.Message, CodeOf(exception, "REVIEW_UNDO_FAILED"));
            }
            finally { _reviewGate.Release(); }
        }, CancellationToken.None));

    private void SaveUndo(string description, IReadOnlyCollection<ReviewUndoEntry> entries)
    {
        if (entries.Count == 0) return;
        DurableJson.WriteAtomic(ReviewUndoPath, new ReviewUndoJournal(Vault.Root, description, DateTime.UtcNow, entries.ToArray()));
    }

    private ReviewUndoJournal? ReadUndo()
    {
        if (!File.Exists(ReviewUndoPath)) return null;
        try
        {
            var journal = DurableJson.Read<ReviewUndoJournal>(ReviewUndoPath);
            return journal.VaultRoot.Equals(Vault.Root, StringComparison.OrdinalIgnoreCase) && journal.Entries.Length > 0 ? journal : null;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.Json.JsonException)
        { return null; }
    }

    public ValueTask<CandidateMergeEstimate> EstimateCandidateMergeAsync(IReadOnlyList<string>? conversationIds = null,
        CancellationToken cancellationToken = default) =>
        new(Task.Run(() =>
        {
            var options = ProductSettingsStore.ValidateModelOptions(_settings.Load().ModelExtraction ?? new());
            return EstimateMerge(Vault.ReadAll(), options, MergeInstructions(options), conversationIds, cancellationToken);
        }, cancellationToken));

    private string MergeInstructions(ModelExtractionOptions options) => options.UseInstalledPonytail && _modelPromptRules is { } rules
        ? ModelCandidateMerge.Instructions + "\n\n以下规则用于保持回答精简。仍须遵守上述 JSON 结构。\n" + rules.Text
        : ModelCandidateMerge.Instructions;

    /// <summary>Read-only: plans requests and prices them without sending anything.</summary>
    internal static CandidateMergeEstimate EstimateMerge(IReadOnlyList<VaultMemory> memories, ModelExtractionOptions options,
        string instructions, IReadOnlyList<string>? conversationIds, CancellationToken cancellationToken)
    {
        var groups = memories.Where(ModelCandidateMerge.IsEligible)
            .GroupBy(ModelCandidateMerge.ConversationOf, StringComparer.Ordinal).ToArray();
        var selected = conversationIds is null
            ? groups.OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal).Take(MergeTopConversations)
            : groups.Where(group => conversationIds.Contains(group.Key, StringComparer.Ordinal));
        var local = options.Provider == MemoryExtractionProvider.Local;
        var limit = local ? options.LocalSegmentTokens : options.OpenAiSegmentTokens;
        var prices = options.EffectivePrices;
        var fixedTokens = ModelSegments.Estimate(instructions);
        var items = new List<CandidateMergeEstimateItem>();
        var requests = 0;
        long estimatedOutput = 0;
        foreach (var group in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunks = ModelCandidateMerge.Plan(group.Key, group, limit, instructions);
            long input = 0;
            decimal maximum = 0, estimated = 0;
            foreach (var chunk in chunks)
            {
                var prompt = ModelCandidateMerge.Render(chunk, instructions);
                var output = EstimatedMergeOutput(prompt, fixedTokens, options.MaximumOutputTokens);
                input += prompt.EstimatedInputTokens;
                estimatedOutput += output;
                requests++;
                if (local) continue;
                maximum += ModelCostLedger.EstimateCost(prompt, options.MaximumOutputTokens, prices);
                var cached = requests > 1 && fixedTokens >= MinimumCachedPrefixTokens ? fixedTokens : 0;
                estimated += ModelCostLedger.Cost(new ModelUsage(prompt.EstimatedInputTokens, cached, output), prices);
            }
            if (chunks.Count == 0) continue;
            items.Add(new CandidateMergeEstimateItem(group.Key, chunks[0].Title, group.Count(), chunks.Count, input, maximum, estimated));
        }
        return new CandidateMergeEstimate(items, requests, items.Sum(item => item.InputTokens),
            (long)requests * options.MaximumOutputTokens, estimatedOutput, items.Sum(item => item.MaximumCost),
            items.Sum(item => item.EstimatedCost));
    }

    // Merged statements are a fraction of the listed candidates; reasoning adds a fixed overhead.
    private static int EstimatedMergeOutput(ModelPrompt prompt, int fixedTokens, int outputLimit) =>
        Math.Min(outputLimit, 600 + (prompt.EstimatedInputTokens - fixedTokens) * 3 / 10);

    public ValueTask<UserOperationResult> MergeCandidatesAsync(IReadOnlyList<string> conversationIds,
        IProgress<CandidateWorkProgress>? progress = null, CancellationToken cancellationToken = default) =>
        new(Task.Run(async () =>
        {
            var options = ProductSettingsStore.ValidateModelOptions(_settings.Load().ModelExtraction ?? new());
            if (options.Provider == MemoryExtractionProvider.Rules)
                return Fail("无法合并精简", "合并精简需要 OpenAI 或本地模型，请先在设置页选择提供方。", "MODEL_PROVIDER_RULES");
            var spent = 0m;
            var model = PrimaryModel(options, out var error, charge => spent += charge);
            if (model is null) return Fail("无法合并精简", ExplainModelCode(error!), error!);
            var instructions = MergeInstructions(options);
            var limit = options.Provider == MemoryExtractionProvider.Local ? options.LocalSegmentTokens : options.OpenAiSegmentTokens;
            if (!ModelSegments.FitsPrompt(instructions, limit))
                return Fail("无法合并精简", ExplainModelCode("MODEL_PROMPT_TOO_LARGE"), "MODEL_PROMPT_TOO_LARGE");

            await _reviewGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            var changes = new List<ReviewUndoEntry>();
            int created = 0, superseded = 0, rejected = 0, failed = 0, done = 0, overLength = 0;
            string? stopCode = null;
            try
            {
                // Keep model extraction from writing the same conversation while this merge runs.
                await _extractionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var memories = Vault.ReadAll();
                    var wanted = conversationIds.ToHashSet(StringComparer.Ordinal);
                    var chunks = memories.Where(memory => ModelCandidateMerge.IsEligible(memory) && wanted.Contains(ModelCandidateMerge.ConversationOf(memory)))
                        .GroupBy(ModelCandidateMerge.ConversationOf, StringComparer.Ordinal)
                        .SelectMany(group => ModelCandidateMerge.Plan(group.Key, group, limit, instructions)).ToArray();
                    if (chunks.Length == 0) return Fail("没有可合并的候选", "所选对话里没有两条以上未经人工修订的候选。", "MERGE_NOTHING_TO_DO");
                    var engine = new MemoryEngine(Vault, _vaultClock);
                    progress?.Report(new(0, chunks.Length));
                    foreach (var chunk in chunks)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (IsDiskCriticallyLow()) { stopCode = "DISK_SPACE_LOW"; break; }
                        var reply = await model.CompleteAsync(ModelCandidateMerge.Render(chunk, instructions), cancellationToken).ConfigureAwait(false);
                        if (reply.Kind is ModelReplyKind.RetryLater or ModelReplyKind.Paused)
                        {
                            stopCode = reply.Code ?? "MODEL_TEMPORARY";
                            RememberModelIssue(stopCode, options);
                            break;
                        }
                        var applied = reply.Kind == ModelReplyKind.Completed && reply.Output is not null
                            ? ModelCandidateMerge.Apply(engine, chunk, reply.Output) : null;
                        if (applied is null) failed++;
                        else
                        {
                            created += applied.Created;
                            superseded += applied.Superseded;
                            rejected += applied.Rejected;
                            overLength += applied.OverLength;
                            changes.AddRange(applied.Changes.Select(change => new ReviewUndoEntry(change.MemoryId, change.Previous)));
                        }
                        progress?.Report(new(++done, chunks.Length, spent));
                    }
                }
                finally { _extractionGate.Release(); }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { stopCode = "MERGE_CANCELLED"; }
            catch (Exception exception) when (exception is MemoryDomainException or IOException or UnauthorizedAccessException)
            { stopCode = CodeOf(exception, "MERGE_FAILED"); }
            finally
            {
                try { SaveUndo($"合并精简 {conversationIds.Count:N0} 个对话", changes); }
                finally { _reviewGate.Release(); }
            }
            var summary = $"处理 {done:N0} 次请求，新建 {created:N0} 条结论，标过时 {superseded:N0} 条，删除施工细节 {rejected:N0} 条"
                + (failed > 0 ? $"，{failed:N0} 次回答无法使用" : "")
                + (overLength > 0 ? $"，其中 {overLength:N0} 条新结论超过 {ModelCandidateMerge.StatementCharacterLimit} 字" : "")
                + $"，花费 {spent:F4} 美元。";
            if (stopCode is null) return Ok("合并精简完成", summary + (changes.Count > 0 ? "如不满意可以撤销这一次。" : ""));
            var reason = stopCode switch
            {
                "MERGE_CANCELLED" => "已取消。",
                "DISK_SPACE_LOW" => "磁盘空间不足，已停止。",
                _ when stopCode.StartsWith("MODEL_", StringComparison.Ordinal) => ExplainModelCode(stopCode),
                _ => "写入记忆库时出错。"
            };
            return Fail("合并精简未完成", reason + summary + (changes.Count > 0 ? "已完成的部分可以撤销。" : ""), stopCode);
        }, CancellationToken.None));

    private static string KindText(MemoryKind kind) => kind switch
    {
        MemoryKind.Fact => "事实",
        MemoryKind.Preference => "偏好",
        MemoryKind.Decision => "决定",
        MemoryKind.Event => "事件",
        _ => "项目状态"
    };

    private static string OriginText(MemoryRevisionOrigin origin) => origin switch
    {
        MemoryRevisionOrigin.Model => "模型",
        MemoryRevisionOrigin.Manual => "人工",
        _ => "规则"
    };
}

/// <summary>Read-only merge estimate over any Vault; never sends requests and never writes the Vault.</summary>
public static class CandidateMergeEstimateCommand
{
    public static void Run(string vaultRoot, TextWriter output, IReadOnlyList<string>? conversationIds = null,
        CancellationToken cancellationToken = default)
    {
        // The store only writes machine-id when asked for it; reading the Vault touches neither root.
        var control = Path.Combine(Path.GetTempPath(), "aimem-merge-estimate-" + Guid.NewGuid().ToString("N"));
        var memories = new VaultMemoryStore(vaultRoot, control).ReadAll();
        var options = new ModelExtractionOptions();
        var rules = ModelPromptRules.LoadInstalled();
        var instructions = rules is null ? ModelCandidateMerge.Instructions
            : ModelCandidateMerge.Instructions + "\n\n以下规则用于保持回答精简。仍须遵守上述 JSON 结构。\n" + rules.Text;
        var estimate = AIMemoryLibraryGateway.EstimateMerge(memories, options, instructions, conversationIds, cancellationToken);
        var candidates = memories.Count(memory => memory.Current.Status == MemoryStatus.Candidate);
        output.WriteLine($"记忆 {memories.Count} 条，其中候选 {candidates} 条，可合并（无人工修订）{memories.Count(ModelCandidateMerge.IsEligible)} 条。");
        output.WriteLine($"模型 {options.OpenAiModel} / {options.ReasoningEffort}，Ponytail {rules?.Version ?? "未附加"}，每次请求输入上限 {options.OpenAiSegmentTokens}，输出上限 {options.MaximumOutputTokens}。");
        output.WriteLine("| 对话 | 候选 | 请求 | 输入 token | 最多预留（美元） | 预计（美元） |");
        output.WriteLine("|---|---:|---:|---:|---:|---:|");
        foreach (var item in estimate.Conversations)
            output.WriteLine(FormattableString.Invariant(
                $"| {item.Title.Replace('|', '/')} | {item.Candidates} | {item.Requests} | {item.InputTokens} | {item.MaximumCost:F4} | {item.EstimatedCost:F4} |"));
        output.WriteLine(FormattableString.Invariant(
            $"合计：{estimate.Conversations.Sum(item => item.Candidates)} 条候选，{estimate.Requests} 次请求，输入 {estimate.InputTokens} token，预计输出 {estimate.EstimatedOutputTokens} token；最多预留 {estimate.MaximumCost:F4} 美元，预计 {estimate.EstimatedCost:F4} 美元。"));
    }
}
