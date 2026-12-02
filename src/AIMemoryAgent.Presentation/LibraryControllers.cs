using System.Diagnostics;
using AIMemoryAgent.Access;

namespace AIMemoryAgent.Presentation;

public sealed class LibrarySearchController : IDisposable
{
    private readonly IAIMemoryLibraryGateway _gateway;
    private readonly object _gate = new();
    private CancellationTokenSource? _active;
    private long _generation;
    private bool _disposed;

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

    public Task RefreshAfterVaultSwitchAsync(CancellationToken cancellationToken = default) =>
        SearchCoreAsync(State.Filter with { Page = 1 }, cancellationToken, preservePreviousResponse: false);

    public Task RetryAfterCanonicalUpgradeAsync(CancellationToken cancellationToken = default)
    {
        var state = State;
        // A first run opens before maintenance builds the index; retry once it may exist.
        return state.ErrorCode is "CANONICAL_RULE_UPGRADE_PENDING" or "INDEX_MISSING"
            ? SearchCoreAsync(state.Filter, cancellationToken, preservePreviousResponse: false)
            : Task.CompletedTask;
    }

    private async Task SearchCoreAsync(LibraryFilterState filter, CancellationToken cancellationToken, bool preservePreviousResponse = true)
    {
        CancellationTokenSource linked;
        long generation;
        lock (_gate)
        {
            if (_disposed || cancellationToken.IsCancellationRequested) return;
            _active?.Cancel();
            _active?.Dispose();
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _active = linked;
            generation = ++_generation;
        }
        var watch = Stopwatch.StartNew();
        Publish(new SearchPresentationState(filter, preservePreviousResponse ? State.Response : null,
            true, null, null, TimeSpan.Zero));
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
            var code = ErrorCode(exception, "SEARCH_FAILED");
            var needsIndex = code is "INDEX_MISSING" or "INDEX_INTEGRITY_FAILED" or "INDEX_SCHEMA_INCOMPATIBLE";
            var message = code == "INDEX_MISSING"
                ? "尚未建立搜索索引。请前往“状态与整理”，点击“建立/重建索引”。"
                : code == "CANONICAL_RULE_UPGRADE_PENDING" ? "标准对话正在等待升级。请到状态页查看重建进度。"
                : needsIndex ? "搜索索引需要重新建立。请前往“状态与整理”，点击“建立/重建索引”。"
                : "检索暂时不可用，请稍后重试。";
            Publish(new SearchPresentationState(filter, needsIndex ? null : State.Response, false, message, code, watch.Elapsed));
        }
    }

    private bool IsCurrent(long generation) { lock (_gate) return generation == _generation; }
    private void Publish(SearchPresentationState state) { State = state; Changed?.Invoke(state); }
    private static string ErrorCode(Exception exception, string fallback) =>
        exception.GetType().GetProperty("Code")?.GetValue(exception) as string ?? fallback;
    public void Dispose() { lock (_gate) { if (_disposed) return; _disposed = true; _active?.Cancel(); _active?.Dispose(); _active = null; _generation++; } }
}

public sealed class ConversationReaderController : IDisposable
{
    private readonly IAIMemoryLibraryGateway _gateway;
    private readonly object _gate = new();
    private CancellationTokenSource? _active;
    private long _generation;
    private bool _disposed;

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
        if (!TryBegin(cancellationToken, out var operation)) return false;
        Publish(state with { IsBusy = true, ErrorZhCn = null, ErrorCode = null });
        try
        {
            var match = await _gateway.FindConversationMatchAsync(new ConversationMatchRequest(
                conversation.ConversationId, current, state.Query, state.SearchMode, direction), operation.Token).ConfigureAwait(false);
            if (!IsCurrent(operation.Generation)) return true;
            if (match is null) { Publish(state with { IsBusy = false }); return false; }
            await LoadConversationAsync(new ConversationRequest(conversation.ConversationId, match.MessageId,
                state.Query, state.SearchMode, match.Sequence, 61), state, match.MessageId, operation).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { return true; }
        catch (Exception exception)
        {
            if (IsCurrent(operation.Generation)) Publish(state with { IsBusy = false, ErrorZhCn = "无法查找对话命中位置。",
                ErrorCode = ErrorCode(exception, "MATCH_NAVIGATION_FAILED") });
            return true;
        }
    }

