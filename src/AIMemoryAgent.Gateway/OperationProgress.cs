using System.Diagnostics;
using AIMemoryAgent.Access;

namespace AIMemoryAgent.Gateway;

public sealed partial class AIMemoryLibraryGateway
{
    private readonly object _operationGate = new();
    private readonly Dictionary<string, ProgressRun> _operations = new(StringComparer.Ordinal);
    internal event Action<LibraryOperationProgress>? OperationProgressReported;

    public IReadOnlyList<LibraryOperationProgress> GetOperationProgress()
    {
        List<LibraryOperationProgress> results;
        lock (_operationGate) results = _operations.Values.Select(run => run.State).ToList();
        var model = _modelRunProgress;
        var manual = _manualProgress;
        var auto = _autoProgress;
        if (manual is not null)
            results.Add(ExtractionProgress(true, manual.IsActive, manual.StateZhCn, manual.DurableCompleted,
                manual.Elapsed, manual.CanStop, model));
        else if (IsManualRunActive)
            results.Add(new LibraryOperationProgress("manual-extraction", "手动整理", "正在等待后台任务并准备整理。", CanCancel: true));
        if (auto is not null)
            results.Add(ExtractionProgress(false, auto.IsActive, auto.StateZhCn, auto.DurableCompleted,
                auto.Elapsed, false, model));
        return results;
    }

    public void CancelOperation(string key)
    {
        if (key == "manual-extraction")
        {
            lock (_manualRunGate) _manualRunCancellation?.Cancel();
            return;
        }
        lock (_operationGate)
        {
            if (_operations.TryGetValue(key, out var run) && run.State.CanCancel) run.Cancel();
        }
    }

    private static LibraryOperationProgress ExtractionProgress(bool manual, bool active, string state, int completed,
        TimeSpan elapsed, bool canCancel, ModelRunProgress? model)
    {
        var name = manual ? "手动整理" : "自动整理";
        var detail = $"本轮{name}已处理 {completed:N0} 项。";
        if (active && model is not null && model.IsManual == manual)
            detail = model.CurrentSegment == 0 ? $"正在准备本轮{name}的分段。"
                : $"正在处理第 {model.CurrentSegment:N0} 段，共 {model.TotalSegments:N0} 段，已花费 {model.Spent:F4} 美元。";
        return new LibraryOperationProgress(manual ? "manual-extraction" : "auto-extraction", name, detail,
            CanCancel: active && canCancel, Elapsed: active ? null : elapsed,
            OutcomeZhCn: active ? null : $"本轮{name}{state}。{detail}");
    }

    private ProgressRun BeginProgress(string key, string name, string step, CancellationToken token, bool canCancel = true)
    {
        var run = new ProgressRun(this, new LibraryOperationProgress(key, name, step, CanCancel: canCancel), token);
        lock (_operationGate) _operations[key] = run;
        OperationProgressReported?.Invoke(run.State);
        return run;
    }

    private sealed class ProgressRun(AIMemoryLibraryGateway owner, LibraryOperationProgress initial, CancellationToken token) : IDisposable
    {
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private readonly CancellationTokenSource _cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);

        public LibraryOperationProgress State { get; private set; } = initial;
        public CancellationToken Token => _cancellation.Token;
        public string? Result { get; set; }

        public void Report(string step, int? processed = null, int? total = null, bool? canCancel = null)
        {
            LibraryOperationProgress next;
            lock (owner._operationGate)
            {
                next = State = State with
                {
                    StepZhCn = _cancellation.IsCancellationRequested ? State.StepZhCn : step,
                    Processed = processed, Total = total,
                    CanCancel = !_cancellation.IsCancellationRequested && (canCancel ?? State.CanCancel)
                };
            }
            owner.OperationProgressReported?.Invoke(next);
        }

        public void Cancel()
        {
            State = State with { CanCancel = false, StepZhCn = "正在取消，请等待当前处理单元结束。" };
            _cancellation.Cancel();
        }

        public void Dispose()
        {
            LibraryOperationProgress next;
            lock (owner._operationGate)
            {
                next = State = State with
                {
                    CanCancel = false, Elapsed = _watch.Elapsed,
                    OutcomeZhCn = Result ?? (_cancellation.IsCancellationRequested ? "操作已取消。" : "操作未完成。")
                };
                _cancellation.Dispose();
            }
            owner.OperationProgressReported?.Invoke(next);
        }
    }
}
