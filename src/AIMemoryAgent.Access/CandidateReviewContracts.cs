namespace AIMemoryAgent.Access;

public enum CandidateReviewAction { Confirm, Reject }

/// <summary>Candidates of one conversation. Mergeable counts candidates without any manual revision.</summary>
public sealed record CandidateGroupView(string ConversationId, string Source, string SourceLabel, string Title,
    int Count, int Mergeable, DateTime LatestUtc);

public sealed record CandidateItemView(string MemoryId, string Kind, string Statement, string Origin,
    DateTime CreatedUtc, bool HasManualRevision);

/// <summary>Either memory IDs or whole conversations; conversations resolve to their current candidates.</summary>
public sealed record CandidateReviewRequest(CandidateReviewAction Action, IReadOnlyList<string>? MemoryIds = null,
    IReadOnlyList<string>? ConversationIds = null);

public sealed record CandidateWorkProgress(int Processed, int Total, decimal Spent = 0);

public sealed record CandidateUndoView(string DescriptionZhCn, int Count, DateTime CreatedUtc);

public sealed record CandidateMergeEstimateItem(string ConversationId, string Title, int Candidates, int Requests,
    long InputTokens, decimal MaximumCost, decimal EstimatedCost);

public sealed record CandidateMergeEstimate(IReadOnlyList<CandidateMergeEstimateItem> Conversations, int Requests,
    long InputTokens, long MaximumOutputTokens, long EstimatedOutputTokens, decimal MaximumCost, decimal EstimatedCost);

public interface ICandidateReviewService
{
    ValueTask<IReadOnlyList<CandidateGroupView>> GetCandidateGroupsAsync(CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<CandidateItemView>> GetCandidatesAsync(string conversationId, CancellationToken cancellationToken = default);
    ValueTask<UserOperationResult> ReviewCandidatesAsync(CandidateReviewRequest request,
        IProgress<CandidateWorkProgress>? progress = null, CancellationToken cancellationToken = default);
    ValueTask<UserOperationResult> EditMemoryStatementAsync(string memoryId, string statement, CancellationToken cancellationToken = default);
    ValueTask<CandidateUndoView?> GetLastReviewUndoAsync(CancellationToken cancellationToken = default);
    ValueTask<UserOperationResult> UndoLastReviewAsync(IProgress<CandidateWorkProgress>? progress = null,
        CancellationToken cancellationToken = default);
    /// <summary>Read-only; null conversations means the 15 conversations with the most mergeable candidates.</summary>
    ValueTask<CandidateMergeEstimate> EstimateCandidateMergeAsync(IReadOnlyList<string>? conversationIds = null,
        CancellationToken cancellationToken = default);
    ValueTask<UserOperationResult> MergeCandidatesAsync(IReadOnlyList<string> conversationIds,
        IProgress<CandidateWorkProgress>? progress = null, CancellationToken cancellationToken = default);
}
