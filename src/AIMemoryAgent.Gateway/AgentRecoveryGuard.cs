using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIMemoryAgent.Gateway;

internal sealed record AgentRecoveryDecision(
    bool Allowed,
    string? ErrorCode,
    string StateZhCn,
    int AttemptsInWindow,
    DateTime? NextAttemptUtc);

internal sealed class AgentRecoveryGuard
{
    internal const int MaximumAttempts = 3;
    internal static readonly TimeSpan AttemptWindow = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(5)
    ];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;
    private readonly object _gate = new();

    public AgentRecoveryGuard(string controlRoot)
    {
        Directory.CreateDirectory(controlRoot);
        _path = Path.Combine(Path.GetFullPath(controlRoot), "agent-recovery-v1.json");
    }

    public AgentRecoveryDecision Inspect(DateTime utcNow)
    {
        lock (_gate) return Decide(Load(utcNow), utcNow, mutate: false);
    }

    public AgentRecoveryDecision TryBeginAttempt(DateTime utcNow)
    {
        lock (_gate)
        {
            var state = Load(utcNow);
            var decision = Decide(state, utcNow, mutate: true);
            if (!decision.Allowed) return decision;

            var windowStarted = state.WindowStartedUtc is null || utcNow - state.WindowStartedUtc >= AttemptWindow
                ? utcNow
                : state.WindowStartedUtc.Value;
            var attempts = state.WindowStartedUtc is null || utcNow - state.WindowStartedUtc >= AttemptWindow
                ? 1
                : state.AttemptsInWindow + 1;
            var nextAttempt = utcNow + Backoff[Math.Min(attempts - 1, Backoff.Length - 1)];
            Save(new RecoveryState(1, windowStarted, attempts, utcNow, nextAttempt, null));
            return new AgentRecoveryDecision(true, null, "正在有限尝试启动后台 Agent", attempts, nextAttempt);
        }
    }

    public void RecordReady(DateTime utcNow)
    {
        lock (_gate)
        {
            var current = Load(utcNow);
            if (!current.Invalid && current.AttemptsInWindow == 0) return;
            Save(new RecoveryState(1, null, 0, null, null, utcNow));
        }
    }

    private static AgentRecoveryDecision Decide(RecoveryState state, DateTime utcNow, bool mutate)
    {
        if (state.Invalid)
            return new(false, "AGENT_RESTART_STATE_INVALID", "Agent 恢复状态损坏，已停止自动重启，请运行诊断", MaximumAttempts, utcNow + AttemptWindow);

        if (state.WindowStartedUtc is null || utcNow - state.WindowStartedUtc >= AttemptWindow)
            return new(true, null, "允许一次受限恢复尝试", 0, null);

        if (state.AttemptsInWindow >= MaximumAttempts)
        {
            var unlock = state.WindowStartedUtc.Value + AttemptWindow;
            return new(false, "AGENT_RESTART_LIMIT_REACHED", "Agent 多次异常终止，已停止自动重启以避免循环", state.AttemptsInWindow, unlock);
        }

        if (state.NextAttemptUtc is DateTime next && next > utcNow)
            return new(false, "AGENT_RESTART_BACKOFF_ACTIVE", "Agent 异常终止，正在安全退避，暂不重复启动", state.AttemptsInWindow, next);

        return new(true, null, "允许一次受限恢复尝试", state.AttemptsInWindow, null);
    }

    private RecoveryState Load(DateTime utcNow)
    {
        if (!File.Exists(_path)) return RecoveryState.Empty;
        try
        {
            var envelope = JsonSerializer.Deserialize<RecoveryEnvelope>(File.ReadAllText(_path), Json);
            if (envelope is null || envelope.SchemaVersion != 1 || envelope.ContentHash != Hash(envelope.State))
                return RecoveryState.InvalidState;
            return envelope.State;
        }
        catch
        {
            return RecoveryState.InvalidState;
        }
    }

    private void Save(RecoveryState state)
    {
        var envelope = new RecoveryEnvelope(1, state, Hash(state));
        var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(envelope, Json));
        File.Move(temp, _path, true);
    }

    private static string Hash(RecoveryState state) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state, Json)))).ToLowerInvariant();

    private sealed record RecoveryEnvelope(int SchemaVersion, RecoveryState State, string ContentHash);
    private sealed record RecoveryState(
        int SchemaVersion,
        DateTime? WindowStartedUtc,
        int AttemptsInWindow,
        DateTime? LastAttemptUtc,
        DateTime? NextAttemptUtc,
        DateTime? LastReadyUtc,
        bool Invalid = false)
    {
        public static RecoveryState Empty { get; } = new(1, null, 0, null, null, null);
        public static RecoveryState InvalidState { get; } = new(1, null, MaximumAttempts, null, null, null, true);
    }
}
