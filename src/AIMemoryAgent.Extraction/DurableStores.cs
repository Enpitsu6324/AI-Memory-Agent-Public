using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIMemoryAgent.MemoryCore;

namespace AIMemoryAgent.Extraction;

public enum MemoryCommitBoundary
{
    AfterOldStoreMoved,
    AfterNewStoreCommitted
}

public interface IMemoryCommitObserver
{
    void OnBoundary(MemoryCommitBoundary boundary);
}

internal sealed class NoOpMemoryCommitObserver : IMemoryCommitObserver
{
    public static NoOpMemoryCommitObserver Instance { get; } = new();
    public void OnBoundary(MemoryCommitBoundary boundary) { }
}

public sealed class FilePendingExtractionQueue : IPendingExtractionQueue
{
    private readonly object _gate = new();
    private readonly string _pending;
    private readonly string _leased;
    private readonly string _completed;
    private readonly string _obsolete;
    private readonly string _runLock;

    public FilePendingExtractionQueue(string memoryRoot)
    {
        var root = Path.Combine(Path.GetFullPath(memoryRoot), "control", "pending-v1");
        _pending = Path.Combine(root, "pending");
        _leased = Path.Combine(root, "leased");
        _completed = Path.Combine(root, "completed");
        _obsolete = Path.Combine(root, "obsolete");
        _runLock = Path.Combine(Path.GetDirectoryName(root)!, "extraction-run-v1.lock");
        Directory.CreateDirectory(_pending);
        Directory.CreateDirectory(_leased);
        Directory.CreateDirectory(_completed);
        Directory.CreateDirectory(_obsolete);
        using var lease = TryAcquireRunLease();
        if (lease is not null) RecoverLeases();
    }

