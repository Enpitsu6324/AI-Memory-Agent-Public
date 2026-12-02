using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AIMemoryAgent.Access;
using AIMemoryAgent.MemoryCore;
using Microsoft.Data.Sqlite;

namespace AIMemoryAgent.SearchIndex;

public sealed partial class SqliteSearchIndexService : IMemoryQueryService, ISearchIndexAdmin
{
    public const int CurrentSchemaVersion = 1;
    private readonly string _root;
    private readonly string _indexPath;
    private readonly string _writerLockPath;
    private readonly MarkdownCorpusScanner _scanner;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SqliteSearchIndexService(string indexRoot, string canonicalRoot, string vaultRoot)
        : this(indexRoot, canonicalRoot, new VaultMemoryStore(vaultRoot, indexRoot)) { }

    private SqliteSearchIndexService(string indexRoot, string canonicalRoot, VaultMemoryStore vault)
        : this(indexRoot, canonicalRoot, () => vault) { }

    public SqliteSearchIndexService(string indexRoot, string canonicalRoot, Func<VaultMemoryStore> vault)
    {
        _root = Path.GetFullPath(indexRoot);
        _indexPath = Path.Combine(_root, "library-index-v1.sqlite");
        _writerLockPath = Path.Combine(_root, "index-writer-v1.lock");
        _scanner = new MarkdownCorpusScanner(canonicalRoot, vault);
        Directory.CreateDirectory(_root);
    }

    public string IndexPath => _indexPath;
    public IReadOnlyList<VaultDiagnostic> VaultDiagnostics => _scanner.VaultDiagnostics;

