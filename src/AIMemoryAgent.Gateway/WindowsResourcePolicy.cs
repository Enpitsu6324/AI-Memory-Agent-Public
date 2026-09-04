using System.Diagnostics;
using System.Runtime.InteropServices;
using AIMemoryAgent.Access;
using AIMemoryAgent.Extraction;

namespace AIMemoryAgent.Gateway;

public interface ILastUserInputSource
{
    bool TryGetIdleTime(out TimeSpan idleTime);
}

public sealed class WindowsLastUserInputSource : ILastUserInputSource
{
    public bool TryGetIdleTime(out TimeSpan idleTime)
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
        {
            idleTime = TimeSpan.Zero;
            return false;
        }

        idleTime = TimeSpan.FromMilliseconds(ElapsedMilliseconds(unchecked((uint)Environment.TickCount), info.Time));
        return true;
    }

    public static uint ElapsedMilliseconds(uint currentTick, uint lastInputTick) =>
        unchecked(currentTick - lastInputTick);

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size; public uint Time; }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);
}

public sealed class WindowsWorkloadDetector : IWorkloadDetector
{
    private readonly Func<ProductSettings> _settingsProvider;
    private readonly ILastUserInputSource _lastUserInput;
    private readonly Func<DateTime> _clock;
    private readonly object _gate = new();
    private ulong _lastIdle;
    private ulong _lastKernel;
    private ulong _lastUser;
    private DateTime _lastObservedUtc;
    private ExtractionResourceSnapshot? _cached;
    private DateTime _lastProcessScanUtc;
    private IReadOnlySet<string> _cachedWorkloads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public WindowsWorkloadDetector(Func<ProductSettings> settingsProvider, ILastUserInputSource? lastUserInput = null, Func<DateTime>? clock = null)
    {
        _settingsProvider = settingsProvider;
        _lastUserInput = lastUserInput ?? new WindowsLastUserInputSource();
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public ExtractionResourceSnapshot Observe(int pendingCount)
    {
        lock (_gate)
        {
            var now = _clock();
            if (_cached is not null && now - _lastObservedUtc < TimeSpan.FromMilliseconds(750))
                return _cached with { PendingCount = pendingCount };
            var settings = _settingsProvider();
            var cpu = ObserveCpu();
            var memory = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            var memoryOk = GlobalMemoryStatusEx(ref memory);
            var idleSourceAvailable = _lastUserInput.TryGetIdleTime(out var idleTime);
            var idle = idleSourceAvailable ? Math.Max(0, idleTime.TotalSeconds) : 0;
            if (!settings.DetectHeavyProcesses)
            {
                _cachedWorkloads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
            else if (now - _lastProcessScanUtc >= TimeSpan.FromSeconds(5))
            {
                var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var heavy = settings.HeavyProcessNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (heavy.Count > 0)
                {
                    foreach (var process in Process.GetProcesses())
                    {
                        try { if (heavy.Contains(process.ProcessName)) running.Add(process.ProcessName); }
                        catch { }
                        finally { process.Dispose(); }
                    }
                }
                _cachedWorkloads = running;
                _lastProcessScanUtc = now;
            }
            var available = memoryOk ? checked((long)Math.Min(memory.AvailablePhysical, long.MaxValue)) : 0L;
            var pressurePercent = memoryOk ? memory.MemoryLoad : 100;
            _cached = new ExtractionResourceSnapshot(cpu, available,
                !memoryOk || pressurePercent >= settings.MaximumMemoryPressurePercent,
                0, long.MaxValue, !idleSourceAvailable || idle < settings.UserIdleMinutes * 60, IsOnBattery(), pendingCount, _cachedWorkloads,
                idle, pressurePercent, idleSourceAvailable);
            _lastObservedUtc = now;
            return _cached;
        }
    }

    private double ObserveCpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 100;
        var i = ToUInt64(idle); var k = ToUInt64(kernel); var u = ToUInt64(user);
        var idleDelta = i - _lastIdle; var totalDelta = k - _lastKernel + u - _lastUser;
        _lastIdle = i; _lastKernel = k; _lastUser = u;
        return totalDelta == 0 ? 0 : Math.Clamp(100.0 * (totalDelta - idleDelta) / totalDelta, 0, 100);
    }

    private static ulong ToUInt64(FileTime time) => ((ulong)time.High << 32) | time.Low;
    private static bool IsOnBattery() => GetSystemPowerStatus(out var status) && status.AcLineStatus == 0;
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { public uint Low; public uint High; }
    [StructLayout(LayoutKind.Sequential)] private struct SystemPowerStatus { public byte AcLineStatus; public byte BatteryFlag; public byte BatteryLifePercent; public byte Reserved; public uint BatteryLifeTime; public uint BatteryFullLifeTime; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)] private struct MemoryStatusEx { public uint Length; public uint MemoryLoad; public ulong TotalPhysical; public ulong AvailablePhysical; public ulong TotalPageFile; public ulong AvailablePageFile; public ulong TotalVirtual; public ulong AvailableVirtual; public ulong AvailableExtendedVirtual; }
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", CharSet = CharSet.Auto)] private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}

public sealed record AutoExtractionPlan(int MaximumItems, bool UseLowProcessPriority, string ModeZhCn);

public static class AdaptiveExtractionPlanner
{
    public static AutoExtractionPlan Select(ProductSettings settings, ExtractionResourceSnapshot snapshot)
    {
        var active = !snapshot.UserIdleSourceAvailable || snapshot.UserActive;
        var lowPriority = settings.ExtractionPolicy == ExtractionPolicyMode.LightLoad && active;
        var maximum = lowPriority
            ? Math.Clamp(settings.ActiveUserBatchSize, 1, settings.ExtractionBatchSize)
            : settings.ExtractionBatchSize;
        return new AutoExtractionPlan(maximum, lowPriority, lowPriority ? "轻负载" : "系统空闲");
    }
}

public sealed record ResourcePolicyStatus(ResourcePolicyDecision Decision, IReadOnlyList<ExtractionConditionView> Conditions, string? EstimatedStartZhCn);

public sealed class UserPriorityResourcePolicy : IResourcePolicy
{
    private readonly object _gate = new();
    private readonly Func<ProductSettings> _settingsProvider;
    private readonly Func<DateTime> _clock;
    private DateTime? _startEligibleSince;
    private DateTime? _pauseViolationSince;
    private string? _policyFingerprint;