    public IDisposable? TryAcquireRunLease()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_runLock)!);
            return new FileStream(_runLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public int PendingCount
    {
        get { lock (_gate) return Directory.EnumerateFiles(_pending, "*.json").Count(); }
    }

    public int OutstandingCount
    {
        get
        {
            lock (_gate)
            {
                return Directory.EnumerateFiles(_pending, "*.json").Count()
                    + Directory.EnumerateFiles(_leased, "*.json").Count();
            }
        }
    }

    public int ObsoleteCount
    {
        get { lock (_gate) return Directory.EnumerateFiles(_obsolete, "*.json").Count(); }
    }

    public int Reconcile(IEnumerable<PendingExtractionWork> discovered)
    {
        lock (_gate)
        {
            var current = discovered.ToArray();
            foreach (var work in current)
                if (string.IsNullOrWhiteSpace(work.WorkId)) throw new InvalidDataException("Pending extraction work ID is required.");

            var currentByMessage = current.GroupBy(work => work.MessageId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Select(work => work.WorkId).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
            foreach (var source in Directory.EnumerateFiles(_pending, "*.json").ToArray())
            {
                var old = ReadWork(source);
                if (!currentByMessage.TryGetValue(old.MessageId, out var versions) || !versions.Contains(old.WorkId))
                {
                    var destination = Path.Combine(_obsolete, Path.GetFileName(source));
                    if (!File.Exists(destination)) File.Move(source, destination);
                }
            }

            var added = 0;
            foreach (var work in current)
            {
                var fileName = FileNameFor(work.WorkId);
                var obsoletePath = Path.Combine(_obsolete, fileName);
                if (File.Exists(obsoletePath))
                {
                    File.Move(obsoletePath, Path.Combine(_pending, fileName));
                    added++;
                    continue;
                }
                if (ExistsInAnyState(fileName)) continue;
                WriteWork(Path.Combine(_pending, fileName), work with { Status = PendingWorkStatus.Pending });
                added++;
            }
            return added;
        }
    }
    public PendingExtractionWork? TryLease()
    {
        lock (_gate)
        {
            foreach (var source in Directory.EnumerateFiles(_pending, "*.json").OrderBy(path => path, StringComparer.Ordinal))
            {
                var work = ReadWork(source);
                var destination = Path.Combine(_leased, Path.GetFileName(source));
                try
                {
                    File.Move(source, destination);
                    return work with { Status = PendingWorkStatus.Leased };
                }
                catch (IOException) when (!File.Exists(source))
                {
                    // Another process leased this item first.
                }
            }

            return null;
        }
    }

    public void Complete(string workId) => SetStatus(workId, PendingWorkStatus.Completed);
    public void Release(string workId) => SetStatus(workId, PendingWorkStatus.Pending);
    public void MarkObsolete(string workId) => SetStatus(workId, PendingWorkStatus.Obsolete);

    public void RecoverLeases()
    {
        lock (_gate)
        {
            foreach (var source in Directory.EnumerateFiles(_leased, "*.json").ToArray())
            {
                var destination = Path.Combine(_pending, Path.GetFileName(source));
                if (File.Exists(destination) || File.Exists(Path.Combine(_completed, Path.GetFileName(source))))
                {
                    throw new InvalidDataException("Pending extraction work exists in more than one state.");
                }

                File.Move(source, destination);
            }
        }
    }

    public IReadOnlyList<PendingExtractionWork> Snapshot()
    {
        lock (_gate)
        {
            return ReadState(_pending, PendingWorkStatus.Pending)
                .Concat(ReadState(_leased, PendingWorkStatus.Leased))
                .Concat(ReadState(_completed, PendingWorkStatus.Completed))
                .Concat(ReadState(_obsolete, PendingWorkStatus.Obsolete))
                .OrderBy(item => item.WorkId, StringComparer.Ordinal)
                .ToArray();
        }
    }

    private void SetStatus(string workId, PendingWorkStatus status)
    {
        lock (_gate)
        {
            var fileName = FileNameFor(workId);
            var source = new[] { _leased, _pending, _completed, _obsolete }
                .Select(directory => Path.Combine(directory, fileName))
                .FirstOrDefault(File.Exists);
            if (source is null)
            {
                throw new InvalidDataException("Pending extraction work does not exist.");
            }

            var targetDirectory = status switch
            {
                PendingWorkStatus.Pending => _pending,
                PendingWorkStatus.Leased => _leased,
                PendingWorkStatus.Completed => _completed,
                PendingWorkStatus.Obsolete => _obsolete,
                _ => throw new ArgumentOutOfRangeException(nameof(status))
            };
            var destination = Path.Combine(targetDirectory, fileName);
            if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase)) return;
            if (File.Exists(destination))
            {
                throw new InvalidDataException("Pending extraction work exists in more than one state.");
            }

            File.Move(source, destination);
        }
    }

    private IEnumerable<PendingExtractionWork> ReadState(string directory, PendingWorkStatus status)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            yield return ReadWork(path) with { Status = status };
        }
    }

    private static PendingExtractionWork ReadWork(string path)
    {
        var envelope = DurableJson.Read<QueueItemEnvelope>(path);
        if (envelope.SchemaVersion != 1 || envelope.ContentHash != DurableJson.Hash(envelope.Work))
        {
            throw new InvalidDataException("Pending extraction work integrity check failed.");
        }

        return envelope.Work;
    }

    private static void WriteWork(string path, PendingExtractionWork work)
    {
        DurableJson.WriteAtomic(path, new QueueItemEnvelope(1, work, DurableJson.Hash(work)));
    }

    private bool ExistsInAnyState(string fileName) =>
        File.Exists(Path.Combine(_pending, fileName))
        || File.Exists(Path.Combine(_leased, fileName))
        || File.Exists(Path.Combine(_completed, fileName))
        || File.Exists(Path.Combine(_obsolete, fileName));

    private static string FileNameFor(string workId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(workId))).ToLowerInvariant() + ".json";

    private sealed record QueueItemEnvelope(int SchemaVersion, PendingExtractionWork Work, string ContentHash);
}
public sealed class FileExtractionControlStore : IExtractionControlStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly Mutex _processMutex;

    public FileExtractionControlStore(string memoryRoot)
    {
        _path = Path.Combine(Path.GetFullPath(memoryRoot), "control", "extraction-state-v1.json");
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant()))).ToLowerInvariant()[..24];
        _processMutex = new Mutex(false, "Local\\AI-Memory-Extraction-Control-" + key);
    }

    public ExtractionControlState Load() => WithProcessLock(LoadUnsafe);

    public void Save(ExtractionControlState state) => WithProcessLock(() =>
    {
        SaveUnsafe(state);
        return true;
    });

    public ExtractionControlState Update(Func<ExtractionControlState, ExtractionControlState> update) => WithProcessLock(() =>
    {
        var next = update(LoadUnsafe());
        SaveUnsafe(next);
        return next;
    });

    private ExtractionControlState LoadUnsafe()
    {
        if (!File.Exists(_path)) return new ExtractionControlState(1, ExtractionUserMode.Auto, ExtractionRuntimeState.Idle, null, null);
        var envelope = DurableJson.Read<ControlEnvelope>(_path);
        if (envelope.SchemaVersion != 1 || envelope.ContentHash != DurableJson.Hash(envelope.State))
            throw new InvalidDataException("Extraction control state integrity check failed.");
        return envelope.State;
    }

    private void SaveUnsafe(ExtractionControlState state) =>
        DurableJson.WriteAtomic(_path, new ControlEnvelope(1, state, DurableJson.Hash(state)));

    private T WithProcessLock<T>(Func<T> action)
    {
        lock (_gate)
        {
            var entered = false;
            try
            {
                try { entered = _processMutex.WaitOne(TimeSpan.FromSeconds(5)); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered) throw new IOException("Extraction control state is busy.");
                return action();
            }
            finally { if (entered) _processMutex.ReleaseMutex(); }
        }
    }

    private sealed record ControlEnvelope(int SchemaVersion, ExtractionControlState State, string ContentHash);
}

