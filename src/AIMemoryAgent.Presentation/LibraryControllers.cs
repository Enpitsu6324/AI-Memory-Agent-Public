using System.Diagnostics;
using AIMemoryAgent.Access;

namespace AIMemoryAgent.Presentation;

public sealed class LibrarySearchController : IDisposable
{
    private readonly IAIMemoryLibraryGateway _gateway;
    private readonly object _gate = new();
    private CancellationTokenSource? _active;
    private long _generation;

    public LibrarySearchController(IAIMemoryLibraryGateway gateway)
    {
        _gateway = gateway;
        State = new SearchPresentationState(LibraryFilterState.Default, null, false, null, null, TimeSpan.Zero);
    }

    public SearchPresentationState State { get; private set; }
    public UiLatencySeries ClickToReadyLatency { get; } = new();
    public event Action<SearchPresentationState>? Changed;

    public Task ApplyAsync(LibraryFilterState filter, CancellationToken cancellationToken = default) =>
        SearchCoreAsync(filter with { Page = Math.Max(1, filter.Page) }, cancellationToken);

    public Task ResetAsync(CancellationToken cancellationToken = default) => SearchCoreAsync(LibraryFilterState.Default, cancellationToken);

    public Task GoToPageAsync(int page, CancellationToken cancellationToken = default) =>
        SearchCoreAsync(State.Filter with { Page = Math.Max(1, page) }, cancellationToken);

    private async Task SearchCoreAsync(LibraryFilterState filter, CancellationToken cancellationToken)
    {
        CancellationTokenSource linked;
        long generation;
        lock (_gate)
        {
            _active?.Cancel();
            _active?.Dispose();
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _active = linked;
            generation = ++_generation;
        }
        var watch = Stopwatch.StartNew();
        Publish(new SearchPresentationState(filter, State.Response, true, null, null, TimeSpan.Zero));
        try
        {
            var response = await _gateway.SearchAsync(filter.ToRequest(), linked.Token).ConfigureAwait(false);
            if (!IsCurrent(generation)) return;
            watch.Stop();
            ClickToReadyLatency.Add(watch.Elapsed);
            Publish(new SearchPresentationState(filter, response, false, null, null, watch.Elapsed));
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!IsCurrent(generation)) return;
            watch.Stop();
            Publish(new SearchPresentationState(filter, State.Response, false,
                "检索暂时不可用，请稍后重试。", ErrorCode(exception, "SEARCH_FAILED"), watch.Elapsed));
        }
    }

    private bool IsCurrent(long generation) { lock (_gate) return generation == _generation; }
    private void Publish(SearchPresentationState state) { State = state; Changed?.Invoke(state); }
    private static string ErrorCode(Exception exception, string fallback) =>
        exception.GetType().GetProperty("Code")?.GetValue(exception) as string ?? fallback;
    public void Dispose() { lock (_gate) { _active?.Cancel(); _active?.Dispose(); _active = null; } }
}

public sealed class ConversationReaderController : IDisposable
{
    private readonly IAIMemoryLibraryGateway _gateway;
    private readonly object _gate = new();
    private CancellationTokenSource? _active;
    private long _generation;

    public ConversationReaderController(IAIMemoryLibraryGateway gateway)
    {
        _gateway = gateway;
        State = new ReaderPresentationState(ReaderPresentationKind.None, null, null, "", LibrarySearchMode.Exact,
            null, false, null, null, TimeSpan.Zero);
    }

    public ReaderPresentationState State { get; private set; }
    public UiLatencySeries ClickToReadableHitLatency { get; } = new();
    public event Action<ReaderPresentationState>? Changed;

    public Task OpenHitAsync(SearchHit hit, string query, LibrarySearchMode mode, CancellationToken cancellationToken = default) =>
        hit.ContentType == LibraryContentType.Conversation && !string.IsNullOrWhiteSpace(hit.ConversationId)
            ? OpenConversationAsync(hit.ConversationId!, hit.MessageId, query, mode, null, cancellationToken)
            : OpenRecordAsync(hit.DocumentId, query, mode, cancellationToken);

