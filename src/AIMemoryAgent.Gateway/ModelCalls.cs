using AIMemoryAgent.Access;
using AIMemoryAgent.Extraction;

namespace AIMemoryAgent.Gateway;

internal sealed class RetryingMemoryModel(Func<ModelPrompt, CancellationToken, Task<ModelExchange>> send) : IMemoryModel
{
    public async Task<ModelReply> CompleteAsync(ModelPrompt request, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await send(request, cancellationToken).ConfigureAwait(false);
            if (result.Reply.Kind != ModelReplyKind.RetryLater || result.Reply.Code == "MODEL_LOCAL_RESOURCE_WAIT" || attempt == 3)
                return result.Reply;
            var delay = result.RetryAfter ?? TimeSpan.FromSeconds(1 << attempt);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }
}

internal static class ModelCalls
{
    public static IMemoryModel Cloud(ModelCostLedger ledger, OpenAiResponsesAdapter adapter, string key,
        int outputLimit, CloudTokenPrices prices, decimal monthlyLimit, ModelSpendLimit? runLimit = null,
        Action<ModelUsage>? observe = null, Action<decimal>? onSettled = null) =>
        new RetryingMemoryModel(async (prompt, token) =>
        {
            var exchange = await ledger.RequestAsync(prompt, outputLimit, prices, monthlyLimit,
                sendToken => adapter.SendAsync(prompt, key, sendToken), token, runLimit, onSettled).ConfigureAwait(false);
            if (exchange.Usage is { } usage) observe?.Invoke(usage);
            return exchange;
        });

    public static IMemoryModel Local(LocalChatAdapter adapter, Func<bool>? allow = null) =>
        new RetryingMemoryModel((prompt, token) => allow is null || allow()
            ? adapter.SendAsync(prompt, token)
            : Task.FromResult(new ModelExchange(new ModelReply(ModelReplyKind.RetryLater, Code: "MODEL_LOCAL_RESOURCE_WAIT"))));

    public static async Task<(PreparedModelSegment Segment, ModelReply Reply)> CompleteAsync(
        IMemoryModel primary, PreparedModelSegment segment, IMemoryModel? fallback,
        Func<CancellationToken, ValueTask<PreparedModelSegment>> prepareLocal, Func<bool> allowLocal,
        CancellationToken cancellationToken)
    {
        var reply = await primary.CompleteAsync(segment.Prompt, cancellationToken).ConfigureAwait(false);
        if (reply.Code != "MODEL_BUDGET" || fallback is null) return (segment, reply);
        if (!allowLocal()) return (segment, new ModelReply(ModelReplyKind.RetryLater, Code: "MODEL_LOCAL_RESOURCE_WAIT"));
        var local = await prepareLocal(cancellationToken).ConfigureAwait(false);
        if (local.Segment.Skip) return (local, new ModelReply(ModelReplyKind.Completed, """{"new":[],"old":[]}"""));
        return (local, await fallback.CompleteAsync(local.Prompt, cancellationToken).ConfigureAwait(false));
    }
}
