using AIMemoryAgent.Access;

namespace AIMemoryAgent.Presentation;

public sealed record ExtractionRatePresentation(
    double CurrentItemsPerSecond,
    double AverageItemsPerSecond,
    TimeSpan? Eta,
    string EtaZhCn,
    string? NoProgressReasonZhCn);

public sealed record ManualProgressPresentation(
    ManualRunProgressView Snapshot,
    double Percentage,
    ExtractionRatePresentation Rate);

public sealed record AutoProgressPresentation(
    AutoExtractionProgressView? Snapshot,
    int CurrentPending,
    ExtractionRatePresentation Rate);

public sealed class ManualProgressTracker
{
    private readonly object _gate = new();
    private readonly RollingCounterRate _rate = new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2));
    private string? _runId;
    private int _targetAtStart;
    private ManualRunProgressView? _stable;

    public ManualProgressPresentation? Observe(ManualRunProgressView? snapshot, bool agentReady, DateTime utcNow)
    {
        lock (_gate) return ObserveCore(snapshot, agentReady, utcNow);
    }

    private ManualProgressPresentation? ObserveCore(ManualRunProgressView? snapshot, bool agentReady, DateTime utcNow)
    {
        if (!IsValid(snapshot))
        {
            if (_stable is null) return null;
            if (_stable.IsActive && !agentReady)
                _stable = _stable with
                {
                    StateZhCn = "连接中断，正在重新连接",
                    CanStop = false,
                    ConnectionInterrupted = true,
                    IpcStateZhCn = "Agent IPC 不可用"
                };
            return Present(_stable, agentReady, utcNow);
        }

        if (!string.Equals(_runId, snapshot!.RunId, StringComparison.Ordinal))
        {
            _runId = snapshot.RunId;
            _targetAtStart = snapshot.TargetAtStart;
            _stable = snapshot;
            _rate.Reset(snapshot.StartedUtc ?? utcNow, 0);
        }
        else
        {
            _stable = Stabilize(_stable!, snapshot, _targetAtStart);
        }

        return Present(_stable!, agentReady, utcNow);
    }

    private ManualProgressPresentation Present(ManualRunProgressView snapshot, bool agentReady, DateTime utcNow)
    {
        var rolling = _rate.Observe(snapshot.DurableCompleted, utcNow);
        var elapsed = snapshot.StartedUtc is null ? snapshot.Elapsed :
            snapshot.IsActive ? utcNow - snapshot.StartedUtc.Value : snapshot.Elapsed;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        var average = elapsed.TotalSeconds <= 0 ? 0 : snapshot.DurableCompleted / elapsed.TotalSeconds;
        var paused = !snapshot.IsActive || snapshot.ConnectionInterrupted || snapshot.IsStalled ||
            snapshot.StateZhCn.Contains("停止", StringComparison.Ordinal) || snapshot.BlockedReason is not null || !agentReady;
        var current = paused ? 0 : rolling;
        var remaining = Math.Max(0, _targetAtStart - snapshot.DurableCompleted);
        TimeSpan? eta = !paused && current >= 0.05 ? TimeSpan.FromSeconds(remaining / current) : null;
        var reason = ProgressReason(snapshot, agentReady, current);
        var rate = new ExtractionRatePresentation(current, average, eta,
            eta is null ? "暂无法估算" : FormatDuration(eta.Value), reason);
        var percentage = _targetAtStart <= 0 ? 0 : Math.Clamp(snapshot.DurableCompleted * 100d / _targetAtStart, 0, 100);
        return new ManualProgressPresentation(snapshot, percentage, rate);
    }

    private static ManualRunProgressView Stabilize(ManualRunProgressView current, ManualRunProgressView next, int target) => next with
    {
        StartedUtc = current.StartedUtc ?? next.StartedUtc,
        TargetAtStart = target,
        PendingAtStart = current.PendingAtStart > 0 ? current.PendingAtStart : next.PendingAtStart,
        Leased = Math.Max(current.Leased, next.Leased),
        Scanned = Math.Max(current.Scanned, next.Scanned),
        CandidateCreated = Math.Max(current.CandidateCreated, next.CandidateCreated),
        MemoryUpdated = Math.Max(current.MemoryUpdated, next.MemoryUpdated),
        Omitted = Math.Max(current.Omitted, next.Omitted),
        Failed = Math.Max(current.Failed, next.Failed),
        DurableCompleted = Math.Min(target, Math.Max(current.DurableCompleted, next.DurableCompleted)),
        DuringRunAdded = Math.Max(current.DuringRunAdded, next.DuringRunAdded),
        CurrentBatch = Math.Max(current.CurrentBatch, next.CurrentBatch),
        Elapsed = current.Elapsed > next.Elapsed ? current.Elapsed : next.Elapsed,
        LastProgressAt = Later(current.LastProgressAt, next.LastProgressAt)
    };

    private static string? ProgressReason(ManualRunProgressView snapshot, bool agentReady, double current)
    {
        if (!agentReady || snapshot.ConnectionInterrupted) return "连接中断，已保留最后一次耐久进度";
        if (snapshot.IsStalled) return "进度停滞，正在等待安全恢复";
        if (snapshot.StateZhCn.Contains("停止", StringComparison.Ordinal)) return "任务正在安全停止";
        if (snapshot.BlockedReason is not null) return $"当前受阻；技术代码：{snapshot.BlockedReason}";
        if (!snapshot.IsActive) return "本轮任务已结束";
        if (current <= 0) return "等待下一次耐久批次提交";
        return null;
    }

    private static bool IsValid(ManualRunProgressView? value) => value is not null &&
        !string.IsNullOrWhiteSpace(value.RunId) && value.TargetAtStart > 0 &&
        value.DurableCompleted >= 0 && value.DurableCompleted <= value.TargetAtStart;

    private static DateTime? Later(DateTime? left, DateTime? right) =>
        left is null ? right : right is null ? left : left > right ? left : right;

    internal static string FormatDuration(TimeSpan value)
    {
        if (value < TimeSpan.Zero) value = TimeSpan.Zero;
        if (value.TotalHours >= 1) return $"{(int)value.TotalHours}小时{value.Minutes}分钟";
        if (value.TotalMinutes >= 1) return $"{(int)value.TotalMinutes}分{value.Seconds}秒";
        return $"{Math.Max(0, (int)Math.Ceiling(value.TotalSeconds))}秒";
    }
}

