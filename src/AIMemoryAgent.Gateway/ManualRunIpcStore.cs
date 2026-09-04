using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIMemoryAgent.Extraction;

namespace AIMemoryAgent.Gateway;

internal enum ManualRunIpcState
{
    NotRunning,
    Requested,
    Running,
    Stopping,
    Completed,
    Stopped,
    Failed,
    Blocked,
    WaitingForLease,
    Stalled
}

internal enum ManualRunExecutorOwner
{
    None,
    Auto,
    Manual
}

internal enum ManualRunLeaseState
{
    None,
    Waiting,
    Owned,
    Released
}

internal sealed record ManualRunIpcStatus(
    int SchemaVersion,
    string? RunId,
    ManualRunIpcState State,
    DateTime? StartedUtc,
    DateTime UpdatedUtc,
    int TargetAtStart,
    int PendingAtStart,
    int BatchSize,
    int CurrentBatch,
    int Leased,
    int Scanned,
    int CandidateCreated,
    int MemoryUpdated,
    int Omitted,
    int Failed,
    int DurableCompleted,
    int PendingAfter,
    int DuringRunAdded,
    string? BlockedReason,
    long ElapsedMilliseconds,
    int ProtocolVersion = ManualRunIpcStore.CurrentProtocolVersion,
    string? RequestId = null,
    ManualRunExecutorOwner ExecutionOwner = ManualRunExecutorOwner.None,
    ManualRunLeaseState LeaseState = ManualRunLeaseState.None,
    DateTime? LastProgressUtc = null,
    int Obsolete = 0,
    ExtractionFailureDetail? FailureDetail = null)
{
    public bool IsValidDurableRun => ProtocolVersion == ManualRunIpcStore.CurrentProtocolVersion
        && !string.IsNullOrWhiteSpace(RunId)
        && !string.IsNullOrWhiteSpace(RequestId)
        && StartedUtc is not null
        && TargetAtStart > 0
        && PendingAtStart > 0
        && DurableCompleted >= 0
        && DurableCompleted <= TargetAtStart
        && Obsolete >= 0;
    public bool IsActive => IsValidDurableRun && State is ManualRunIpcState.Requested or ManualRunIpcState.WaitingForLease or ManualRunIpcState.Running or ManualRunIpcState.Stopping or ManualRunIpcState.Stalled;
    public bool CanStop => IsValidDurableRun && State is ManualRunIpcState.Requested or ManualRunIpcState.WaitingForLease or ManualRunIpcState.Running or ManualRunIpcState.Stalled;
}

internal sealed record ManualRunIpcCommand(
    int SchemaVersion,
    int ProtocolVersion,
    string CommandId,
    string? RunId,
    string Kind,
    int BatchSize,
    DateTime RequestedUtc);

internal sealed record ManualRunIpcAck(
    int SchemaVersion,
    int ProtocolVersion,
    string CommandId,
    bool Accepted,
    string? RunId,
    int TargetAtStart,
    int PendingAtStart,
    string? ErrorCode,
    int AgentProcessId,
    DateTime AcknowledgedUtc);

internal sealed record ManualRunIpcReadiness(
    int SchemaVersion,
    int ProtocolVersion,
    string InstanceId,
    string EndpointId,
    int ProcessId,
    string ExecutablePath,
    DateTime StartedUtc,
    DateTime UpdatedUtc,
    string State);

internal sealed record AgentIpcHealthSnapshot(
    bool AgentProcessAlive,
    bool AgentIpcReady,
    bool AgentProtocolCompatible,
    bool AgentHeartbeatFresh,
    int? AgentProcessId,
    int? AgentProtocolVersion,
    DateTime? LastReadyUtc,
    string StateZhCn,
    string? ErrorCode,
    bool AgentExecutablePresent,
    bool UnexpectedTerminationSuspected);

internal sealed class ManualRunIpcStore
{
    public const int CurrentProtocolVersion = 2;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _root;
    private readonly string _commands;
    private readonly string _acks;
    private readonly string _cancelled;
    private readonly string _statusPath;
    private readonly string _readinessPath;
    private readonly string _endpointId;
    private readonly object _gate = new();
    private readonly Mutex _processMutex;

