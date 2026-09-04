using System.Text.Json;
using AIMemoryAgent.Extraction;

namespace AIMemoryAgent.Gateway;

internal enum AutoExtractionCycleState
{
    Running,
    Completed,
    Paused,
    Failed,
    YieldedToManual,
    WaitingForEligibility
}

internal sealed record AutoExtractionIpcStatus(
    int SchemaVersion,
    string CycleId,
    AutoExtractionCycleState State,
    DateTime StartedUtc,
    DateTime UpdatedUtc,
    int BatchSize,
    int CurrentBatch,
    int Scanned,
    int CandidateCreated,
    int MemoryUpdated,
    int Omitted,
    int Failed,
    int DurableCompleted,
    int PendingAtStart,
    int PendingAfter,
    string? BlockedReason,
    long ElapsedMilliseconds,
    DateTime? LastProgressUtc,
    int Obsolete = 0,
    ExtractionFailureDetail? FailureDetail = null)
{
    public bool IsValid => SchemaVersion == AutoExtractionStatusStore.CurrentSchemaVersion &&
        !string.IsNullOrWhiteSpace(CycleId) && BatchSize > 0 && Scanned >= 0 &&
        CandidateCreated >= 0 && MemoryUpdated >= 0 && Omitted >= 0 && Failed >= 0 &&
        DurableCompleted >= 0 && DurableCompleted <= Scanned && PendingAtStart >= 0 && PendingAfter >= 0 &&
        ElapsedMilliseconds >= 0 && Obsolete >= 0;

    public bool IsActive => IsValid && State == AutoExtractionCycleState.Running;
}

internal sealed class AutoExtractionStatusStore
{
    public const int CurrentSchemaVersion = 1;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;
    private readonly object _gate = new();

    public AutoExtractionStatusStore(string controlRoot)
    {
        _path = Path.Combine(Path.GetFullPath(controlRoot), "auto-extraction-status-v1.json");
    }

    public AutoExtractionIpcStatus? Read()
    {
        lock (_gate) return ReadUnsafe();
    }

    public AutoExtractionIpcStatus MarkYieldedToManual(string runId, int currentPending, int batchSize)
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            var current = ReadUnsafe() ?? new AutoExtractionIpcStatus(CurrentSchemaVersion,
                "manual-yield-" + runId, AutoExtractionCycleState.YieldedToManual, now, now,
                Math.Max(1, batchSize), 0, 0, 0, 0, 0, 0, 0,
                Math.Max(0, currentPending), Math.Max(0, currentPending), null, 0, null);
            var next = current with
            {
                State = AutoExtractionCycleState.YieldedToManual,
                UpdatedUtc = now,
                PendingAfter = Math.Max(0, currentPending),
                BlockedReason = null
            };
            WriteUnsafe(next);
            return next;
        }
    }

    public AutoExtractionIpcStatus? MarkManualReleased(int currentPending)
    {
        lock (_gate)
        {
            var current = ReadUnsafe();
            if (current?.State != AutoExtractionCycleState.YieldedToManual) return current;
            var next = current with
            {
                State = AutoExtractionCycleState.WaitingForEligibility,
                UpdatedUtc = DateTime.UtcNow,
                PendingAfter = Math.Max(0, currentPending),
                BlockedReason = null
            };
            WriteUnsafe(next);
            return next;
        }
    }

    public void TryWrite(AutoExtractionIpcStatus value)
    {
        if (!value.IsValid) return;
        lock (_gate)
        {
            WriteUnsafe(value);
        }
    }

    private AutoExtractionIpcStatus? ReadUnsafe()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            var value = JsonSerializer.Deserialize<AutoExtractionIpcStatus>(File.ReadAllText(_path));
            return value?.IsValid == true ? value : null;
        }
        catch { return null; }
    }

    private void WriteUnsafe(AutoExtractionIpcStatus value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json) + Environment.NewLine);
            File.Move(temporary, _path, true);
        }
        catch
        {
            // Progress telemetry is disposable and must never block extraction.
        }
    }
}
