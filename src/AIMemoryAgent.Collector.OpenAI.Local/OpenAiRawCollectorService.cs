using System.Threading.Channels;
using AIMemoryAgent.Adapters.OpenAI.Local;
using AIMemoryAgent.RawArchive;

namespace AIMemoryAgent.Collector.OpenAI.Local;

public sealed class OpenAiRawCollectorService : IDisposable
{
    private readonly OpenAiRawCollector _collector;
    private readonly string? _explicitCodexHome;
    private readonly Channel<bool> _wakeSignals;
    private readonly List<FileSystemWatcher> _watchers = [];
    private bool _disposed;

    public OpenAiRawCollectorService(
        OpenAiRawCollector collector,
        string? explicitCodexHome = null,
        int queueCapacity = 64)
    {
        if (queueCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        }

        _collector = collector;
        _explicitCodexHome = explicitCodexHome;
        _wakeSignals = Channel.CreateBounded<bool>(new BoundedChannelOptions(queueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public RawCollectionSummary StartupReconcile() => _collector.ReconcileAll(_explicitCodexHome);

    public void NotifySourceChanged()
    {
        _wakeSignals.Writer.TryWrite(true);
    }

    public void NotifyWatcherOverflow()
    {
        _wakeSignals.Writer.TryWrite(true);
    }

    public RawCollectionSummary? ProcessPendingOnce()
    {
        var signaled = false;
        while (_wakeSignals.Reader.TryRead(out _))
        {
            signaled = true;
        }

        return signaled ? _collector.ReconcileAll(_explicitCodexHome) : null;
    }

    public async Task RunAsync(TimeSpan reconcileInterval, CancellationToken cancellationToken)
    {
        if (reconcileInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(reconcileInterval));
        }

        ConfigureWatchers();
        StartupReconcile();

        while (!cancellationToken.IsCancellationRequested)
        {
            var wakeTask = _wakeSignals.Reader.WaitToReadAsync(cancellationToken).AsTask();
            var timerTask = Task.Delay(reconcileInterval, cancellationToken);
            await Task.WhenAny(wakeTask, timerTask).ConfigureAwait(false);
            while (_wakeSignals.Reader.TryRead(out _)) { }
            _collector.ReconcileAll(_explicitCodexHome);
        }
    }

    private void ConfigureWatchers()
    {
        var home = new CodexHomeDiscovery().Discover(_explicitCodexHome);
        AddWatcher(Path.Combine(home.ResolvedPath, "sessions"));
        AddWatcher(Path.Combine(home.ResolvedPath, "archived_sessions"));
    }

    private void AddWatcher(string root)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        var watcher = new FileSystemWatcher(root, "rollout-*.jsonl")
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 16 * 1024
        };
        watcher.Changed += OnWake;
        watcher.Created += OnWake;
        watcher.Renamed += OnRenamed;
        watcher.Error += OnError;
        watcher.EnableRaisingEvents = true;
        _watchers.Add(watcher);
    }

    private void OnWake(object sender, FileSystemEventArgs args) => NotifySourceChanged();
    private void OnRenamed(object sender, RenamedEventArgs args) => NotifySourceChanged();
    private void OnError(object sender, ErrorEventArgs args) => NotifyWatcherOverflow();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        foreach (var watcher in _watchers)
        {
            watcher.Dispose();
        }

        _wakeSignals.Writer.TryComplete();
        _disposed = true;
    }
}