    public UserPriorityResourcePolicy(Func<ProductSettings> settingsProvider, Func<DateTime>? clock = null)
    {
        _settingsProvider = settingsProvider;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public ResourcePolicyDecision Evaluate(ExtractionResourceSnapshot snapshot)
    {
        lock (_gate)
        {
            var settings = _settingsProvider();
            ResetStabilityIfSettingsChanged(settings);
            var blocker = FirstBlocker(snapshot, settings, false);
            if (blocker is not null) { _startEligibleSince = null; return blocker; }
            var now = _clock();
            _startEligibleSince ??= now;
            var elapsed = now - _startEligibleSince.Value;
            if (elapsed.TotalSeconds < settings.StartConditionDurationSeconds)
                return new(false, "EXTRACTION_START_STABILIZING", $"资源条件需持续 {settings.StartConditionDurationSeconds} 秒，当前已持续 {Math.Max(0, (int)elapsed.TotalSeconds)} 秒。", _startEligibleSince);
            _pauseViolationSince = null;
            return new(true, null, EligibleReason(settings, snapshot), _startEligibleSince);
        }
    }

    public ResourcePolicyDecision EvaluateWhileRunning(ExtractionResourceSnapshot snapshot)
    {
        lock (_gate)
        {
            var settings = _settingsProvider();
            ResetStabilityIfSettingsChanged(settings);
            var blocker = FirstBlocker(snapshot, settings, true);
            if (blocker is null) { _pauseViolationSince = null; return new(true, null, EligibleReason(settings, snapshot), _startEligibleSince); }
            var now = _clock();
            _pauseViolationSince ??= now;
            if ((now - _pauseViolationSince.Value).TotalSeconds < settings.PauseConditionDurationSeconds)
                return new(true, null, $"检测到短时波动；持续 {settings.PauseConditionDurationSeconds} 秒后才会安全暂停。");
            _startEligibleSince = null;
            return blocker;
        }
    }

    public ResourcePolicyStatus Describe(ExtractionResourceSnapshot snapshot, DateTime? sharedStartEligibleSinceUtc = null)
    {
        lock (_gate)
        {
            var settings = _settingsProvider();
            var idleRequired = settings.ExtractionPolicy == ExtractionPolicyMode.IdleOnly;
            var idleNeed = settings.UserIdleMinutes * 60.0;
            var effectiveIdle = snapshot.UserIdleSeconds > 0 ? snapshot.UserIdleSeconds : snapshot.UserActive ? 0 : double.MaxValue;
            var measuredIdleOk = snapshot.UserIdleSourceAvailable && effectiveIdle >= idleNeed;
            var idleOk = !idleRequired || measuredIdleOk;
            var cpuOk = snapshot.CpuUtilization < settings.CpuStartThresholdPercent;
            var minimumBytes = (long)(settings.MinimumAvailableMemoryGb * 1024 * 1024 * 1024);
            var memoryOk = snapshot.AvailableRamBytes >= minimumBytes;
            var pressureOk = snapshot.MemoryPressurePercent < settings.MaximumMemoryPressurePercent;
            var heavyOk = !settings.DetectHeavyProcesses || snapshot.WorkloadTags.Count == 0;
            var effectiveStart = sharedStartEligibleSinceUtc ?? _startEligibleSince;
            var elapsed = effectiveStart is null ? 0 : Math.Max(0, (_clock() - effectiveStart.Value).TotalSeconds);
            var stableOk = idleOk && cpuOk && memoryOk && pressureOk && heavyOk && elapsed >= settings.StartConditionDurationSeconds;
            var idleCurrent = !snapshot.UserIdleSourceAvailable ? "无法读取" : effectiveIdle == double.MaxValue ? "已满足" : FormatDuration(effectiveIdle);
            var idleRequirement = idleRequired ? $"需要 {settings.UserIdleMinutes} 分钟" : "轻负载模式下不阻止";
            var idleExplanation = idleRequired
                ? !snapshot.UserIdleSourceAvailable ? "Windows 未能提供最后一次真实键盘或鼠标输入时间；仅空闲模式将安全等待。" : measuredIdleOk ? "用户无操作时间已满足。" : "检测到近期真实键盘或鼠标操作。"
                : snapshot.UserActive || !snapshot.UserIdleSourceAvailable ? "你正在使用电脑；资源充足时将使用较小批次和低进程优先级。" : "当前已空闲，可使用正常批次。";
            var conditions = new[]
            {
                new ExtractionConditionView("policy-mode", "自动整理模式", PolicyName(settings.ExtractionPolicy), "可在设置中切换", settings.ExtractionPolicy != ExtractionPolicyMode.ManualOnly, PolicyExplanation(settings.ExtractionPolicy)),
                new ExtractionConditionView("idle", "用户空闲", idleCurrent, idleRequirement, idleOk, idleExplanation),
                new ExtractionConditionView("cpu", "CPU", $"{snapshot.CpuUtilization:N0}%", $"开始阈值 {settings.CpuStartThresholdPercent}% / 暂停阈值 {settings.CpuPauseThresholdPercent}%", cpuOk, cpuOk ? "处理器负载满足开始条件。" : "处理器负载仍高于开始阈值。"),
                new ExtractionConditionView("start-duration", "资源条件持续时间", $"{elapsed:N0} 秒", $"需要 {settings.StartConditionDurationSeconds} 秒", stableOk, stableOk ? "资源稳定时间已满足。" : "全部适用条件满足后开始计时。"),
                new ExtractionConditionView("available-memory", "可用内存", $"{snapshot.AvailableRamBytes / 1073741824.0:N1} GB", $"最低 {settings.MinimumAvailableMemoryGb:N1} GB", memoryOk, memoryOk ? "可用内存充足。" : "可用内存低于设置值。"),
                new ExtractionConditionView("memory-pressure", "内存压力", $"{snapshot.MemoryPressurePercent:N0}%", $"上限 {settings.MaximumMemoryPressurePercent}%", pressureOk, pressureOk ? "内存压力正常。" : "内存压力高于设置值。"),
                new ExtractionConditionView("heavy-process", "高负载程序", snapshot.WorkloadTags.Count == 0 ? "未检测到" : string.Join("、", snapshot.WorkloadTags.OrderBy(x => x)), settings.DetectHeavyProcesses ? "不得运行配置列表中的程序" : "检测已关闭", heavyOk, heavyOk ? "没有高负载程序阻塞。" : "检测到配置的高负载程序。")
            };
            var decision = FirstBlocker(snapshot, settings, false) ?? (stableOk
                ? new ResourcePolicyDecision(true, null, EligibleReason(settings, snapshot), effectiveStart)
                : new ResourcePolicyDecision(false, "EXTRACTION_START_STABILIZING", "自动整理正在等待资源条件稳定。", effectiveStart));
            var remaining = Math.Max(0, idleNeed - effectiveIdle);
            var estimate = idleRequired && snapshot.UserIdleSourceAvailable && !measuredIdleOk ? $"预计再空闲 {FormatDuration(remaining)} 后可满足用户空闲条件。" : null;
            return new ResourcePolicyStatus(decision, conditions, estimate);
        }
    }

    private static ResourcePolicyDecision? FirstBlocker(ExtractionResourceSnapshot snapshot, ProductSettings settings, bool running)
    {
        if (settings.ExtractionPolicy == ExtractionPolicyMode.ManualOnly) return new(false, "EXTRACTION_MANUAL_ONLY", "当前设置为仅手动整理。");
        if (settings.ExtractionPolicy == ExtractionPolicyMode.IdleOnly)
        {
            if (!snapshot.UserIdleSourceAvailable) return new(false, "EXTRACTION_IDLE_SOURCE_UNAVAILABLE", "无法读取 Windows 最后用户输入时间；仅空闲模式将安全等待。");
            var effectiveIdle = snapshot.UserIdleSeconds > 0 ? snapshot.UserIdleSeconds : snapshot.UserActive ? 0 : double.MaxValue;
            if (effectiveIdle < settings.UserIdleMinutes * 60) return new(false, "EXTRACTION_USER_ACTIVE", "仅空闲模式下，用户无操作时间尚未达到设置值。");
        }
        var cpuThreshold = running ? settings.CpuPauseThresholdPercent : settings.CpuStartThresholdPercent;
        if (snapshot.CpuUtilization >= cpuThreshold) return new(false, "EXTRACTION_CPU_BUSY", running ? "处理器负载持续高于暂停阈值。" : "处理器负载高于开始阈值。");
        if (snapshot.MemoryPressurePercent >= settings.MaximumMemoryPressurePercent || snapshot.AvailableRamBytes < settings.MinimumAvailableMemoryGb * 1073741824.0)
            return new(false, "EXTRACTION_MEMORY_BUSY", "内存条件未达到设置值。");
        if (settings.DetectHeavyProcesses && snapshot.WorkloadTags.Count > 0) return new(false, "EXTRACTION_HEAVY_PROCESS", "检测到配置的高负载程序。", null);
        return null;
    }

    private static string EligibleReason(ProductSettings settings, ExtractionResourceSnapshot snapshot) =>
        settings.ExtractionPolicy == ExtractionPolicyMode.LightLoad && (snapshot.UserActive || !snapshot.UserIdleSourceAvailable)
            ? "你正在使用电脑，但当前资源充足，整理将在后台以较小批次和低优先级运行。"
            : "全部适用的自动整理条件已持续满足，可以使用正常批次整理。";

    public static string PolicyName(ExtractionPolicyMode mode) => mode switch
    {
        ExtractionPolicyMode.LightLoad => "轻负载时自动整理",
        ExtractionPolicyMode.IdleOnly => "仅系统空闲时整理",
        ExtractionPolicyMode.ManualOnly => "仅手动整理",
        _ => "未知模式"
    };

    private static string PolicyExplanation(ExtractionPolicyMode mode) => mode switch
    {
        ExtractionPolicyMode.LightLoad => "用户活动本身不阻止整理；活跃时使用较小批次和低进程优先级。",
        ExtractionPolicyMode.IdleOnly => "只有用户空闲达到设置时长后才允许自动整理。",
        ExtractionPolicyMode.ManualOnly => "不会自动整理，只响应“立即整理”。",
        _ => "模式无法识别。"
    };

    private void ResetStabilityIfSettingsChanged(ProductSettings settings)
    {
        var fingerprint = string.Join('|',
            settings.ExtractionPolicy,
            settings.UserIdleMinutes,
            settings.CpuStartThresholdPercent,
            settings.CpuPauseThresholdPercent,
            settings.StartConditionDurationSeconds,
            settings.PauseConditionDurationSeconds,
            settings.MinimumAvailableMemoryGb,
            settings.MaximumMemoryPressurePercent,
            settings.DetectHeavyProcesses,
            settings.ExtractionBatchSize,
            settings.ActiveUserBatchSize,
            string.Join(',', settings.HeavyProcessNames.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)));
        if (_policyFingerprint is null) _policyFingerprint = fingerprint;
        else if (!string.Equals(_policyFingerprint, fingerprint, StringComparison.Ordinal))
        {
            _policyFingerprint = fingerprint;
            _startEligibleSince = null;
            _pauseViolationSince = null;
        }
    }

    private static string FormatDuration(double seconds)
    {
        var value = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return value.TotalHours >= 1 ? $"{(int)value.TotalHours}小时{value.Minutes}分" : $"{value.Minutes}分{value.Seconds}秒";
    }
}
