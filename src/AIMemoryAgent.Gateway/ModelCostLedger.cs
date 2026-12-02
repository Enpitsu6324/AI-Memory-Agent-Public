using System.Collections.Concurrent;
using System.Globalization;
using AIMemoryAgent.Access;
using AIMemoryAgent.Extraction;

namespace AIMemoryAgent.Gateway;

internal sealed record ModelBudgetView(string Month, decimal Spent, decimal Remaining, string? ErrorCode = null);

internal sealed class ModelSpendLimit(decimal maximum)
{
    public decimal Maximum { get; } = maximum;
    public decimal Spent { get; set; }
}

internal sealed class ModelCostLedger(string controlRoot, TimeProvider? clock = null)
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _path = Path.Combine(Path.GetFullPath(controlRoot), "model-usage-v1.json");
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    internal static decimal EstimateCost(ModelPrompt prompt, int outputLimit, CloudTokenPrices prices) =>
        Cost(new ModelUsage(prompt.EstimatedInputTokens, 0, outputLimit, prompt.EstimatedInputTokens), prices);

    internal static decimal Cost(ModelUsage usage, CloudTokenPrices prices)
    {
        var large = usage.Input > 272_000;
        var inputPrice = large ? prices.LongInput : prices.Input;
        var cachedPrice = large ? prices.LongCached : prices.Cached;
        var outputPrice = large ? prices.LongOutput : prices.Output;
        // The request uses the provider's default 30-minute cache writes.
        return ((usage.Input - usage.CachedInput) * inputPrice + usage.CachedInput * cachedPrice
            + usage.CacheWrittenInput * inputPrice * 0.25m + usage.Output * outputPrice)
            / 1_000_000m;
    }

    public ModelBudgetView Read(decimal limit)
    {
        var month = Month();
        try
        {
            var spent = Load().GetValueOrDefault(month);
            return new ModelBudgetView(month, spent, Math.Max(0, limit - spent));
        }
        catch (Exception exception) when (IsLedgerError(exception))
        { return new ModelBudgetView(month, 0, 0, "MODEL_LEDGER_INVALID"); }
    }

    public async Task<ModelExchange> RequestAsync(ModelPrompt prompt, int outputLimit, CloudTokenPrices prices, decimal limit,
        Func<CancellationToken, Task<ModelExchange>> request, CancellationToken cancellationToken,
        ModelSpendLimit? runLimit = null, Action<decimal>? onSettled = null)
    {
        var gate = Gates.GetOrAdd(_path, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            // The comparison CLI and the acceptance app may share this ledger.
            using var writerLock = TryAcquireWriterLock();
            if (writerLock is null) return new(new(ModelReplyKind.Paused, Code: "MODEL_LEDGER_BUSY"));
            var month = Month();
            var totals = Load();
            var spent = totals.GetValueOrDefault(month);
            var reserve = EstimateCost(prompt, outputLimit, prices);
            if (runLimit is not null && (runLimit.Spent >= runLimit.Maximum || runLimit.Spent + reserve > runLimit.Maximum))
                return new(new(ModelReplyKind.Paused, Code: "MODEL_COMPARE_BUDGET"));
            if (spent >= limit || spent + reserve > limit)
                return new(new(ModelReplyKind.Paused, Code: "MODEL_BUDGET"));

            cancellationToken.ThrowIfCancellationRequested();
            totals[month] = spent + reserve;
            Save(totals);
            if (runLimit is not null) runLimit.Spent += reserve;
            // An interrupted request leaves its reservation accounted for.
            var result = await request(cancellationToken).ConfigureAwait(false);
            var charge = result.Usage is { } usage ? Cost(usage, prices) : result.MayHaveCharged ? reserve : 0;
            totals[month] = spent + charge;
            Save(totals);
            if (runLimit is not null) runLimit.Spent += charge - reserve;
            onSettled?.Invoke(charge);
            return result;
        }
        catch (Exception exception) when (IsLedgerError(exception))
        { return new(new(ModelReplyKind.Paused, Code: "MODEL_LEDGER_INVALID")); }
        finally { gate.Release(); }
    }

    private FileStream? TryAcquireWriterLock()
    {
        try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException exception) when ((exception.HResult & 0xffff) is 32 or 33) { return null; }
    }

    private string Month() => _clock.GetUtcNow().ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private Dictionary<string, decimal> Load()
    {
        if (!File.Exists(_path)) return new(StringComparer.Ordinal);
        var envelope = DurableJson.Read<Envelope>(_path, FileShare.Read | FileShare.Delete);
        if (envelope.Version != 1 || envelope.Totals is null || envelope.Hash != DurableJson.Hash(envelope.Totals)
            || envelope.Totals.Any(item => item.Value < 0 || !DateOnly.TryParseExact(item.Key + "-01", "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _)))
            throw new InvalidDataException("模型花费账本校验失败。");
        return envelope.Totals;
    }

    private void Save(Dictionary<string, decimal> totals) => DurableJson.WriteAtomic(_path,
        new Envelope(1, totals, DurableJson.Hash(totals)));

    private static bool IsLedgerError(Exception exception) =>
        exception is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException;

    private sealed record Envelope(int Version, Dictionary<string, decimal> Totals, string Hash);
}