    public async Task<bool> NavigateMatchAsync(ConversationMatchDirection direction, CancellationToken cancellationToken = default)
    {
        var state = State;
        var conversation = state.Conversation;
        var current = state.FocusMessageId;
        if (conversation is null || string.IsNullOrWhiteSpace(current) || string.IsNullOrWhiteSpace(state.Query)) return false;
        var match = await _gateway.FindConversationMatchAsync(new ConversationMatchRequest(
            conversation.ConversationId, current, state.Query, state.SearchMode, direction), cancellationToken).ConfigureAwait(false);
        if (match is null) return false;
        await OpenConversationAsync(conversation.ConversationId, match.MessageId, state.Query, state.SearchMode,
            match.Sequence, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task OpenConversationAsync(string conversationId, string? focusMessageId, string query,
        LibrarySearchMode mode, int? centerSequence, CancellationToken cancellationToken)
    {
        var operation = Begin(cancellationToken);
        var watch = Stopwatch.StartNew();
        Publish(State with { Kind = ReaderPresentationKind.Conversation, IsBusy = true, ErrorZhCn = null,
            ErrorCode = null, Query = query, SearchMode = mode, FocusMessageId = focusMessageId });
        try
        {
            var view = await _gateway.OpenConversationAsync(new ConversationRequest(
                conversationId, focusMessageId, query, mode, centerSequence, 61), operation.Token).ConfigureAwait(false);
            if (!IsCurrent(operation.Generation)) return;
            watch.Stop(); ClickToReadableHitLatency.Add(watch.Elapsed);
            Publish(new ReaderPresentationState(ReaderPresentationKind.Conversation, view, null, query, mode,
                view.FocusMessageId ?? focusMessageId, false, null, null, watch.Elapsed));
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!IsCurrent(operation.Generation)) return;
            Publish(State with { IsBusy = false, ErrorZhCn = "无法打开对话命中位置。", ErrorCode = ErrorCode(exception, "CONVERSATION_OPEN_FAILED") });
        }
    }

    private async Task OpenRecordAsync(string documentId, string query, LibrarySearchMode mode, CancellationToken cancellationToken)
    {
        var operation = Begin(cancellationToken);
        var watch = Stopwatch.StartNew();
        Publish(State with { Kind = ReaderPresentationKind.Record, IsBusy = true, ErrorZhCn = null, ErrorCode = null,
            Query = query, SearchMode = mode });
        try
        {
            var view = await _gateway.OpenRecordAsync(new RecordRequest(documentId), operation.Token).ConfigureAwait(false);
            if (!IsCurrent(operation.Generation)) return;
            watch.Stop(); ClickToReadableHitLatency.Add(watch.Elapsed);
            Publish(new ReaderPresentationState(ReaderPresentationKind.Record, null, view, query, mode,
                view.FocusMessageId, false, null, null, watch.Elapsed));
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!IsCurrent(operation.Generation)) return;
            Publish(State with { IsBusy = false, ErrorZhCn = "无法打开馆藏详情。", ErrorCode = ErrorCode(exception, "RECORD_OPEN_FAILED") });
        }
    }

    private (CancellationToken Token, long Generation) Begin(CancellationToken external)
    {
        lock (_gate)
        {
            _active?.Cancel(); _active?.Dispose();
            _active = CancellationTokenSource.CreateLinkedTokenSource(external);
            return (_active.Token, ++_generation);
        }
    }
    private bool IsCurrent(long generation) { lock (_gate) return generation == _generation; }
    private void Publish(ReaderPresentationState state) { State = state; Changed?.Invoke(state); }
    private static string ErrorCode(Exception exception, string fallback) =>
        exception.GetType().GetProperty("Code")?.GetValue(exception) as string ?? fallback;
    public void Dispose() { lock (_gate) { _active?.Cancel(); _active?.Dispose(); _active = null; } }
}