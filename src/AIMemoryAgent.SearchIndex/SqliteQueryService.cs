using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AIMemoryAgent.Access;
using AIMemoryAgent.Canonical;
using Microsoft.Data.Sqlite;

namespace AIMemoryAgent.SearchIndex;

public sealed partial class SqliteSearchIndexService
{
    public async ValueTask<IReadOnlyList<string>> GetIndexedConversationSourcesAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_indexPath)) return [];
        try
        {
            await using var connection = OpenConnection(_indexPath, readOnly: true);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT DISTINCT source FROM documents WHERE record_origin='canonical';";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var sources = new List<string>();
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) sources.Add(reader.GetString(0));
            return sources;
        }
        catch (SqliteException) { return []; }
    }

    public async ValueTask<IReadOnlyList<string>> RecallMemoryIdsAsync(string text, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_indexPath)) return [];
        var terms = Regex.Matches(text.ToUpperInvariant(), @"[\p{L}\p{Nd}]+")
            .SelectMany(match =>
            {
                var runes = match.Value.EnumerateRunes().ToArray();
                if (runes.Length < 3) return [];
                if (runes.All(rune => rune.IsAscii)) return new[] { match.Value };
                return Enumerable.Range(0, runes.Length - 2)
                    .Select(index => string.Concat(runes[index], runes[index + 1], runes[index + 2]));
            })
            .Distinct(StringComparer.Ordinal).Take(48).Select(FtsQuote).ToArray();
        await using var connection = OpenConnection(_indexPath, readOnly: true);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ConfigureReadAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var found = new List<string>();
        if (terms.Length > 0)
        {
            command.CommandText = """
                SELECT d.memory_id FROM documents_fts
                JOIN documents d ON d.id = documents_fts.document_id
                WHERE documents_fts MATCH $match AND d.record_origin='memory'
                    AND d.memory_status IN ('active','candidate')
                ORDER BY bm25(documents_fts), CASE d.memory_status WHEN 'active' THEN 0 ELSE 1 END, d.id
                LIMIT 35;
                """;
            Add(command, "$match", string.Join(" OR ", terms));
            await using var matches = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await matches.ReadAsync(cancellationToken).ConfigureAwait(false)) found.Add(matches.GetString(0));
        }
        command.Parameters.Clear();
        command.CommandText = """
            SELECT memory_id FROM documents WHERE record_origin='memory' AND memory_status='rejected'
            ORDER BY updated_utc DESC,id LIMIT 5;
            """;
        await using var rejected = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rejected.ReadAsync(cancellationToken).ConfigureAwait(false)) found.Add(rejected.GetString(0));
        return found;
    }

    public async ValueTask<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        ValidateRequest(request);
        if (request.SearchMode == LibrarySearchMode.SemanticReserved)
            throw new SearchIndexException("SEARCH_MODE_UNAVAILABLE", "语义搜索尚未启用。");

        EnsureIndexFileExists();


        var watch = Stopwatch.StartNew();
        try
        {
            await using var connection = OpenConnection(_indexPath, readOnly: true);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ConfigureReadAsync(connection, cancellationToken).ConfigureAwait(false);
            connection.CreateFunction<string, string>("source_key", SourceLabels.CanonicalKey, isDeterministic: true);
            var plan = BuildQueryPlan(request);
            var total = await QueryTotalAsync(connection, plan, cancellationToken).ConfigureAwait(false);
            var hits = await QueryHitsAsync(connection, plan, request, cancellationToken).ConfigureAwait(false);
            var facets = await QueryFacetsAsync(connection, plan, request, cancellationToken).ConfigureAwait(false);
            return new SearchResponse(total, request.Page, request.PageSize, hits, facets, watch.Elapsed, CurrentSchemaVersion);
        }
        catch (SearchIndexException)
        {
            throw;
        }
        catch (SqliteException exception)
        {
            throw new SearchIndexException("INDEX_QUERY_FAILED", "搜索暂时无法完成，索引内容仍可重新建立。", exception);
        }
    }

    public async ValueTask<ConversationView> OpenConversationAsync(
        ConversationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ConversationId))
            throw new ArgumentException("Conversation ID is required.", nameof(request));
        if (request.WindowSize is < 11 or > 201)
            throw new ArgumentOutOfRangeException(nameof(request.WindowSize));
        EnsureIndexFileExists();

        await using var connection = OpenConnection(_indexPath, readOnly: true);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ConfigureReadAsync(connection, cancellationToken).ConfigureAwait(false);

        await using var metadata = connection.CreateCommand();
        metadata.CommandText = """
            SELECT min(title),min(source),min(project),min(occurred_utc),max(occurred_utc),min(coverage),count(*)
            FROM documents
            WHERE record_origin='canonical' AND conversation_id=$conversation;
            """;
        Add(metadata, "$conversation", request.ConversationId);
        await using var metadataReader = await metadata.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await metadataReader.ReadAsync(cancellationToken).ConfigureAwait(false) || metadataReader.GetInt32(6) == 0)
            throw new SearchIndexException("CONVERSATION_NOT_FOUND", "未找到这段对话，索引可能需要更新。");
        var title = metadataReader.GetString(0);
        var source = SourceLabels.CanonicalKey(metadataReader.GetString(1));
        var project = metadataReader.GetString(2);
        var first = FromUnixRequired(metadataReader.GetInt64(3));
        var last = FromUnixRequired(metadataReader.GetInt64(4));
        var coverage = metadataReader.IsDBNull(5) ? "unknown" : metadataReader.GetString(5);
        var total = metadataReader.GetInt32(6);
        await metadataReader.DisposeAsync().ConfigureAwait(false);

        var center = request.CenterSequence;
        if (center is null && !string.IsNullOrWhiteSpace(request.FocusMessageId))
        {
            await using var focus = connection.CreateCommand();
            focus.CommandText = "SELECT sequence_number FROM documents WHERE record_origin='canonical' AND conversation_id=$conversation AND message_id=$message;";
            Add(focus, "$conversation", request.ConversationId);
            Add(focus, "$message", request.FocusMessageId);
            var value = await focus.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (value is not null && value is not DBNull) center = Convert.ToInt32(value);
        }
        center ??= 1;
        var offset = Math.Max(0, center.Value - 1 - request.WindowSize / 2);
        if (offset + request.WindowSize > total) offset = Math.Max(0, total - request.WindowSize);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT message_id,sequence_number,role,occurred_utc,body,source_hash,raw_references
            FROM documents
            WHERE record_origin='canonical' AND conversation_id=$conversation
            ORDER BY sequence_number,id
            LIMIT $limit OFFSET $offset;
            """;
        Add(command, "$conversation", request.ConversationId);
        Add(command, "$limit", request.WindowSize);
        Add(command, "$offset", offset);
        var messages = new List<ConversationMessageView>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var messageId = reader.GetString(0);
                var body = reader.GetString(4);
                var sourceHash = reader.IsDBNull(5) ? string.Empty : reader.GetString(5);
                var focused = string.Equals(messageId, request.FocusMessageId, StringComparison.Ordinal);
                ConversationBlockHighlight? highlight = null;
                if (focused && request.FocusBlock is { Number: > 0 } anchor && anchor.SourceHash == sourceHash)
                {
                    var blocks = ConversationTextBlocks.Find(body);
                    if (anchor.Number <= blocks.Count)
                    {
                        var block = blocks[anchor.Number - 1];
                        highlight = new ConversationBlockHighlight(block.Start, block.Length);
                    }
                }
                messages.Add(new ConversationMessageView(
                    messageId, reader.GetInt32(1), (LibraryRole)reader.GetInt32(2), FromUnixRequired(reader.GetInt64(3)), body,
                    focused, IsTextMatch(body, request.Query, request.SearchMode),
                    sourceHash, SplitUnitSeparator(reader.GetString(6)), highlight));
            }
        }

        var related = await QueryRelatedMemoriesAsync(connection, messages.Select(item => item.MessageId), cancellationToken).ConfigureAwait(false);
        return new ConversationView(request.ConversationId, title, source, project, first, last, coverage,
            request.FocusMessageId, messages, related, total, offset > 0, offset + messages.Count < total);
    }

    public async ValueTask<ConversationMatchView?> FindConversationMatchAsync(
        ConversationMatchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.ConversationId) || string.IsNullOrWhiteSpace(request.CurrentMessageId))
            throw new ArgumentException("Conversation and current message IDs are required.", nameof(request));
        var normalized = request.Query.Trim().ToUpperInvariant();
        var terms = request.SearchMode == LibrarySearchMode.Fuzzy ? SplitTerms(normalized) : normalized.Length == 0 ? [] : [normalized];
        if (terms.Length == 0) return null;
        EnsureIndexFileExists();
        await using var connection = OpenConnection(_indexPath, readOnly: true);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ConfigureReadAsync(connection, cancellationToken).ConfigureAwait(false);

        await using var current = connection.CreateCommand();
        current.CommandText = "SELECT sequence_number FROM documents WHERE record_origin='canonical' AND conversation_id=$conversation AND message_id=$message LIMIT 1;";
        Add(current, "$conversation", request.ConversationId); Add(current, "$message", request.CurrentMessageId);
        var currentValue = await current.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (currentValue is null || currentValue is DBNull) return null;
        var currentSequence = Convert.ToInt32(currentValue);

        await using var command = connection.CreateCommand();
        var comparisons = new List<string>();
        for (var index = 0; index < terms.Length; index++)
        {
            var name = "$match" + index;
            comparisons.Add($"instr(search_text,{name}) > 0");
            Add(command, name, terms[index]);
        }
        var forward = request.Direction == ConversationMatchDirection.Next;
        command.CommandText = $"""
            SELECT message_id,sequence_number
            FROM documents
            WHERE record_origin='canonical' AND conversation_id=$conversation
              AND sequence_number {(forward ? ">" : "<")} $sequence
              AND {string.Join(" AND ", comparisons)}
            ORDER BY sequence_number {(forward ? "ASC" : "DESC")},id {(forward ? "ASC" : "DESC")}
            LIMIT 1;
            """;
        Add(command, "$conversation", request.ConversationId); Add(command, "$sequence", currentSequence);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new ConversationMatchView(reader.GetString(0), reader.GetInt32(1))
            : null;
    }
    public async ValueTask<LibraryRecordView> OpenRecordAsync(RecordRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.DocumentId)) throw new ArgumentException("Document ID is required.", nameof(request));
        EnsureIndexFileExists();
        await using var connection = OpenConnection(_indexPath, readOnly: true);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ConfigureReadAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,content_type,title,occurred_utc,source,project,memory_status,body,conversation_id,message_id,memory_id,source_hash,raw_references,
                (SELECT message.source_hash FROM documents AS message
                 WHERE message.id='conversation:' || record.message_id AND message.conversation_id=record.conversation_id)
            FROM documents AS record WHERE id=$id LIMIT 1;
            """;
        Add(command, "$id", request.DocumentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new SearchIndexException("RECORD_NOT_FOUND", "未找到这条馆藏记录，索引可能需要更新。");
        var record = new LibraryRecordView(
            reader.GetString(0), (LibraryContentType)reader.GetInt32(1), reader.GetString(2), FromUnixRequired(reader.GetInt64(3)),
            SourceLabels.CanonicalKey(reader.GetString(4)), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? string.Empty : reader.GetString(11),
            SplitUnitSeparator(reader.GetString(12)));
        if (record.MemoryId is null || _scanner.ReadMemory(record.MemoryId) is not { } memory) return record;
        var source = memory.Current.Source;
        var focusSourceHash = reader.IsDBNull(13) ? null : reader.GetString(13);
        var block = memory.Current.Evidence.Concat(memory.Evidence).FirstOrDefault(evidence => evidence.BlockNumber.HasValue
            && evidence.ConversationId == record.ConversationId && evidence.MessageId == record.FocusMessageId
            && evidence.SourceHash == focusSourceHash);
        return record with
        {
            Body = memory.Current.Statement,
            MemoryStatus = memory.Current.Status.ToString().ToLowerInvariant(),
            OccurredUtc = memory.Current.CreatedUtc,
            SourceHash = memory.Current.ContentHash,
            FocusBlock = block?.BlockNumber is int number ? new ConversationBlockAnchor(number, block.SourceHash) : null,
            VaultSource = new VaultSourceView(source.Source == "unknown" && record.Source != "unknown"
                ? SourceLabels.DisplayName(record.Source) : source.Label, source.Title, source.Excerpt,
                memory.Evidence.Length > 0 && record.ConversationId is null),
            ConflictChoices = memory.HasConflict ? memory.ManualHeads.Select(item =>
                new MemoryConflictChoice(item.ContentHash, item.Statement, item.Status.ToString().ToLowerInvariant(),
                    item.CreatedUtc, item.MachineId)).ToArray() : []
        };
    }

    private void EnsureIndexFileExists()
    {
        if (!File.Exists(_indexPath))
            throw new SearchIndexException("INDEX_MISSING", "尚未建立搜索索引，请先在状态页面重新建立。");
    }
    private static QueryPlan BuildQueryPlan(SearchRequest request)
    {
        var parameters = new List<QueryParameter>();
        var where = new List<string>();
        var normalizedQuery = request.Query.Trim().ToUpperInvariant();
        var terms = request.SearchMode == LibrarySearchMode.Fuzzy
            ? SplitTerms(normalizedQuery)
            : normalizedQuery.Length == 0 ? [] : [normalizedQuery];

        string rankCte;
        if (request.SearchMode == LibrarySearchMode.Fuzzy)
        {
            var longTerms = terms.Where(term => term.EnumerateRunes().Count() >= 3).ToArray();
            if (longTerms.Length > 0)
            {
                var ftsQuery = string.Join(" AND ", longTerms.Select(FtsQuote));
                parameters.Add(new QueryParameter("$fts", ftsQuery));
                rankCte = """
                    ranked AS (
                        SELECT document_id, bm25(documents_fts) AS fts_score
                        FROM documents_fts
                        WHERE documents_fts MATCH $fts
                    ),
                    """;
                where.Add("r.document_id IS NOT NULL");
            }
            else
            {
                rankCte = "ranked AS (SELECT NULL AS document_id, 0.0 AS fts_score WHERE 0),";
            }

            for (var index = 0; index < terms.Length; index++)
            {
                var name = "$term" + index;
                parameters.Add(new QueryParameter(name, terms[index]));
                where.Add($"instr(d.search_text,{name}) > 0");
            }
        }
        else
        {
            rankCte = "ranked AS (SELECT NULL AS document_id, 0.0 AS fts_score WHERE 0),";
            if (normalizedQuery.Length > 0)
            {
                parameters.Add(new QueryParameter("$exact", normalizedQuery));
                where.Add("instr(d.search_text,$exact) > 0");
            }
        }

        AddSetFilter(where, parameters, "d.content_type", "$type", request.ContentTypes.Select(value => (object)(int)value));
        AddSetFilter(where, parameters, "source_key(d.source)", "$source", request.Sources.Select(SourceLabels.CanonicalKey));
        AddSetFilter(where, parameters, "d.project", "$project", request.Projects.Cast<object>());
        AddSetFilter(where, parameters, "d.role", "$role", request.Roles.Select(value => (object)(int)value));
        AddSetFilter(where, parameters, "d.memory_status", "$status", request.MemoryStatuses.Cast<object>());

        var dateColumn = request.DateField switch
        {
            LibraryDateField.MemoryUpdated => "d.updated_utc",
            _ => "d.occurred_utc"
        };
        if (request.DateFrom is not null)
        {
            parameters.Add(new QueryParameter("$dateFrom", DateStartUtc(request.DateFrom.Value)));
            where.Add($"{dateColumn} >= $dateFrom");
        }
        if (request.DateTo is not null)
        {
            parameters.Add(new QueryParameter("$dateToExclusive", DateStartUtc(request.DateTo.Value.AddDays(1))));
            where.Add($"{dateColumn} < $dateToExclusive");
        }

        var score = request.SearchMode == LibrarySearchMode.Exact && normalizedQuery.Length > 0
            ? "CAST(1000000 - instr(d.search_text,$exact) AS REAL)"
            : "COALESCE(-r.fts_score,0.0)";
        var predicate = where.Count == 0 ? "1=1" : string.Join(" AND ", where);
        var cte = $"""
            WITH {rankCte}
            matched AS (
                SELECT d.*, {score} AS relevance_score
                FROM documents d
                LEFT JOIN ranked r ON r.document_id=d.id
                WHERE {predicate}
            )
            """;
        return new QueryPlan(cte, parameters, terms);
    }

    private static async Task<int> QueryTotalAsync(
        SqliteConnection connection,
        QueryPlan plan,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = plan.Cte + " SELECT count(*) FROM matched;";
        Bind(command, plan.Parameters);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private static async Task<IReadOnlyList<SearchHit>> QueryHitsAsync(
        SqliteConnection connection,
        QueryPlan plan,
        SearchRequest request,
        CancellationToken cancellationToken)
    {
        var order = request.Sort switch
        {
            LibrarySort.Newest => "occurred_utc DESC,id ASC",
            LibrarySort.Oldest => "occurred_utc ASC,id ASC",
            _ => "relevance_score DESC,occurred_utc DESC,id ASC"
        };
        await using var command = connection.CreateCommand();
        command.CommandText = plan.Cte + $"""
             SELECT id,content_type,title,occurred_utc,source_key(source),project,role,memory_status,body,relevance_score,
                    conversation_id,message_id,memory_id
             FROM matched
             ORDER BY {order}
             LIMIT $limit OFFSET $offset;
            """;
        Bind(command, plan.Parameters);
        Add(command, "$limit", request.PageSize);
        Add(command, "$offset", (request.Page - 1) * request.PageSize);
        var hits = new List<SearchHit>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var body = reader.GetString(8);
            hits.Add(new SearchHit(
                reader.GetString(0),
                (LibraryContentType)reader.GetInt32(1),
                reader.GetString(2),
                FromUnixRequired(reader.GetInt64(3)),
                reader.GetString(4),
                reader.GetString(5),
                reader.IsDBNull(6) ? null : (LibraryRole)reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                BuildSnippet(body, plan.Terms),
                reader.GetDouble(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12)));
        }
        return hits;
    }

    private static async Task<SearchFacets> QueryFacetsAsync(
        SqliteConnection connection,
        QueryPlan plan,
        SearchRequest request,
        CancellationToken cancellationToken)
    {
        var selectedSources = request.Sources.Select(SourceLabels.CanonicalKey).ToHashSet(StringComparer.Ordinal);
        var sources = await FacetAsync(connection, plan, "source_key(source)", selectedSources,
            SourceLabels.DisplayName, cancellationToken).ConfigureAwait(false);
        var projects = await FacetAsync(connection, plan, "project", request.Projects, ProjectDisplay, cancellationToken).ConfigureAwait(false);
        var types = await FacetAsync(connection, plan, "CAST(content_type AS TEXT)",
            request.ContentTypes.Select(value => ((int)value).ToString()).ToHashSet(StringComparer.Ordinal),
            key => ContentTypeDisplay((LibraryContentType)int.Parse(key, System.Globalization.CultureInfo.InvariantCulture)),
            cancellationToken).ConfigureAwait(false);
        var months = await FacetAsync(connection, plan,
            "strftime('%Y-%m',occurred_utc,'unixepoch')", new HashSet<string>(), key => key, cancellationToken).ConfigureAwait(false);
        var roles = await FacetAsync(connection, plan, "CAST(role AS TEXT)",
            request.Roles.Select(value => ((int)value).ToString()).ToHashSet(StringComparer.Ordinal),
            key => RoleDisplay((LibraryRole)int.Parse(key, System.Globalization.CultureInfo.InvariantCulture)),
            cancellationToken).ConfigureAwait(false);
        var statuses = await FacetAsync(connection, plan, "memory_status", request.MemoryStatuses,
            MemoryStatusDisplay, cancellationToken).ConfigureAwait(false);
        return new SearchFacets(sources, projects, types, months, roles, statuses);
    }

    private static async Task<IReadOnlyList<FacetValue>> FacetAsync(
        SqliteConnection connection,
        QueryPlan plan,
        string expression,
        IReadOnlySet<string> selected,
        Func<string, string> display,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = plan.Cte + $"""
             SELECT {expression} AS facet_key,count(*) AS facet_count
             FROM matched
             WHERE {expression} IS NOT NULL AND {expression}<>''
             GROUP BY facet_key
             ORDER BY facet_count DESC,facet_key ASC
             LIMIT 200;
            """;
        Bind(command, plan.Parameters);
        var result = new List<FacetValue>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var key = reader.GetString(0);
            result.Add(new FacetValue(key, display(key), reader.GetInt32(1), selected.Contains(key)));
        }
        return result;
    }

    private static async Task<IReadOnlyList<RelatedMemoryView>> QueryRelatedMemoriesAsync(
        SqliteConnection connection,
        IEnumerable<string> messageIds,
        CancellationToken cancellationToken)
    {
        var ids = messageIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return [];
        await using var command = connection.CreateCommand();
        var names = new List<string>();
        for (var index = 0; index < ids.Length; index++)
        {
            var name = "$message" + index;
            names.Add(name);
            Add(command, name, ids[index]);
        }
        command.CommandText = $"""
            SELECT DISTINCT d.memory_id,d.content_type,d.body,d.memory_status,d.occurred_utc
            FROM memory_evidence e
            JOIN documents d ON d.id=e.memory_document_id
            WHERE e.message_id IN ({string.Join(",", names)})
            ORDER BY d.occurred_utc DESC,d.id;
            """;
        var result = new List<RelatedMemoryView>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new RelatedMemoryView(
                reader.GetString(0),
                (LibraryContentType)reader.GetInt32(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                FromUnixRequired(reader.GetInt64(4))));
        }
        return result;
    }

    private static void ValidateRequest(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Page < 1) throw new ArgumentOutOfRangeException(nameof(request.Page));
        if (request.PageSize is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(request.PageSize));
        if (request.Query.Length > 4096) throw new ArgumentException("Search query is too long.", nameof(request));
        if (request.DateFrom is not null && request.DateTo is not null && request.DateFrom > request.DateTo)
            throw new ArgumentException("Date range is reversed.", nameof(request));
    }

    private static void AddSetFilter(
        List<string> where,
        List<QueryParameter> parameters,
        string column,
        string prefix,
        IEnumerable<object> values)
    {
        var array = values.Distinct().ToArray();
        if (array.Length == 0) return;
        var names = new List<string>();
        for (var index = 0; index < array.Length; index++)
        {
            var name = prefix + index;
            names.Add(name);
            parameters.Add(new QueryParameter(name, array[index]));
        }
        where.Add($"{column} IN ({string.Join(",", names)})");
    }

    private static string[] SplitTerms(string query) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static string FtsQuote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    private static long DateStartUtc(DateOnly date)
    {
        var local = DateTime.SpecifyKind(date.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        return ToUnix(TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneInfo.Local));
    }

    private static void Bind(SqliteCommand command, IEnumerable<QueryParameter> parameters)
    {
        foreach (var parameter in parameters) Add(command, parameter.Name, parameter.Value);
    }

    private static string BuildSnippet(string body, IReadOnlyList<string> normalizedTerms)
    {
        var clean = body.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\n', ' ').Trim();
        if (clean.Length == 0) return "（无可显示正文）";
        var upper = clean.ToUpperInvariant();
        var first = normalizedTerms.Select(term => upper.IndexOf(term, StringComparison.Ordinal)).Where(index => index >= 0).DefaultIfEmpty(0).Min();
        var start = Math.Max(0, first - 60);
        var length = Math.Min(clean.Length - start, 180);
        var snippet = clean.Substring(start, length);
        var snippetUpper = snippet.ToUpperInvariant();
        var ranges = new List<(int Start, int End)>();
        foreach (var term in normalizedTerms.Where(term => term.Length > 0))
        {
            for (var at = snippetUpper.IndexOf(term, StringComparison.Ordinal); at >= 0; at = snippetUpper.IndexOf(term, at + Math.Max(1, term.Length), StringComparison.Ordinal))
                ranges.Add((at, at + term.Length));
        }
        var merged = new List<(int Start, int End)>();
        foreach (var range in ranges.OrderBy(item => item.Start).ThenByDescending(item => item.End))
        {
            if (merged.Count == 0 || range.Start > merged[^1].End) merged.Add(range);
            else merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, range.End));
        }
        var builder = new StringBuilder();
        var cursor = 0;
        foreach (var range in merged)
        {
            if (range.Start > cursor) builder.Append(snippet, cursor, range.Start - cursor);
            builder.Append('【').Append(snippet, range.Start, range.End - range.Start).Append('】');
            cursor = range.End;
        }
        if (cursor < snippet.Length) builder.Append(snippet, cursor, snippet.Length - cursor);
        return (start > 0 ? "…" : string.Empty) + builder + (start + length < clean.Length ? "…" : string.Empty);
    }
    private static bool IsTextMatch(string body, string query, LibrarySearchMode mode)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        var text = body.ToUpperInvariant();
        var normalized = query.Trim().ToUpperInvariant();
        return mode == LibrarySearchMode.Exact
            ? text.Contains(normalized, StringComparison.Ordinal)
            : SplitTerms(normalized).All(term => text.Contains(term, StringComparison.Ordinal));
    }

    private static string[] SplitUnitSeparator(string value) =>
        value.Split('\u001f', StringSplitOptions.RemoveEmptyEntries);

    private static DateTime FromUnixRequired(long value) =>
        DateTimeOffset.FromUnixTimeSeconds(value).UtcDateTime;

    private static string ProjectDisplay(string key) => key == "none" ? "未分类" : key;

    private static string ContentTypeDisplay(LibraryContentType type) => type switch
    {
        LibraryContentType.Conversation => "对话原文",
        LibraryContentType.LongTermMemory => "长期记忆",
        LibraryContentType.ProjectRecord => "项目记录",
        LibraryContentType.Timeline => "时间线",
        _ => "未知"
    };

    private static string RoleDisplay(LibraryRole role) => role switch
    {
        LibraryRole.User => "我的消息",
        LibraryRole.Assistant => "AI 回复",
        _ => "未知"
    };

    private static string MemoryStatusDisplay(string key) => key switch
    {
        "candidate" => "候选",
        "active" => "已生效",
        "rejected" => "已拒绝",
        "superseded" => "已取代",
        _ => key
    };

    private sealed record QueryParameter(string Name, object Value);
    private sealed record QueryPlan(string Cte, IReadOnlyList<QueryParameter> Parameters, string[] Terms);
}