    public ValueTask<SearchCapabilities> GetSearchCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new SearchCapabilities(
            1,
            CurrentSchemaVersion,
            new HashSet<LibrarySearchMode> { LibrarySearchMode.Exact, LibrarySearchMode.Fuzzy },
            Enum.GetValues<LibraryContentType>().ToHashSet(),
            true,
            true,
            true,
            false));

    public async ValueTask<SearchIndexStatus> GetIndexStatusAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(_indexPath)) return MissingStatus();
        try
        {
            await using var connection = OpenConnection(_indexPath, readOnly: true);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await ConfigureReadAsync(connection, cancellationToken).ConfigureAwait(false);
            var quickCheck = await ScalarStringAsync(connection, "PRAGMA quick_check;", cancellationToken).ConfigureAwait(false);
            if (!string.Equals(quickCheck, "ok", StringComparison.OrdinalIgnoreCase))
                return FailedStatus("INDEX_INTEGRITY_FAILED", "搜索索引需要重新建立");
            var schema = await MetadataIntAsync(connection, "schema_version", cancellationToken).ConfigureAwait(false);
            if (schema != CurrentSchemaVersion)
                return FailedStatus("INDEX_SCHEMA_INCOMPATIBLE", "搜索索引版本需要重新建立", schema);
            return await ReadStatusAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SqliteException or IOException or InvalidDataException)
        {
            return FailedStatus("INDEX_INTEGRITY_FAILED", "搜索索引需要重新建立");
        }
    }

    public async ValueTask<IndexUpdateResult> ReconcileIndexAsync(CancellationToken cancellationToken = default,
        Action<int, int>? progress = null)
    {
        var status = await GetIndexStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!status.Exists)
        {
            var rebuilt = await RebuildIndexAsync(cancellationToken, progress).ConfigureAwait(false);
            return new IndexUpdateResult(
                rebuilt.Status.IndexedMessages + rebuilt.Status.IndexedMemories + rebuilt.Status.IndexedProjectRecords,
                0,
                0,
                0,
                rebuilt.Status,
                rebuilt.Elapsed);
        }

        if (!status.Readable || status.NeedsRebuild)
            throw new SearchIndexException(status.ErrorCode ?? "INDEX_INTEGRITY_FAILED", "搜索索引需要重新建立。");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var writerLock = TryAcquireWriterLock()
                ?? throw new SearchIndexException("INDEX_BUSY", "搜索索引正在由另一个进程更新，请稍后重试。");
            var watch = Stopwatch.StartNew();
            var update = await UpdateDatabaseAsync(_indexPath, cancellationToken, progress).ConfigureAwait(false);
            var current = await GetIndexStatusAsync(cancellationToken).ConfigureAwait(false);
            return new IndexUpdateResult(update.Added, update.Updated, update.Removed, update.Unchanged, current, watch.Elapsed);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<IndexRebuildResult> RebuildIndexAsync(CancellationToken cancellationToken = default,
        Action<int, int>? progress = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temporary = null;
        try
        {
            using var writerLock = TryAcquireWriterLock()
                ?? throw new SearchIndexException("INDEX_BUSY", "搜索索引正在由另一个进程更新，请稍后重试。");
            var watch = Stopwatch.StartNew();
            temporary = Path.Combine(_root, $"library-index-v1.{Guid.NewGuid():N}.rebuild");
            var update = await UpdateDatabaseAsync(temporary, cancellationToken, progress).ConfigureAwait(false);
            await CheckpointAsync(temporary, cancellationToken).ConfigureAwait(false);
            SqliteConnection.ClearAllPools();
            ReplaceDisposableIndex(temporary);
            temporary = null;
            var status = await GetIndexStatusAsync(cancellationToken).ConfigureAwait(false);
            return new IndexRebuildResult(status, watch.Elapsed, update.Digest);
        }
        finally
        {
            if (temporary is not null) DeleteIndexFiles(temporary);
            _gate.Release();
        }
    }

    private async Task<UpdateSummary> UpdateDatabaseAsync(string path, CancellationToken cancellationToken, Action<int, int>? progress)
    {
        await using var connection = OpenConnection(path, readOnly: false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ConfigureWriteAsync(connection, cancellationToken).ConfigureAwait(false);
        await EnsureSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction, "CREATE TEMP TABLE IF NOT EXISTS seen_documents(id TEXT PRIMARY KEY); DELETE FROM seen_documents;", cancellationToken)
            .ConfigureAwait(false);

        var added = 0;
        var updated = 0;
        var unchanged = 0;
        var latestSource = DateTime.UnixEpoch;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var document in _scanner.Scan(progress, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            latestSource = document.UpdatedUtc > latestSource ? document.UpdatedUtc : latestSource;
            AppendDigest(digest, document.DocumentId);
            AppendDigest(digest, document.SourceVersion);
            await MarkSeenAsync(connection, transaction, document.DocumentId, cancellationToken).ConfigureAwait(false);
            var version = await ExistingVersionAsync(connection, transaction, document.DocumentId, cancellationToken).ConfigureAwait(false);
            if (string.Equals(version, document.SourceVersion, StringComparison.Ordinal))
            {
                unchanged++;
                continue;
            }

            if (version is null) added++; else updated++;
            await UpsertDocumentAsync(connection, transaction, document, cancellationToken).ConfigureAwait(false);
        }

        latestSource = _scanner.LatestSourceWriteUtc();
        var removed = await ScalarIntAsync(connection, transaction,
            "SELECT count(*) FROM documents WHERE id NOT IN (SELECT id FROM seen_documents);", cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, transaction,
            "DELETE FROM documents_fts WHERE document_id IN (SELECT id FROM documents WHERE id NOT IN (SELECT id FROM seen_documents));" +
            "DELETE FROM documents WHERE id NOT IN (SELECT id FROM seen_documents);", cancellationToken).ConfigureAwait(false);
        var now = DateTime.UtcNow;
        var logicalDigest = Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();
        await SetMetadataAsync(connection, transaction, "schema_version", CurrentSchemaVersion.ToString(), cancellationToken).ConfigureAwait(false);
        await SetMetadataAsync(connection, transaction, "last_indexed_utc", ToUnix(now).ToString(), cancellationToken).ConfigureAwait(false);
        await SetMetadataAsync(connection, transaction, "latest_source_utc", ToUnix(latestSource).ToString(), cancellationToken).ConfigureAwait(false);
        await SetMetadataAsync(connection, transaction, "logical_digest", logicalDigest, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new UpdateSummary(added, updated, removed, unchanged, logicalDigest);
    }

    private static async Task EnsureSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            CREATE TABLE IF NOT EXISTS metadata(
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS documents(
                id TEXT PRIMARY KEY,
                content_type INTEGER NOT NULL,
                record_origin TEXT NOT NULL,
                source TEXT NOT NULL,
                project TEXT NOT NULL,
                role INTEGER NULL,
                title TEXT NOT NULL,
                occurred_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL,
                memory_status TEXT NULL,
                body TEXT NOT NULL,
                search_text TEXT NOT NULL,
                conversation_id TEXT NULL,
                message_id TEXT NULL,
                sequence_number INTEGER NULL,
                memory_id TEXT NULL,
                coverage TEXT NULL,
                source_hash TEXT NULL,
                raw_references TEXT NOT NULL,
                source_version TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_documents_type_date ON documents(content_type, occurred_utc, id);
            CREATE INDEX IF NOT EXISTS idx_documents_source ON documents(source);
            CREATE INDEX IF NOT EXISTS idx_documents_project ON documents(project);
            CREATE INDEX IF NOT EXISTS idx_documents_role ON documents(role);
            CREATE INDEX IF NOT EXISTS idx_documents_conversation ON documents(conversation_id, sequence_number);
            CREATE INDEX IF NOT EXISTS idx_documents_memory ON documents(memory_id);
            CREATE TABLE IF NOT EXISTS memory_evidence(
                memory_document_id TEXT NOT NULL,
                message_id TEXT NOT NULL,
                PRIMARY KEY(memory_document_id, message_id),
                FOREIGN KEY(memory_document_id) REFERENCES documents(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_memory_evidence_message ON memory_evidence(message_id);
            CREATE VIRTUAL TABLE IF NOT EXISTS documents_fts USING fts5(
                document_id UNINDEXED,
                title,
                body,
                tokenize='trigram'
            );
            """;
        await ExecuteAsync(connection, null, sql, cancellationToken).ConfigureAwait(false);
    }

    private static async Task UpsertDocumentAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CorpusDocument document,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO documents(
                id,content_type,record_origin,source,project,role,title,occurred_utc,updated_utc,
                memory_status,body,search_text,conversation_id,message_id,sequence_number,memory_id,
                coverage,source_hash,raw_references,source_version)
            VALUES(
                $id,$type,$origin,$source,$project,$role,$title,$occurred,$updated,
                $status,$body,$search,$conversation,$message,$sequence,$memory,
                $coverage,$hash,$raw,$version)
            ON CONFLICT(id) DO UPDATE SET
                content_type=excluded.content_type,record_origin=excluded.record_origin,source=excluded.source,
                project=excluded.project,role=excluded.role,title=excluded.title,occurred_utc=excluded.occurred_utc,
                updated_utc=excluded.updated_utc,memory_status=excluded.memory_status,body=excluded.body,
                search_text=excluded.search_text,conversation_id=excluded.conversation_id,message_id=excluded.message_id,
                sequence_number=excluded.sequence_number,memory_id=excluded.memory_id,coverage=excluded.coverage,
                source_hash=excluded.source_hash,raw_references=excluded.raw_references,source_version=excluded.source_version;
            """;
        Add(command, "$id", document.DocumentId);
        Add(command, "$type", (int)document.ContentType);
        Add(command, "$origin", document.RecordOrigin);
        Add(command, "$source", document.Source);
        Add(command, "$project", document.Project);
        Add(command, "$role", document.Role is null ? DBNull.Value : (int)document.Role.Value);
        Add(command, "$title", document.Title);
        Add(command, "$occurred", ToUnix(document.OccurredUtc));
        Add(command, "$updated", ToUnix(document.UpdatedUtc));
        Add(command, "$status", document.MemoryStatus);
        Add(command, "$body", document.Body);
        Add(command, "$search", document.SearchText);
        Add(command, "$conversation", document.ConversationId);
        Add(command, "$message", document.MessageId);
        Add(command, "$sequence", document.Sequence);
        Add(command, "$memory", document.MemoryId);
        Add(command, "$coverage", document.Coverage);
        Add(command, "$hash", document.SourceHash);
        Add(command, "$raw", string.Join('\u001f', document.RawReferences));
        Add(command, "$version", document.SourceVersion);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await using var fts = connection.CreateCommand();
        fts.Transaction = transaction;
        fts.CommandText = "DELETE FROM documents_fts WHERE document_id=$id;" +
                          "INSERT INTO documents_fts(document_id,title,body) VALUES($id,$title,$body);";
        Add(fts, "$id", document.DocumentId);
        Add(fts, "$title", document.ContentType == LibraryContentType.Conversation ? string.Empty : document.Title);
        Add(fts, "$body", document.Body);
        await fts.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await using var evidence = connection.CreateCommand();
        evidence.Transaction = transaction;
        evidence.CommandText = "DELETE FROM memory_evidence WHERE memory_document_id=$id;";
        Add(evidence, "$id", document.DocumentId);
        await evidence.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        foreach (var messageId in document.EvidenceMessageIds.Distinct(StringComparer.Ordinal))
        {
            evidence.Parameters.Clear();
            evidence.CommandText = "INSERT OR IGNORE INTO memory_evidence(memory_document_id,message_id) VALUES($id,$message);";
            Add(evidence, "$id", document.DocumentId);
            Add(evidence, "$message", messageId);
            await evidence.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<SearchIndexStatus> ReadStatusAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var conversations = await ScalarIntAsync(connection, null,
            "SELECT count(DISTINCT conversation_id) FROM documents WHERE record_origin='canonical';", cancellationToken).ConfigureAwait(false);
        var messages = await ScalarIntAsync(connection, null,
            "SELECT count(*) FROM documents WHERE record_origin='canonical';", cancellationToken).ConfigureAwait(false);
        var memories = await ScalarIntAsync(connection, null,
            "SELECT count(*) FROM documents WHERE record_origin='memory';", cancellationToken).ConfigureAwait(false);
        var projects = await ScalarIntAsync(connection, null,
            $"SELECT count(*) FROM documents WHERE content_type={(int)LibraryContentType.ProjectRecord};", cancellationToken).ConfigureAwait(false);
        var timeline = await ScalarIntAsync(connection, null,
            $"SELECT count(*) FROM documents WHERE content_type={(int)LibraryContentType.Timeline};", cancellationToken).ConfigureAwait(false);
        var lastIndexed = FromUnix(await MetadataLongAsync(connection, "last_indexed_utc", cancellationToken).ConfigureAwait(false));
        var latestSource = FromUnix(await MetadataLongAsync(connection, "latest_source_utc", cancellationToken).ConfigureAwait(false));
        var lag = lastIndexed is not null && latestSource is not null && latestSource > lastIndexed
            ? latestSource - lastIndexed
            : TimeSpan.Zero;
        return new SearchIndexStatus(
            true, true, false, CurrentSchemaVersion, conversations, messages, memories, projects, timeline,
            lastIndexed, latestSource, lag, IndexSize(), null, "正常");
    }

    private SearchIndexStatus MissingStatus() => new(
        false, false, true, 0, 0, 0, 0, 0, 0, null, null, null, 0,
        "INDEX_MISSING", "尚未建立搜索索引");

    private SearchIndexStatus FailedStatus(string code, string text, int schema = 0) => new(
        true, false, true, schema, 0, 0, 0, 0, 0, null, null, null, IndexSize(), code, text);

    private FileStream? TryAcquireWriterLock()
    {
        Directory.CreateDirectory(_root);
        try
        {
            return new FileStream(_writerLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private void ReplaceDisposableIndex(string temporary)
    {
        var fullTemporary = Path.GetFullPath(temporary);
        var prefix = _root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullTemporary.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || !fullTemporary.EndsWith(".rebuild", StringComparison.Ordinal))
            throw new InvalidDataException("Temporary index path is unsafe.");
        DeleteIndexFiles(_indexPath);
        File.Move(fullTemporary, _indexPath);
    }

    private static void DeleteIndexFiles(string path)
    {
        foreach (var candidate in new[] { path, path + "-wal", path + "-shm" })
        {
            if (File.Exists(candidate)) File.Delete(candidate);
        }
    }

    private long IndexSize() => new[] { _indexPath, _indexPath + "-wal", _indexPath + "-shm" }
        .Where(File.Exists).Sum(path => new FileInfo(path).Length);

    private static SqliteConnection OpenConnection(string path, bool readOnly)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            // The index is disposable and rebuilt with an atomic file swap. Keeping pooled
            // Windows handles alive would make that swap fail even after every logical
            // connection has been disposed, so index connections deliberately do not pool.
            Pooling = false
        };
        return new SqliteConnection(builder.ToString());
    }

    private static async Task ConfigureWriteAsync(SqliteConnection connection, CancellationToken cancellationToken) =>
        await ExecuteAsync(connection, null,
            "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;",
            cancellationToken).ConfigureAwait(false);

    private static async Task ConfigureReadAsync(SqliteConnection connection, CancellationToken cancellationToken) =>
        await ExecuteAsync(connection, null, "PRAGMA query_only=ON; PRAGMA busy_timeout=5000;", cancellationToken).ConfigureAwait(false);

    private static async Task CheckpointAsync(string path, CancellationToken cancellationToken)
    {
        await using var connection = OpenConnection(path, readOnly: false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);", cancellationToken).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ScalarIntAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private static async Task<string?> ExistingVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT source_version FROM documents WHERE id=$id;";
        Add(command, "$id", id);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    private static async Task MarkSeenAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO seen_documents(id) VALUES($id);";
        Add(command, "$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task SetMetadataAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string key,
        string value,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO metadata(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
        Add(command, "$key", key);
        Add(command, "$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> ScalarStringAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private static async Task<int> MetadataIntAsync(SqliteConnection connection, string key, CancellationToken cancellationToken) =>
        int.TryParse(await MetadataStringAsync(connection, key, cancellationToken).ConfigureAwait(false), out var value) ? value : 0;

    private static async Task<long> MetadataLongAsync(SqliteConnection connection, string key, CancellationToken cancellationToken) =>
        long.TryParse(await MetadataStringAsync(connection, key, cancellationToken).ConfigureAwait(false), out var value) ? value : 0;

    private static async Task<string?> MetadataStringAsync(SqliteConnection connection, string key, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM metadata WHERE key=$key;";
        Add(command, "$key", key);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    private static void Add(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static long ToUnix(DateTime value) => new DateTimeOffset(value.ToUniversalTime()).ToUnixTimeSeconds();

    private static DateTime? FromUnix(long value) => value <= 0
        ? null
        : DateTimeOffset.FromUnixTimeSeconds(value).UtcDateTime;

    private static void AppendDigest(IncrementalHash digest, string value) =>
        digest.AppendData(Encoding.UTF8.GetBytes(value + "\n"));

    private sealed record UpdateSummary(int Added, int Updated, int Removed, int Unchanged, string Digest);
}
