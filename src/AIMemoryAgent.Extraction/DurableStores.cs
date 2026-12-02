using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIMemoryAgent.MemoryCore;

namespace AIMemoryAgent.Extraction;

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

public static class DurableJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static T Read<T>(string path, FileShare share = FileShare.Read)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, share);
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
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try { File.Move(temp, path, true); break; }
                catch (Exception exception) when (attempt < 3
                    && exception is IOException or UnauthorizedAccessException
                    && (exception.HResult & 0xffff) is 5 or 32 or 33)
                {
                    Thread.Sleep(20 * (attempt + 1));
                }
            }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static void WriteNew<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough);
        JsonSerializer.Serialize(output, value, Options);
        output.Flush(true);
    }
}