    public async Task<bool> NavigateWindowAsync(ConversationWindowDirection direction, CancellationToken cancellationToken = default)
    {
        var state = State;
        var conversation = state.Conversation;
        if (conversation is null || conversation.Messages.Count == 0) return false;
        if (direction == ConversationWindowDirection.Earlier && !conversation.HasEarlierMessages) return false;
        if (direction == ConversationWindowDirection.Later && !conversation.HasLaterMessages) return false;
        var ordered = conversation.Messages.OrderBy(message => message.Sequence).ToArray();
        var first = ordered[0].Sequence;
        var last = ordered[^1].Sequence;
        var center = direction == ConversationWindowDirection.Earlier ? first - 30 : last + 30;
        if (!TryBegin(cancellationToken, out var operation)) return false;
        Publish(state with { IsBusy = true, ErrorZhCn = null, ErrorCode = null });
        await LoadConversationAsync(new ConversationRequest(conversation.ConversationId, null, state.Query,
            state.SearchMode, center, 61), state, null, operation, view => direction == ConversationWindowDirection.Earlier
                ? view.Messages.LastOrDefault(message => message.Sequence < first)?.MessageId ?? view.Messages.FirstOrDefault()?.MessageId
                : view.Messages.FirstOrDefault(message => message.Sequence > last)?.MessageId ?? view.Messages.LastOrDefault()?.MessageId)
            .ConfigureAwait(false);
        return true;
    }

