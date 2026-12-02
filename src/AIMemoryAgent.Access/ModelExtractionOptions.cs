namespace AIMemoryAgent.Access;

public enum MemoryExtractionProvider { OpenAi, Local, Rules }
public enum ModelBudgetAction { Pause, UseLocal }

public sealed record ModelExtractionOptions(
    MemoryExtractionProvider Provider = MemoryExtractionProvider.OpenAi,
    bool Enabled = false,
    string OpenAiModel = "gpt-6.2-sol",
    string ReasoningEffort = "medium",
    string LocalModel = "",
    string LocalAddress = "http://127.0.0.1:11434",
    int OpenAiSegmentTokens = 50_000,
    int LocalSegmentTokens = 6_000,
    int MaximumOutputTokens = 8_192,
    CloudTokenPrices? Prices = null,
    decimal MonthlyLimit = 45m,
    ModelBudgetAction AtLimit = ModelBudgetAction.Pause,
    bool UseInstalledPonytail = true)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public CloudTokenPrices EffectivePrices => Prices ?? new();
}

public sealed record ModelExtractionStatus(string Provider, string Month, decimal Spent, decimal Remaining,
    int CompletedConversations, int PendingConversations, IReadOnlyList<string> Skipped, IReadOnlyList<string> Suggestions,
    string? Notice = null, string? ErrorCode = null, int? DefensiveWordingCount = null);

public sealed record ModelExtractionEstimate(int Conversations, int Segments, long InputTokens, long MaximumOutputTokens,
    decimal EstimatedCost, long EstimatedOutputTokens = 0, decimal EstimatedActualCost = 0);

public sealed record ModelEstimateProgress(int Scanned, int Total);

public sealed record ModelRunProgress(bool IsManual, int CurrentSegment, int TotalSegments, decimal Spent);