public sealed class AutoProgressTracker
{
    private readonly object _gate = new();
    private readonly RollingCounterRate _rate = new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2));
    private string? _cycleId;
    private AutoExtractionProgressView? _stable;

    public AutoProgressPresentation Observe(AutoExtractionProgressView? snapshot, int currentPending, bool agentReady, DateTime utcNow)
    {
        lock (_gate) return ObserveCore(snapshot, currentPending, agentReady, utcNow);
    }

    private AutoProgressPresentation ObserveCore(AutoExtractionProgressView? snapshot, int currentPending, bool agentReady, DateTime utcNow)
    {
        if (snapshot is not null && !string.IsNullOrWhiteSpace(snapshot.CycleId))
        {
            if (!string.Equals(_cycleId, snapshot.CycleId, StringComparison.Ordinal))
            {
                _cycleId = snapshot.CycleId;
                _stable = snapshot;
                _rate.Reset(snapshot.StartedUtc, 0);
            }
            else
            {
                _stable = Stabilize(_stable!, snapshot);
            }
        }

        if (_stable is null)
            return new AutoProgressPresentation(null, currentPending,
                new ExtractionRatePresentation(0, 0, null, "不适用",
                    agentReady ? "尚无自动整理 cycle 记录" : "后台 Agent 未运行或 IPC 不可用"));

        var rolling = _rate.Observe(_stable.DurableCompleted, utcNow);
        var elapsed = _stable.IsActive ? utcNow - _stable.StartedUtc : _stable.Elapsed;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        var average = elapsed.TotalSeconds <= 0 ? 0 : _stable.DurableCompleted / elapsed.TotalSeconds;
        var current = _stable.IsActive && agentReady && !_stable.ConnectionInterrupted && _stable.BlockedReason is null
            ? rolling : 0;
        var reason = !agentReady || _stable.ConnectionInterrupted ? "连接中断，已保留最后一次 Auto cycle 进度"
            : _stable.BlockedReason is not null ? $"自动整理已暂停；技术代码：{_stable.BlockedReason}"
            : !_stable.IsActive ? "本轮自动整理已结束"
            : current <= 0 ? "等待下一次耐久批次提交"
            : null;
        return new AutoProgressPresentation(_stable, currentPending,
            new ExtractionRatePresentation(current, average, null, "不适用", reason));
    }

    private static AutoExtractionProgressView Stabilize(AutoExtractionProgressView current, AutoExtractionProgressView next) => next with
    {
        StartedUtc = current.StartedUtc,
        Scanned = Math.Max(current.Scanned, next.Scanned),
        CandidateCreated = Math.Max(current.CandidateCreated, next.CandidateCreated),
        MemoryUpdated = Math.Max(current.MemoryUpdated, next.MemoryUpdated),
        Omitted = Math.Max(current.Omitted, next.Omitted),
        Failed = Math.Max(current.Failed, next.Failed),
        DurableCompleted = Math.Max(current.DurableCompleted, next.DurableCompleted),
        CurrentBatch = Math.Max(current.CurrentBatch, next.CurrentBatch),
        LastProgressAt = Later(current.LastProgressAt, next.LastProgressAt)
    };

    private static DateTime? Later(DateTime? left, DateTime? right) =>
        left is null ? right : right is null ? left : left > right ? left : right;
}

internal sealed class RollingCounterRate
{
    private readonly TimeSpan _window;
    private readonly TimeSpan _noProgressAfter;
    private readonly Queue<(DateTime At, int Counter)> _samples = new();
    private int _lastCounter;
    private DateTime? _lastAdvanceUtc;

    public RollingCounterRate(TimeSpan window, TimeSpan noProgressAfter)
    {
        _window = window;
        _noProgressAfter = noProgressAfter;
    }

    public void Reset(DateTime startedUtc, int counter)
    {
        _samples.Clear();
        _samples.Enqueue((startedUtc, counter));
        _lastCounter = counter;
        _lastAdvanceUtc = null;
    }

    public double Observe(int counter, DateTime utcNow)
    {
        counter = Math.Max(_lastCounter, counter);
        if (counter > _lastCounter) _lastAdvanceUtc = utcNow;
        _lastCounter = counter;
        if (_samples.Count == 0 || utcNow > _samples.Last().At)
            _samples.Enqueue((utcNow, counter));

        var cutoff = utcNow - _window;
        while (_samples.Count > 2 && _samples.ElementAt(1).At <= cutoff) _samples.Dequeue();
        if (_lastAdvanceUtc is null || utcNow - _lastAdvanceUtc > _noProgressAfter) return 0;
        var first = _samples.Peek();
        var last = _samples.Last();
        var seconds = (last.At - first.At).TotalSeconds;
        return seconds <= 0 ? 0 : Math.Max(0, last.Counter - first.Counter) / seconds;
    }
}