    public ManualRunIpcStore(string controlRoot)
    {
        _root = Path.Combine(Path.GetFullPath(controlRoot), "manual-run-ipc-v2");
        _commands = Path.Combine(_root, "commands");
        _acks = Path.Combine(_root, "acks");
        _cancelled = Path.Combine(_root, "cancelled");
        _statusPath = Path.Combine(_root, "status.json");
        _readinessPath = Path.Combine(_root, "readiness.json");
        _endpointId = HashText(Path.GetFullPath(controlRoot).ToUpperInvariant())[..32];
        var mutexKey = HashText(_root.ToUpperInvariant())[..24];
        _processMutex = new Mutex(false, "Local\\AI-Memory-Manual-Run-" + mutexKey);
        Directory.CreateDirectory(_commands);
        Directory.CreateDirectory(_acks);
        Directory.CreateDirectory(_cancelled);
    }

    public string EndpointId => _endpointId;

    public ManualRunIpcStatus ReadStatus() => WithProcessLock(ReadStatusUnsafe);

    public void WriteStatus(ManualRunIpcStatus status) => WithProcessLock(() =>
    {
        ValidateStatus(status);
        WriteStatusUnsafe(status with { SchemaVersion = 2, ProtocolVersion = CurrentProtocolVersion });
        return true;
    });

    public ManualRunIpcStatus UpdateStatus(Func<ManualRunIpcStatus, ManualRunIpcStatus> update) => WithProcessLock(() =>
    {
        var next = update(ReadStatusUnsafe()) with { SchemaVersion = 2, ProtocolVersion = CurrentProtocolVersion };
        ValidateStatus(next);
        WriteStatusUnsafe(next);
        return next;
    });

    public ManualRunIpcCommand EnqueueStart(int batchSize)
    {
        var command = new ManualRunIpcCommand(2, CurrentProtocolVersion, Guid.NewGuid().ToString("N"), null, "start", Math.Max(1, batchSize), DateTime.UtcNow);
        Enqueue(command);
        return command;
    }

    public ManualRunIpcCommand EnqueueStop(string runId)
    {
        var command = new ManualRunIpcCommand(2, CurrentProtocolVersion, Guid.NewGuid().ToString("N"), runId, "stop", 0, DateTime.UtcNow);
        Enqueue(command);
        return command;
    }

    public IReadOnlyList<ManualRunIpcCommand> ReadCommands() => WithProcessLock<IReadOnlyList<ManualRunIpcCommand>>(() =>
    {
        var result = new List<ManualRunIpcCommand>();
        foreach (var path in Directory.EnumerateFiles(_commands, "*.json").OrderBy(value => value, StringComparer.Ordinal))
        {
            try
            {
                var envelope = JsonSerializer.Deserialize<CommandEnvelope>(File.ReadAllText(path), Json);
                if (envelope is not null && envelope.SchemaVersion == 2 && envelope.ContentHash == Hash(envelope.Command))
                    result.Add(envelope.Command);
            }
            catch { }
        }
        return result;
    });

    public void CompleteCommand(string commandId) => WithProcessLock(() =>
    {
        DeleteIfExists(Path.Combine(_commands, commandId + ".json"));
        return true;
    });

    public bool CancelUnacknowledgedCommand(string commandId) => WithProcessLock(() =>
    {
        if (File.Exists(Path.Combine(_acks, commandId + ".json"))) return false;
        var committed = ReadStatusUnsafe();
        if (committed.IsValidDurableRun && committed.RequestId == commandId) return false;
        WriteAtomic(Path.Combine(_cancelled, commandId + ".json"), new { schemaVersion = 1, commandId, cancelledUtc = DateTime.UtcNow });
        DeleteIfExists(Path.Combine(_commands, commandId + ".json"));
        return true;
    });
    public bool IsRequestCancelled(string commandId) => WithProcessLock(() => File.Exists(Path.Combine(_cancelled, commandId + ".json")));

