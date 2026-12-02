using System.Diagnostics;
using AIMemoryAgent.Access;
using AIMemoryAgent.Gateway;

namespace AIMemoryAgent.WinUI;

internal sealed class BackgroundMaintenance
{
    private readonly Func<bool, bool, CancellationToken, Task<MaintenanceCycleResult>> _runCycle;
    private readonly Func<CancellationToken, ValueTask<ProductSettings>> _getSettings;
    private readonly Func<CancellationToken, ValueTask<ProductHealthReport>> _checkHealth;
    private readonly TimeProvider _clock;
    private DateTimeOffset _nextCollection;
    private DateTimeOffset _nextExtraction;
    private DateTimeOffset _nextDailyCheck;
    private DateOnly? _lastDailyCheck;
    public event Action? CycleCompleted;

    public BackgroundMaintenance(AIMemoryLibraryGateway gateway)
        : this(gateway.RunMaintenanceCycleAsync, gateway.GetSettingsAsync, token => gateway.GetHealthAsync(true, token),
            TimeProvider.System)
    {
        if (!Directory.Exists(Path.Combine(gateway.Paths.CanonicalRoot, "conversations")) || gateway.OpenAiCanonicalUpgradePending)
            _nextCollection = _clock.GetUtcNow();
    }

    internal BackgroundMaintenance(Func<bool, bool, CancellationToken, Task<MaintenanceCycleResult>> runCycle,
        Func<CancellationToken, ValueTask<ProductSettings>> getSettings,
        Func<CancellationToken, ValueTask<ProductHealthReport>> checkHealth, TimeProvider clock)
    {
        _runCycle = runCycle;
        _getSettings = getSettings;
        _checkHealth = checkHealth;
        _clock = clock;
        var now = clock.GetUtcNow();
        _nextCollection = now.AddMinutes(1);
        _nextExtraction = now.AddSeconds(30);
        _nextDailyCheck = now.AddMinutes(10);
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _clock);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                await TickAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    internal async Task TickAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _clock.GetUtcNow();
        try
        {
            var collect = now >= _nextCollection;
            var extract = now >= _nextExtraction;
            if (collect || extract)
            {
                var settings = await _getSettings(cancellationToken).ConfigureAwait(false);
                var result = await _runCycle(collect, extract, cancellationToken).ConfigureAwait(false);
                if (collect) _nextCollection = now.AddMinutes(result.Succeeded ? 5 : 1);
                if (extract) _nextExtraction = now.AddSeconds(result.Succeeded ? settings.ExtractionPauseSeconds : 30);
                CycleCompleted?.Invoke();
            }

            var today = DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
            if (_lastDailyCheck != today && now >= _nextDailyCheck)
            {
                _nextDailyCheck = now.AddMinutes(1);
                await _checkHealth(cancellationToken).ConfigureAwait(false);
                _lastDailyCheck = today;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            Debug.WriteLine($"BACKGROUND_MAINTENANCE_FAILED: {exception}");
            _nextCollection = now.AddMinutes(1);
            _nextExtraction = now.AddSeconds(30);
        }
    }
}