    public async Task<bool> OpenRecordSourceAsync(CancellationToken cancellationToken = default)
    {
        var state = State;
        var record = state.Record;
        if (record?.VaultSource is { IsRemote: true })
        {
            Publish(state with { ErrorZhCn = "该原对话不在本机。", ErrorCode = "VAULT_SOURCE_NOT_LOCAL" });
            return false;
        }
        if (record is null || string.IsNullOrWhiteSpace(record.ConversationId) || string.IsNullOrWhiteSpace(record.FocusMessageId))
        {
            Publish(state with { ErrorZhCn = "这条记录未提供可定位的来源对话和消息。", ErrorCode = "SOURCE_REFERENCE_NOT_PROVIDED" });
            return false;
        }
        if (!TryBegin(cancellationToken, out var operation)) return false;
        Publish(state with { IsBusy = true, ErrorZhCn = null, ErrorCode = null });
        try
        {
            var view = await _gateway.OpenConversationAsync(new ConversationRequest(record.ConversationId,
                record.FocusMessageId, state.Query, state.SearchMode, FocusBlock: record.FocusBlock), operation.Token).ConfigureAwait(false);
            if (!IsCurrent(operation.Generation)) return false;
            if (!string.Equals(view.ConversationId, record.ConversationId, StringComparison.Ordinal) ||
                !view.Messages.Any(message => string.Equals(message.MessageId, record.FocusMessageId, StringComparison.Ordinal)))
            {
                Publish(state with { IsBusy = false, ErrorZhCn = "来源对话未返回这条记录指定的消息焦点。",
                    ErrorCode = "SOURCE_FOCUS_NOT_FOUND" });
                return false;
            }
            Publish(new ReaderPresentationState(ReaderPresentationKind.Conversation, view, null, state.Query,
                state.SearchMode, record.FocusMessageId, false, null, null, TimeSpan.Zero, record));
            return true;
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { return false; }
        catch (Exception exception)
        {
            if (IsCurrent(operation.Generation)) Publish(state with { IsBusy = false, ErrorZhCn = "无法读取这条记录的来源对话。",
                ErrorCode = ErrorCode(exception, "SOURCE_OPEN_FAILED") });
            return false;
        }
    }

    public async Task ResolveMemoryConflictAsync(string selectedHash, CancellationToken cancellationToken = default)
    {
        var state = State;
        if (state.Record is not { MemoryId: { } id, ConflictChoices: { Count: > 1 } choices } record
            || !choices.Any(choice => choice.ContentHash == selectedHash)
            || state.IsBusy || !TryBegin(cancellationToken, out var operation)) return;

        Publish(state with { IsBusy = true, ErrorZhCn = null, ErrorCode = null });
        try
        {
            var result = await _gateway.ResolveMemoryConflictAsync(new MemoryConflictRequest(id, selectedHash,
                choices.Select(choice => choice.ContentHash).ToArray()), operation.Token).ConfigureAwait(false);
            if (!IsCurrent(operation.Generation)) return;
            var updated = await _gateway.OpenRecordAsync(new RecordRequest(record.DocumentId), operation.Token).ConfigureAwait(false);
            if (IsCurrent(operation.Generation))
                Publish(state with { Record = updated, IsBusy = false, ErrorZhCn = result.Succeeded ? null : result.ExplanationZhCn,
                    ErrorCode = result.ErrorCode });
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (IsCurrent(operation.Generation))
                Publish(state with { IsBusy = false, ErrorZhCn = "无法合并记忆修订。",
                    ErrorCode = ErrorCode(exception, "VAULT_MERGE_FAILED") });
        }
    }

    public bool ReturnToRecord()
    {
        var state = State;
        if (state.ReturnRecord is null) return false;
        if (!CancelCurrent()) return false;
        Publish(new ReaderPresentationState(ReaderPresentationKind.Record, null, state.ReturnRecord, state.Query,
            state.SearchMode, state.ReturnRecord.FocusMessageId, false, null, null, TimeSpan.Zero));
        return true;
    }

    private async Task OpenConversationAsync(string conversationId, string? focusMessageId, string query,
        LibrarySearchMode mode, int? centerSequence, CancellationToken cancellationToken)
    {
        if (!TryBegin(cancellationToken, out var operation)) return;
        var prior = State with { Kind = ReaderPresentationKind.Conversation, Query = query, SearchMode = mode,
            FocusMessageId = focusMessageId, ReturnRecord = null };
        Publish(prior with { IsBusy = true, ErrorZhCn = null, ErrorCode = null });
        await LoadConversationAsync(new ConversationRequest(conversationId, focusMessageId, query, mode,
            centerSequence, 61), prior, focusMessageId, operation).ConfigureAwait(false);
    }

    private async Task LoadConversationAsync(ConversationRequest request, ReaderPresentationState prior,
        string? fallbackFocus, (CancellationToken Token, long Generation) operation,
        Func<ConversationView, string?>? selectFocus = null)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            var view = await _gateway.OpenConversationAsync(request, operation.Token).ConfigureAwait(false);
            if (!IsCurrent(operation.Generation)) return;
            watch.Stop(); ClickToReadableHitLatency.Add(watch.Elapsed);
            Publish(new ReaderPresentationState(ReaderPresentationKind.Conversation, view, null, prior.Query, prior.SearchMode,
                selectFocus?.Invoke(view) ?? view.FocusMessageId ?? fallbackFocus, false, null, null, watch.Elapsed, prior.ReturnRecord));
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (!IsCurrent(operation.Generation)) return;
            Publish(prior with { IsBusy = false, ErrorZhCn = "无法读取这段对话。", ErrorCode = ErrorCode(exception, "CONVERSATION_OPEN_FAILED") });
        }
    }

    private async Task OpenRecordAsync(string documentId, string query, LibrarySearchMode mode, CancellationToken cancellationToken)
    {
        if (!TryBegin(cancellationToken, out var operation)) return;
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

    private bool TryBegin(CancellationToken external, out (CancellationToken Token, long Generation) operation)
    {
        lock (_gate)
        {
            if (_disposed || external.IsCancellationRequested) { operation = default; return false; }
            _active?.Cancel(); _active?.Dispose();
            _active = CancellationTokenSource.CreateLinkedTokenSource(external);
            operation = (_active.Token, ++_generation);
            return true;
        }
    }
    private bool CancelCurrent()
    {
        lock (_gate)
        {
            if (_disposed) return false;
            _active?.Cancel(); _active?.Dispose(); _active = null; _generation++;
            return true;
        }
    }
    private bool IsCurrent(long generation) { lock (_gate) return generation == _generation; }
    private void Publish(ReaderPresentationState state) { State = state; Changed?.Invoke(state); }
    private static string ErrorCode(Exception exception, string fallback) =>
        exception.GetType().GetProperty("Code")?.GetValue(exception) as string ?? fallback;
    public void Dispose() { lock (_gate) { if (_disposed) return; _disposed = true; _active?.Cancel(); _active?.Dispose(); _active = null; _generation++; } }
}
