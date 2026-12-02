using System.Text;

namespace AIMemoryAgent.MemoryCore;

public sealed class VaultMemoryStore(string vaultRoot, string controlRoot, Action? revisionWritten = null,
    TimeProvider? clock = null) : IMemoryRepository
{
    private const FileAttributes PlaceholderAttributes = FileAttributes.Offline
        | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;
    private static readonly List<WeakReference<VaultMemoryStore>> OpenSnapshots = [];
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(vaultRoot));
    private readonly string _control = Path.TrimEndingDirectorySeparator(Path.GetFullPath(controlRoot));
    private readonly object _machineGate = new();
    private readonly object _snapshotGate = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private SortedDictionary<string, CachedDirectory> _directories = new(StringComparer.Ordinal);
    private long? _checkedAt;
    private VaultSnapshot? _snapshot;
    private string? _changeStamp;
    private long _revisionReads;
    private string? _machineId;

    public string Root => _root;
    internal long RevisionReads => Interlocked.Read(ref _revisionReads);

    public string MachineId
    {
        get
        {
            lock (_machineGate)
            {
                if (_machineId is not null) return _machineId;
                var path = Path.Combine(_control, "machine-id");
                if (!File.Exists(path))
                    WriteNew(path, Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("N")), acceptExisting: true);
                var id = File.ReadAllText(path, Encoding.ASCII);
                if (!VaultRevisionFormat.IsMachineId(id))
                    throw new InvalidDataException("本机 machine-id 无效。");
                return _machineId = id;
            }
        }
    }

    public IReadOnlyList<VaultMemory> ReadAll() => ReadSnapshot().Memories;

    public VaultMemory? ReadMemory(string memoryId)
    {
        if (!VaultRevisionFormat.IsMemoryId(memoryId)) return null;
        lock (_snapshotGate)
        {
            RefreshIfDue();
            return _directories.GetValueOrDefault(memoryId)?.Memory;
        }
    }

    public VaultSnapshot ReadSnapshot()
    {
        lock (_snapshotGate)
        {
            RefreshIfDue();
            if (_snapshot is not null) return _snapshot;
            var memories = new List<VaultMemory>();
            var diagnostics = new List<VaultDiagnostic>();
            var machines = new Dictionary<string, string>(StringComparer.Ordinal);
            var staleBefore = _clock.GetUtcNow().UtcDateTime.AddDays(-1);
            foreach (var (name, directory) in _directories)
            {
                foreach (var (fileName, file) in directory.Files)
                {
                    if (file.Diagnostic is not null) diagnostics.Add(file.Diagnostic);
                    if (IsTemporary(fileName) && file.Stamp.LastWriteUtc < staleBefore)
                        diagnostics.Add(new VaultDiagnostic(Path.Combine(name, fileName), "VAULT_STALE_TEMP", "有超过一天的临时文件。"));
                    if (file.Revision is not { } revision) continue;
                    var prefix = revision.MachineId[..8];
                    if (machines.TryGetValue(prefix, out var other) && other != revision.MachineId)
                        diagnostics.Add(new VaultDiagnostic(Path.Combine(name, fileName), "VAULT_MACHINE_PREFIX_COLLISION",
                            "有不同机器使用了相同的机器 ID 前缀。"));
                    machines.TryAdd(prefix, revision.MachineId);
                }
                diagnostics.AddRange(directory.Diagnostics);
                if (directory.Memory is not null) memories.Add(directory.Memory);
            }
            return _snapshot = new VaultSnapshot(memories.AsReadOnly(), diagnostics.AsReadOnly());
        }
    }

    private void RefreshIfDue()
    {
        if (_checkedAt is long last && _clock.GetElapsedTime(last) < TimeSpan.FromSeconds(60)) return;
        if (_checkedAt is null)
        {
            lock (OpenSnapshots)
            {
                OpenSnapshots.RemoveAll(reference => !reference.TryGetTarget(out var target) || ReferenceEquals(target, this));
                OpenSnapshots.Add(new(this));
            }
        }

        var root = new DirectoryInfo(Path.Combine(_root, "memories"));
        var updated = new SortedDictionary<string, CachedDirectory>(StringComparer.Ordinal);
        foreach (var directory in root.Exists ? root.EnumerateDirectories() : [])
        {
            var name = directory.Name;
            if (!VaultRevisionFormat.IsMemoryId(name))
            {
                updated[name] = new CachedDirectory(new(StringComparer.Ordinal), null,
                    [new VaultDiagnostic(name, "VAULT_INVALID_MEMORY_ID", "记忆目录名无效。")]);
                continue;
            }
            var old = _directories.GetValueOrDefault(name);
            var files = new SortedDictionary<string, CachedFile>(StringComparer.Ordinal);
            foreach (var file in directory.EnumerateFiles())
            {
                var stamp = Stamp(file);
                var existing = old?.Files.GetValueOrDefault(file.Name);
                files[file.Name] = existing is not null && existing.Stamp == stamp && !existing.Retry
                    ? existing : ReadRevision(name, file, stamp);
            }
            updated[name] = old is not null && files.SequenceEqual(old.Files) ? old : MergeDirectory(name, files);
        }
        _directories = updated;
        _checkedAt = _clock.GetTimestamp();
        _snapshot = null;
        _changeStamp = null;
    }

    private static FileStamp Stamp(FileInfo file)
    {
        var attributes = file.Attributes;
        return new FileStamp(file.LastWriteTimeUtc, attributes,
            (attributes & PlaceholderAttributes) != 0 || !VaultRevisionFormat.IsRevisionName(file.Name) ? 0 : file.Length);
    }

    private CachedFile ReadRevision(string directory, FileInfo file, FileStamp stamp)
    {
        var path = Path.Combine(directory, file.Name);
        if (IsTemporary(file.Name)) return new(stamp);
        if (!VaultRevisionFormat.IsRevisionName(file.Name))
            return new(stamp, Diagnostic: new(path, "VAULT_INVALID_NAME", "文件名不符合 Vault 修订格式。"));
        if ((stamp.Attributes & PlaceholderAttributes) != 0 || stamp.Length == 0)
            return new(stamp, Diagnostic: new(path, "VAULT_PLACEHOLDER", "有云盘文件尚未下载到本机。"));
        try
        {
            Interlocked.Increment(ref _revisionReads);
            var revision = VaultRevisionFormat.Decode(File.ReadAllBytes(file.FullName));
            if (revision.MemoryId != directory || VaultRevisionFormat.FileName(revision) != file.Name)
                throw new InvalidDataException("文件名或目录与修订头部不一致。");
            return new(stamp, revision);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return new(stamp, Diagnostic: new(path, "VAULT_INVALID_REVISION", "无法读取或验证这份记忆修订。"),
                Retry: exception is IOException or UnauthorizedAccessException);
        }
    }

    private static CachedDirectory MergeDirectory(string name, SortedDictionary<string, CachedFile> files)
    {
        var diagnostics = new List<VaultDiagnostic>();
        var memory = VaultGraph.Merge(files.Values.Select(file => file.Revision).OfType<VaultRevision>(), hash =>
            diagnostics.Add(new VaultDiagnostic(name + "/" + hash, "VAULT_INVALID_HISTORY", "记忆类型、项目或因果关系不一致。")));
        return new(files, memory, diagnostics);
    }

    public string ChangeStamp()
    {
        lock (_snapshotGate)
        {
            RefreshIfDue();
            return _changeStamp ??= Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(
                string.Join('\n', RevisionStamps().Select(item => FormattableString.Invariant(
                    $"{item.Path}|{(int)item.Stamp.Attributes}|{item.Stamp.LastWriteUtc.Ticks}|{item.Stamp.Length}")).Prepend(_root)))));
        }
    }

    public DateTime LatestWriteUtc()
    {
        lock (_snapshotGate)
        {
            RefreshIfDue();
            return RevisionStamps().Select(item => item.Stamp.LastWriteUtc).DefaultIfEmpty(DateTime.UnixEpoch).Max();
        }
    }

    private IEnumerable<(string Path, FileStamp Stamp)> RevisionStamps() =>
        _directories.SelectMany(directory => directory.Value.Files.Where(file => VaultRevisionFormat.IsRevisionName(file.Key))
            .Select(file => ($"{directory.Key}/{file.Key}", file.Value.Stamp)));

    private void RememberAppend(string path, VaultRevision revision)
    {
        lock (_snapshotGate)
        {
            if (_checkedAt is null) return;
            var file = new FileInfo(path);
            if (!file.Exists) return;
            var stamp = Stamp(file);
            var files = _directories.GetValueOrDefault(revision.MemoryId)?.Files ?? new(StringComparer.Ordinal);
            if (files.TryGetValue(file.Name, out var previous) && previous.Stamp == stamp && previous.Revision is not null) return;
            files[file.Name] = (stamp.Attributes & PlaceholderAttributes) == 0 && stamp.Length > 0
                ? new CachedFile(stamp, revision) : ReadRevision(revision.MemoryId, file, stamp);
            _directories[revision.MemoryId] = MergeDirectory(revision.MemoryId, files);
            _snapshot = null;
            _changeStamp = null;
        }
    }

    public VaultAppendResult Append(VaultRevision revision)
    {
        var (canonical, bytes) = VaultRevisionFormat.Encode(revision);
        var path = Path.Combine(_root, "memories", canonical.MemoryId, VaultRevisionFormat.FileName(canonical));
        var written = false;
        if (!CheckExisting(path, bytes, acceptExisting: false))
        {
            WriteNew(Path.Combine(_root, "vault.json"), """{"format":"aimem-vault-v2"}"""u8.ToArray(), acceptExisting: true);
            written = WriteNew(path, bytes, acceptExisting: false);
        }
        // Other instances on this machine may be indexing the same Vault.
        VaultMemoryStore[] readers;
        lock (OpenSnapshots)
        {
            OpenSnapshots.RemoveAll(reference => !reference.TryGetTarget(out _));
            readers = OpenSnapshots.Select(reference => reference.TryGetTarget(out var reader) ? reader : null)
                .OfType<VaultMemoryStore>().Where(reader => reader._root.Equals(_root, StringComparison.OrdinalIgnoreCase)
                    && reader._control.Equals(_control, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        foreach (var reader in readers) reader.RememberAppend(path, canonical);
        if (written) revisionWritten?.Invoke();
        return new VaultAppendResult(canonical, written);
    }

    private sealed record FileStamp(DateTime LastWriteUtc, FileAttributes Attributes, long Length);
    private sealed record CachedFile(FileStamp Stamp, VaultRevision? Revision = null, VaultDiagnostic? Diagnostic = null, bool Retry = false);
    private sealed record CachedDirectory(SortedDictionary<string, CachedFile> Files, VaultMemory? Memory, IReadOnlyList<VaultDiagnostic> Diagnostics);

    private static bool IsTemporary(string name) => name.StartsWith('.') && name.EndsWith(".tmp", StringComparison.Ordinal);

    private static bool CheckExisting(string target, byte[] bytes, bool acceptExisting)
    {
        var file = new FileInfo(target);
        if (!file.Exists) return false;
        if (acceptExisting) return true;
        if ((file.Attributes & PlaceholderAttributes) != 0 || file.Length != bytes.Length
            || !File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
            throw new IOException("Vault 修订目标存在且内容不同或尚不可读。");
        return true;
    }

    private static bool WriteNew(string target, byte[] bytes, bool acceptExisting)
    {
        if (CheckExisting(target, bytes, acceptExisting)) return false;
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                File.SetAttributes(temporary, FileAttributes.Hidden | FileAttributes.Temporary);
                stream.Write(bytes);
                stream.Flush(true);
            }

            File.SetAttributes(temporary, FileAttributes.Normal);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temporary, target, overwrite: false);
                    return true;
                }
                catch (IOException) when (CheckExisting(target, bytes, acceptExisting)) { return false; }
                catch (IOException exception) when (attempt < 3 && (exception.HResult & 0xffff) is 32 or 33)
                {
                    Thread.Sleep(25 * (attempt + 1));
                }
            }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