public sealed class FileMemoryRepository : IMemoryRepository
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly object _gate = new();
    private readonly string _root;
    private readonly string _documents;
    private readonly string _transaction;
    private readonly IMemoryCommitObserver _observer;

    public FileMemoryRepository(string memoryRoot, IMemoryCommitObserver? observer = null)
    {
        _root = Path.GetFullPath(memoryRoot);
        _documents = Path.Combine(_root, "documents");
        _transaction = Path.Combine(_root, "control", "memory-swap-v1.json");
        _observer = observer ?? NoOpMemoryCommitObserver.Instance;
    }

    public IReadOnlyList<MemoryDocument> LoadAll()
    {
        lock (_gate)
        {
            Recover();
            if (!Directory.Exists(_documents)) return [];
            VerifyTree(_documents);
            var envelope = DurableJson.Read<MemoryCatalog>(Path.Combine(_documents, "catalog-v1.json"));
            if (envelope.SchemaVersion != 1 || envelope.ContentHash != DurableJson.Hash(envelope.Documents))
            {
                throw new InvalidDataException("Memory catalog integrity check failed.");
            }

            return envelope.Documents;
        }
    }

    public void SaveAll(IReadOnlyList<MemoryDocument> documents)
    {
        lock (_gate)
        {
            Recover();
            if (Directory.Exists(_documents)) VerifyTree(_documents);

            var stage = Path.Combine(_root, ".memory-staging", Guid.NewGuid().ToString("N"));
            var backup = Path.Combine(_root, ".memory-recovery", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            WriteTree(stage, documents);

            if (Directory.Exists(_documents) && TreesEqual(stage, _documents))
            {
                DeleteDirectory(stage);
                return;
            }

            DurableJson.WriteAtomic(_transaction, new MemorySwap(_documents, stage, backup));
            if (Directory.Exists(_documents))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                Directory.Move(_documents, backup);
                _observer.OnBoundary(MemoryCommitBoundary.AfterOldStoreMoved);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_documents)!);
            Directory.Move(stage, _documents);
            _observer.OnBoundary(MemoryCommitBoundary.AfterNewStoreCommitted);
            DeleteDirectory(backup);
            File.Delete(_transaction);
        }
    }

    public void Recover()
    {
        if (!File.Exists(_transaction)) return;
        var swap = DurableJson.Read<MemorySwap>(_transaction);
        ValidateSwap(swap);
        if (Directory.Exists(swap.Target))
        {
            DeleteDirectory(swap.Stage);
            DeleteDirectory(swap.Backup);
        }
        else if (Directory.Exists(swap.Stage))
        {
            Directory.Move(swap.Stage, swap.Target);
            DeleteDirectory(swap.Backup);
        }
        else if (Directory.Exists(swap.Backup))
        {
            Directory.Move(swap.Backup, swap.Target);
        }
        else
        {
            throw new InvalidDataException("Memory swap transaction has no recoverable tree.");
        }

        File.Delete(_transaction);
    }

    private static void WriteTree(string root, IReadOnlyList<MemoryDocument> documents)
    {
        var ordered = documents.OrderBy(item => item.MemoryId, StringComparer.Ordinal).ToArray();
        DurableJson.WriteNew(
            Path.Combine(root, "catalog-v1.json"),
            new MemoryCatalog(1, ordered, DurableJson.Hash(ordered)));

        foreach (var document in ordered)
        {
            var folder = Path.Combine(root, "memories", SafeName(document.MemoryId));
            Directory.CreateDirectory(folder);
            WriteText(Path.Combine(folder, "memory.md"), RenderMemory(document));
            var revisions = Path.Combine(folder, "revisions");
            Directory.CreateDirectory(revisions);
            foreach (var revision in document.Revisions.OrderBy(item => item.RevisionNumber))
            {
                WriteText(Path.Combine(revisions, $"{revision.RevisionNumber:D6}.md"), RenderRevision(document, revision));
            }
        }

        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => (Path: path, Relative: Path.GetRelativePath(root, path).Replace('\\', '/')))
            .OrderBy(item => item.Relative, StringComparer.Ordinal)
            .ToArray();
        var manifest = new StringBuilder()
            .AppendLine("AIMEM-MEMORY-INTEGRITY v1")
            .AppendLine("Schema-Version: 1")
            .AppendLine("Revision-Mode: generated-and-manual");
        foreach (var file in files)
        {
            manifest.AppendLine($"File: {file.Relative} {HashFile(file.Path)}");
        }

        WriteText(Path.Combine(root, "integrity.manifest"), manifest.ToString());
    }

    private static string RenderMemory(MemoryDocument document)
    {
        var current = document.Current;
        return Normalize($"<!-- AIMEM-MEMORY v1 -->\nMemory-ID: {document.MemoryId}\nType: {Token(document.Kind)}\nStatus: {Token(current.Status)}\nProject-Key: {document.ProjectKey}\nRevision: {current.RevisionNumber}\nOrigin: {Token(current.Origin)}\nManual-Revision: {document.HasManualRevision.ToString().ToLowerInvariant()}\nContent-Hash: {current.ContentHash}\nSchema-Version: 1\n\n{current.Statement}");
    }

    private static string RenderRevision(MemoryDocument document, MemoryRevision revision)
    {
        var refs = string.Join(";", revision.Evidence.SelectMany(item =>
            item.RawRefs.Select(raw => $"{item.ConversationId}|{item.MessageId}|{item.SourceHash}|{raw}")));
        return Normalize($"<!-- AIMEM-MEMORY-REVISION v1 -->\nMemory-ID: {document.MemoryId}\nRevision-ID: {revision.RevisionId}\nRevision: {revision.RevisionNumber}\nStatus: {Token(revision.Status)}\nOrigin: {Token(revision.Origin)}\nCreated-UTC: {revision.CreatedUtc.ToUniversalTime():yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'}\nContent-Hash: {revision.ContentHash}\nReplaced-By: {revision.ReplacedByMemoryId ?? "none"}\nSource-Refs: {refs}\nSchema-Version: 1\n\n{revision.Statement}");
    }

    private static void VerifyTree(string root)
    {
        var manifest = Path.Combine(root, "integrity.manifest");
        if (!File.Exists(manifest)) throw new InvalidDataException("Memory integrity manifest is missing.");
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(manifest))
        {
            if (!line.StartsWith("File: ", StringComparison.Ordinal)) continue;
            var parts = line[6..].Split(" sha256:", 2, StringSplitOptions.None);
            if (parts.Length != 2 || !listed.Add(parts[0]))
            {
                throw new InvalidDataException("Memory integrity entry is invalid or duplicated.");
            }

            var path = Path.GetFullPath(Path.Combine(root, parts[0].Replace('/', Path.DirectorySeparatorChar)));
            var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(path)
                || HashFile(path) != "sha256:" + parts[1])
            {
                throw new InvalidDataException("Memory content integrity check failed.");
            }
        }

        var actual = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !string.Equals(path, manifest, StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'))
            .ToHashSet(StringComparer.Ordinal);
        if (listed.Count == 0 || !listed.SetEquals(actual))
        {
            throw new InvalidDataException("Memory integrity manifest does not cover the exact file set.");
        }
    }
    private static bool TreesEqual(string left, string right)
    {
        var a = Directory.EnumerateFiles(left, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(left, path), HashFile, StringComparer.Ordinal);
        var b = Directory.EnumerateFiles(right, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(right, path), HashFile, StringComparer.Ordinal);
        return a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var hash) && hash == pair.Value);
    }

    private static void WriteText(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough);
        var bytes = Utf8.GetBytes(Normalize(content));
        output.Write(bytes);
        output.Flush(true);
    }

    private static string SafeName(string value) =>
        "memory_" + Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(value))).ToLowerInvariant()[..24];

    private static string HashFile(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }

    private static string Token<T>(T value) where T : struct, Enum =>
        value.ToString().Replace("ProjectState", "project_state").Replace("RuleBased", "rule_based").ToLowerInvariant();

    private void ValidateSwap(MemorySwap swap)
    {
        var stagingRoot = Path.Combine(_root, ".memory-staging");
        var recoveryRoot = Path.Combine(_root, ".memory-recovery");
        if (!PathEquals(swap.Target, _documents)
            || !IsGuidChild(swap.Stage, stagingRoot)
            || !IsGuidChild(swap.Backup, recoveryRoot)
            || IsReparsePoint(stagingRoot)
            || IsReparsePoint(recoveryRoot)
            || IsReparsePoint(swap.Stage)
            || IsReparsePoint(swap.Backup))
        {
            throw new InvalidDataException("Memory swap transaction paths are unsafe.");
        }
    }

    private static bool IsGuidChild(string candidate, string expectedParent)
    {
        var full = Path.GetFullPath(candidate);
        var parent = Path.GetDirectoryName(full);
        return parent is not null
            && PathEquals(parent, Path.GetFullPath(expectedParent))
            && Guid.TryParseExact(Path.GetFileName(full), "N", out _);
    }

    private static bool PathEquals(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsReparsePoint(string path) =>
        Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    private static string Normalize(string value) => value.Replace("\r\n", "\n").Replace('\r', '\n');

    private static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
        Directory.Delete(path, true);
    }

    private sealed record MemoryCatalog(int SchemaVersion, MemoryDocument[] Documents, string ContentHash);
    private sealed record MemorySwap(string Target, string Stage, string Backup);
}

internal static class DurableJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static T Read<T>(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return JsonSerializer.Deserialize<T>(input, Options)
            ?? throw new InvalidDataException("Durable JSON state is unreadable.");
    }

    public static string Hash<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    public static void WriteAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        WriteNew(temp, value);
        File.Move(temp, path, true);
    }

    public static void WriteNew<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough);
        JsonSerializer.Serialize(output, value, Options);
        output.Flush(true);
    }
}