    public void CompleteCancellation(string commandId) => WithProcessLock(() =>
    {
        DeleteIfExists(Path.Combine(_cancelled, commandId + ".json"));
        return true;
    });

    public bool TryCommitRunAndAck(ManualRunIpcCommand command, ManualRunIpcStatus status, ManualRunIpcAck ack) => WithProcessLock(() =>
    {
        if (File.Exists(Path.Combine(_cancelled, command.CommandId + ".json"))) return false;
        ValidateStatus(status);
        WriteStatusUnsafe(status with { SchemaVersion = 2, ProtocolVersion = CurrentProtocolVersion });
        try { WriteAtomic(Path.Combine(_acks, ack.CommandId + ".json"), new AckEnvelope(2, ack, Hash(ack))); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        DeleteIfExists(Path.Combine(_commands, command.CommandId + ".json"));
        return true;
    });
    public void WriteAck(ManualRunIpcAck ack) => WithProcessLock(() =>
    {
        WriteAtomic(Path.Combine(_acks, ack.CommandId + ".json"), new AckEnvelope(2, ack, Hash(ack)));
        return true;
    });

    public ManualRunIpcAck? ReadAck(string commandId) => WithProcessLock(() =>
    {
        var path = Path.Combine(_acks, commandId + ".json");
        if (File.Exists(path))
        {
            try
            {
                var envelope = JsonSerializer.Deserialize<AckEnvelope>(File.ReadAllText(path), Json);
                if (envelope is not null && envelope.SchemaVersion == 2 && envelope.ContentHash == Hash(envelope.Ack))
                    return envelope.Ack;
            }
            catch { }
        }
        var committed = ReadStatusUnsafe();
        if (!committed.IsValidDurableRun || committed.RequestId != commandId) return null;
        var agentProcessId = ReadReadinessUnsafe()?.ProcessId ?? 0;
        return new ManualRunIpcAck(2, CurrentProtocolVersion, commandId, true, committed.RunId,
            committed.TargetAtStart, committed.PendingAtStart, null, agentProcessId,
            committed.StartedUtc ?? committed.UpdatedUtc);
    });

    public void CompleteAck(string commandId) => WithProcessLock(() =>
    {
        DeleteIfExists(Path.Combine(_acks, commandId + ".json"));
        return true;
    });

    public void WriteReadiness(string instanceId, DateTime startedUtc, string executablePath, string state = "ready",
        int protocolVersion = CurrentProtocolVersion, DateTime? updatedUtc = null, string? endpointId = null) => WithProcessLock(() =>
    {
        var readiness = new ManualRunIpcReadiness(1, protocolVersion, instanceId, endpointId ?? _endpointId,
            Environment.ProcessId, Path.GetFullPath(executablePath), startedUtc, updatedUtc ?? DateTime.UtcNow, state);
        WriteAtomic(_readinessPath, new ReadinessEnvelope(1, readiness, Hash(readiness)));
        return true;
    });

    public void ClearReadiness(string instanceId) => WithProcessLock(() =>
    {
        var current = ReadReadinessUnsafe();
        if (current?.InstanceId == instanceId) DeleteIfExists(_readinessPath);
        return true;
    });

    public ManualRunIpcReadiness? ReadReadiness() => WithProcessLock(ReadReadinessUnsafe);

    public AgentIpcHealthSnapshot InspectHealth(string agentExecutablePath, string heartbeatPath)
    {
        var readiness = ReadReadiness();
        var heartbeat = ReadHeartbeat(heartbeatPath);
        var processId = readiness?.ProcessId ?? heartbeat.ProcessId;
        var processAlive = processId is int pid && IsProcessAlive(pid);
        var executablePresent = File.Exists(agentExecutablePath);
        var previouslyObserved = readiness is not null || heartbeat.Utc is not null;
        var heartbeatFresh = heartbeat.Utc is DateTime heartbeatUtc
            && DateTime.UtcNow - heartbeatUtc < TimeSpan.FromMinutes(3)
            && heartbeat.ProcessId == processId;
        var protocolCompatible = readiness is not null
            && readiness.ProtocolVersion == CurrentProtocolVersion
            && string.Equals(readiness.EndpointId, _endpointId, StringComparison.Ordinal);
        var readinessFresh = readiness is not null && DateTime.UtcNow - readiness.UpdatedUtc < TimeSpan.FromSeconds(4);
        var executableMatches = readiness is not null && PathsEqual(readiness.ExecutablePath, agentExecutablePath);
        var ready = processAlive && heartbeatFresh && protocolCompatible && readinessFresh && executableMatches
            && string.Equals(readiness!.State, "ready", StringComparison.Ordinal);
        var error = ready ? null
            : !processAlive && !executablePresent ? "AGENT_EXECUTABLE_MISSING_OR_QUARANTINED"
            : !processAlive && previouslyObserved ? "AGENT_PROCESS_TERMINATED_UNEXPECTEDLY"
            : !processAlive ? "AGENT_PROCESS_NOT_RUNNING"
            : !heartbeatFresh ? "AGENT_HEARTBEAT_STALE"
            : readiness is null || !readinessFresh ? "AGENT_IPC_NOT_READY"
            : !protocolCompatible ? "AGENT_IPC_PROTOCOL_MISMATCH"
            : !executableMatches ? "AGENT_IPC_ENDPOINT_OWNER_MISMATCH"
            : "AGENT_IPC_NOT_READY";
        var state = ready ? "IPC 已就绪"
            : processAlive && protocolCompatible ? "IPC 连接中断，正在重新连接"
            : processAlive ? "Agent 已运行，IPC 尚未就绪"
            : !executablePresent ? "Agent 进程异常终止，程序文件可能被安全软件阻止或隔离"
            : previouslyObserved ? "Agent 进程异常终止"
            : "Agent 未运行";
        return new AgentIpcHealthSnapshot(processAlive, ready, protocolCompatible, heartbeatFresh, processId,
            readiness?.ProtocolVersion, readiness?.UpdatedUtc, state, error, executablePresent,
            !processAlive && previouslyObserved);
    }

    public void RecoverAfterAgentRestart()
    {
        UpdateStatus(current =>
        {
            if (current.State == ManualRunIpcState.Stopping && current.IsValidDurableRun)
                return current with { State = ManualRunIpcState.Stopped, UpdatedUtc = DateTime.UtcNow, BlockedReason = "EXTRACTION_CANCELLED", ExecutionOwner = ManualRunExecutorOwner.None, LeaseState = ManualRunLeaseState.Released };
            if ((current.State is ManualRunIpcState.Requested or ManualRunIpcState.WaitingForLease or ManualRunIpcState.Running or ManualRunIpcState.Stopping or ManualRunIpcState.Stalled) && !current.IsValidDurableRun)
                return Empty("EXTRACTION_INVALID_PSEUDO_RUN");
            return current;
        });
    }

    public ManualRunIpcStatus MarkStalledIfNeeded(TimeSpan timeout)
    {
        var now = DateTime.UtcNow;
        return UpdateStatus(current =>
        {
            if (current.State != ManualRunIpcState.Running || !current.IsValidDurableRun) return current;
            var lastProgress = current.LastProgressUtc ?? current.UpdatedUtc;
            if (now - lastProgress < timeout) return current;
            return current with
            {
                State = ManualRunIpcState.Stalled,
                UpdatedUtc = now,
                BlockedReason = "EXTRACTION_MANUAL_RUN_STALLED"
            };
        });
    }
    public bool MarkStopping(string runId)
    {
        var changed = false;
        UpdateStatus(current =>
        {
            if (current.RunId != runId || !current.CanStop) return current;
            changed = true;
            return current with { State = ManualRunIpcState.Stopping, UpdatedUtc = DateTime.UtcNow };
        });
        return changed;
    }

    public ManualRunIpcStatus Empty(string? reason = null) => new(2, null, ManualRunIpcState.NotRunning, null, DateTime.UtcNow,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, reason, 0, CurrentProtocolVersion, null);

    private void Enqueue(ManualRunIpcCommand command) => WithProcessLock(() =>
    {
        WriteAtomic(Path.Combine(_commands, command.CommandId + ".json"), new CommandEnvelope(2, command, Hash(command)));
        return true;
    });

    private ManualRunIpcStatus ReadStatusUnsafe()
    {
        if (!File.Exists(_statusPath)) return Empty();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(_statusPath));
            var schema = document.RootElement.GetProperty("SchemaVersion").GetInt32();
            if (schema == 2)
            {
                var json = document.RootElement.GetRawText();
                var envelope = JsonSerializer.Deserialize<StatusEnvelope>(json, Json);
                if (envelope is not null && envelope.ContentHash == Hash(envelope.Status)) return envelope.Status;
                var legacy = JsonSerializer.Deserialize<LegacyStatusV2Envelope>(json, Json);
                if (legacy is null || legacy.ContentHash != Hash(legacy.Status)) return Empty("EXTRACTION_IPC_STATUS_INVALID");
                var value = legacy.Status;
                return new ManualRunIpcStatus(2, value.RunId, value.State, value.StartedUtc, value.UpdatedUtc,
                    value.TargetAtStart, value.PendingAtStart, value.BatchSize, value.CurrentBatch, value.Leased,
                    value.Scanned, value.CandidateCreated, value.MemoryUpdated, value.Omitted, value.Failed,
                    value.DurableCompleted, value.PendingAfter, value.DuringRunAdded, value.BlockedReason,
                    value.ElapsedMilliseconds, value.ProtocolVersion, value.RequestId, value.ExecutionOwner,
                    value.LeaseState, value.LastProgressUtc);
            }
            if (schema == 1)
            {
                var envelope = JsonSerializer.Deserialize<LegacyStatusEnvelope>(document.RootElement.GetRawText(), Json);
                if (envelope is null || envelope.ContentHash != Hash(envelope.Status)) return Empty("EXTRACTION_IPC_STATUS_INVALID");
                var value = envelope.Status;
                return new ManualRunIpcStatus(1, value.RunId, value.State, value.StartedUtc, value.UpdatedUtc,
                    value.TargetAtStart, value.PendingAtStart, value.BatchSize, value.CurrentBatch, value.Leased,
                    value.Scanned, value.CandidateCreated, value.MemoryUpdated, value.Omitted, value.Failed,
                    value.DurableCompleted, value.PendingAfter, value.DuringRunAdded, value.BlockedReason,
                    value.ElapsedMilliseconds, 1, null);
            }
            return Empty("EXTRACTION_IPC_PROTOCOL_MISMATCH");
        }
        catch { return Empty("EXTRACTION_IPC_STATUS_UNAVAILABLE"); }
    }

    private void WriteStatusUnsafe(ManualRunIpcStatus status) =>
        WriteAtomic(_statusPath, new StatusEnvelope(2, status, Hash(status)));

    private ManualRunIpcReadiness? ReadReadinessUnsafe()
    {
        if (!File.Exists(_readinessPath)) return null;
        try
        {
            var envelope = JsonSerializer.Deserialize<ReadinessEnvelope>(File.ReadAllText(_readinessPath), Json);
            return envelope is not null && envelope.SchemaVersion == 1 && envelope.ContentHash == Hash(envelope.Readiness)
                ? envelope.Readiness : null;
        }
        catch { return null; }
    }

    private static (int? ProcessId, DateTime? Utc) ReadHeartbeat(string path)
    {
        if (!File.Exists(path)) return (null, null);
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            return (json.RootElement.GetProperty("processId").GetInt32(), json.RootElement.GetProperty("utc").GetDateTime().ToUniversalTime());
        }
        catch { return (null, null); }
    }

    private static bool IsProcessAlive(int processId)
    {
        try { using var process = Process.GetProcessById(processId); return !process.HasExited; }
        catch { return false; }
    }

    private static bool PathsEqual(string first, string second)
    {
        try { return string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private static void ValidateStatus(ManualRunIpcStatus status)
    {
        if ((status.State is ManualRunIpcState.Requested or ManualRunIpcState.WaitingForLease or ManualRunIpcState.Running or ManualRunIpcState.Stopping or ManualRunIpcState.Stalled) && !status.IsValidDurableRun)
            throw new InvalidDataException("Active manual run status is incomplete.");
        if (status.DurableCompleted > status.TargetAtStart)
            throw new InvalidDataException("Manual run progress exceeds its immutable target.");
        if (status.Obsolete < 0)
            throw new InvalidDataException("Manual run obsolete count cannot be negative.");
    }

    private T WithProcessLock<T>(Func<T> action)
    {
        lock (_gate)
        {
            var entered = false;
            try
            {
                try { entered = _processMutex.WaitOne(TimeSpan.FromSeconds(5)); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered) throw new IOException("Manual run IPC state is busy.");
                return action();
            }
            finally { if (entered) _processMutex.ReleaseMutex(); }
        }
    }

    private static string Hash<T>(T value) => "sha256:" + HashText(JsonSerializer.Serialize(value, Json));
    private static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static void WriteAtomic<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json) + Environment.NewLine, new UTF8Encoding(false));
        File.Move(temporary, path, true);
    }

    private static void DeleteIfExists(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

    private sealed record StatusEnvelope(int SchemaVersion, ManualRunIpcStatus Status, string ContentHash);
    private sealed record CommandEnvelope(int SchemaVersion, ManualRunIpcCommand Command, string ContentHash);
    private sealed record AckEnvelope(int SchemaVersion, ManualRunIpcAck Ack, string ContentHash);
    private sealed record ReadinessEnvelope(int SchemaVersion, ManualRunIpcReadiness Readiness, string ContentHash);
    private sealed record LegacyStatusEnvelope(int SchemaVersion, LegacyStatus Status, string ContentHash);
    private sealed record LegacyStatusV2Envelope(int SchemaVersion, LegacyStatusV2 Status, string ContentHash);
    private sealed record LegacyStatusV2(
        int SchemaVersion, string? RunId, ManualRunIpcState State, DateTime? StartedUtc, DateTime UpdatedUtc,
        int TargetAtStart, int PendingAtStart, int BatchSize, int CurrentBatch, int Leased, int Scanned,
        int CandidateCreated, int MemoryUpdated, int Omitted, int Failed, int DurableCompleted, int PendingAfter,
        int DuringRunAdded, string? BlockedReason, long ElapsedMilliseconds, int ProtocolVersion,
        string? RequestId, ManualRunExecutorOwner ExecutionOwner, ManualRunLeaseState LeaseState,
        DateTime? LastProgressUtc)
    {
        public bool IsValidDurableRun => ProtocolVersion == CurrentProtocolVersion
            && !string.IsNullOrWhiteSpace(RunId)
            && !string.IsNullOrWhiteSpace(RequestId)
            && StartedUtc is not null
            && TargetAtStart > 0
            && PendingAtStart > 0
            && DurableCompleted >= 0
            && DurableCompleted <= TargetAtStart;
        public bool IsActive => IsValidDurableRun && State is ManualRunIpcState.Requested or ManualRunIpcState.WaitingForLease or ManualRunIpcState.Running or ManualRunIpcState.Stopping or ManualRunIpcState.Stalled;
        public bool CanStop => IsValidDurableRun && State is ManualRunIpcState.Requested or ManualRunIpcState.WaitingForLease or ManualRunIpcState.Running or ManualRunIpcState.Stalled;
    }
    private sealed record LegacyStatus(
        int SchemaVersion, string? RunId, ManualRunIpcState State, DateTime? StartedUtc, DateTime UpdatedUtc,
        int TargetAtStart, int PendingAtStart, int BatchSize, int CurrentBatch, int Leased, int Scanned,
        int CandidateCreated, int MemoryUpdated, int Omitted, int Failed, int DurableCompleted, int PendingAfter,
        int DuringRunAdded, string? BlockedReason, long ElapsedMilliseconds)
    {
        public bool IsActive => State is ManualRunIpcState.Requested or ManualRunIpcState.Running or ManualRunIpcState.Stopping;
        public bool CanStop => State is ManualRunIpcState.Requested or ManualRunIpcState.Running;
    }
}
