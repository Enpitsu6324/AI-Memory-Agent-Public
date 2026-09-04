using System.Diagnostics;
using System.Drawing;
using AIMemoryAgent.Access;
using AIMemoryAgent.Gateway;

namespace AIMemoryAgent.Agent;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var paths = ProductPaths.Resolve(Value(args, "--data-root"));
        using var mutex = new Mutex(true, "Local\\AI-Memory-Agent-v1", out var first);
        if (!first) return 0;
        ApplicationConfiguration.Initialize();
        var gateway = new AIMemoryLibraryGateway(paths, Environment.ProcessPath!, Value(args, "--codex-home"), resetAutoStabilityOnStartup: true, isAgentHost: true);
        Application.Run(new AgentContext(gateway, paths));
        return 0;
    }

    private static string? Value(string[] args, string name)
    {
        var index = Array.FindIndex(args, item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}

internal sealed class AgentContext : ApplicationContext
{
    private readonly AIMemoryLibraryGateway _gateway;
    private readonly ProductPaths _paths;
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly CancellationTokenSource _stop = new();

    private DateTime _nextCollection = DateTime.UtcNow.AddMinutes(1);
    private DateTime _nextExtraction = DateTime.UtcNow.AddSeconds(30);
    private DateOnly? _lastDailyCheck;
    private DateTime _nextDailyCheck = DateTime.UtcNow.AddMinutes(10);
    private DateTime _nextHeartbeat = DateTime.MinValue;
    private bool _busy;
    private readonly SemaphoreSlim _menuRefreshGate = new(1, 1);
    private TrayMenuSnapshot _menuSnapshot = TrayMenuSnapshot.Starting;
    internal TimeSpan LastMenuOpenLatency { get; private set; }

    public AgentContext(AIMemoryLibraryGateway gateway, ProductPaths paths)
    {
        _gateway = gateway;
        _paths = paths;
        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "AI 记忆 · 正在启动",
            Visible = true,
            ContextMenuStrip = BuildMenu()
        };
        _tray.DoubleClick += (_, _) => OpenLibrary("search");
        _tray.ContextMenuStrip!.Opening += (_, _) =>
        {
            var watch = Stopwatch.StartNew();
            ApplyMenuSnapshot(_menuSnapshot);
            watch.Stop(); LastMenuOpenLatency = watch.Elapsed;
            _ = RefreshMenuAsync();
        };
        _gateway.WriteAgentHeartbeat();
        _ = Task.Run(() => _gateway.RunManualRunIpcWorkerAsync(_stop.Token));
        _timer = new System.Windows.Forms.Timer { Interval = 1_000, Enabled = true };
        _timer.Tick += async (_, _) => await TickAsync();
        _ = TickAsync();
        _ = RefreshMenuAsync();
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip { Font = new Font("Microsoft YaHei UI", 9F) };
        menu.Items.Add(new ToolStripMenuItem("AI 记忆 ● 正在启动") { Name = "health", Enabled = false });
        menu.Items.Add(new ToolStripMenuItem("原始归档：正在检查") { Name = "raw", Enabled = false });
        menu.Items.Add(new ToolStripMenuItem("标准对话：正在检查") { Name = "canonical", Enabled = false });
        menu.Items.Add(new ToolStripMenuItem("记忆整理：正在检查") { Name = "extraction", Enabled = false });
        menu.Items.Add(new ToolStripMenuItem("待整理：—") { Name = "pending", Enabled = false });
        menu.Items.Add(new ToolStripSeparator());
        var run = new ToolStripMenuItem("立即整理") { Name = "run", Enabled = false }; run.Click += async (_, _) => await RunNowAsync(); menu.Items.Add(run);
        var mode = new ToolStripMenuItem("暂停整理") { Name = "mode" }; mode.Click += async (_, _) => await ToggleModeAsync(); menu.Items.Add(mode);
        menu.Items.Add(new ToolStripSeparator());
        var open = new ToolStripMenuItem("打开 AI 记忆馆"); open.Click += (_, _) => OpenLibrary("search"); menu.Items.Add(open);
        var winui = new ToolStripMenuItem("打开 WinUI 3 迁移预览"); winui.Click += (_, _) => OpenWinUiPreview("search"); menu.Items.Add(winui);
        var status = new ToolStripMenuItem("查看状态"); status.Click += (_, _) => OpenLibrary("health"); menu.Items.Add(status);
        var doctor = new ToolStripMenuItem("运行诊断"); doctor.Click += async (_, _) => await RunDailyCheckAsync(true); menu.Items.Add(doctor);
        var settings = new ToolStripMenuItem("设置"); settings.Click += (_, _) => OpenLibrary("settings"); menu.Items.Add(settings);
        menu.Items.Add(new ToolStripSeparator());
        var exit = new ToolStripMenuItem("退出"); exit.Click += (_, _) => ExitAgent(); menu.Items.Add(exit);
        return menu;
    }

    private async Task TickAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var now = DateTime.UtcNow;
            if (now >= _nextHeartbeat)
            {
                _gateway.WriteAgentHeartbeat();
                _nextHeartbeat = now.AddSeconds(30);
            }
            var collect = now >= _nextCollection;
            var extract = now >= _nextExtraction;
            if (collect || extract)
            {
                var settings = await _gateway.GetSettingsAsync(_stop.Token);
                await _gateway.RunMaintenanceCycleAsync(collect, extract && !_gateway.IsManualRunActive, _stop.Token);
                if (collect) _nextCollection = now.AddMinutes(5);
                if (extract) _nextExtraction = now.AddSeconds(settings.ExtractionPauseSeconds);
                if (collect) GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            var today = DateOnly.FromDateTime(DateTime.Today);
            if (_lastDailyCheck != today && now >= _nextDailyCheck) await RunDailyCheckAsync(false);
        }
        catch (OperationCanceledException) { }
        finally { _busy = false; }
    }

    private async Task RefreshMenuAsync()
    {
        if (!await _menuRefreshGate.WaitAsync(0)) return;
        try
        {
            await Task.Yield();
            var health = await _gateway.GetHealthAsync(false);
            var extraction = await _gateway.GetExtractionControlAsync();
            var snapshot = new TrayMenuSnapshot(
                "AI 记忆 ● " + HealthText(health.Level),
                "原始归档：" + ComponentStatus(health, "raw"),
                "标准对话：" + ComponentStatus(health, "canonical"),
                "记忆整理：" + extraction.StateZhCn,
                $"待整理：{extraction.PendingCount:N0}",
                extraction.IsPaused ? "恢复自动整理" : "暂停整理",
                Truncate("AI 记忆 · " + HealthText(health.Level), 63),
                extraction.CanRunNow);
            _menuSnapshot = snapshot;
            var menu = _tray.ContextMenuStrip;
            if (menu is not null && !menu.IsDisposed)
            {
                if (menu.InvokeRequired) menu.BeginInvoke(() => ApplyMenuSnapshot(snapshot));
                else ApplyMenuSnapshot(snapshot);
            }
        }
        catch { _tray.Text = "AI 记忆 · 状态未知"; }
        finally { _menuRefreshGate.Release(); }
    }

    private void ApplyMenuSnapshot(TrayMenuSnapshot snapshot)
    {
        Set("health", snapshot.Health); Set("raw", snapshot.Raw); Set("canonical", snapshot.Canonical);
        Set("extraction", snapshot.Extraction); Set("pending", snapshot.Pending); Set("mode", snapshot.Mode);
        if (_tray.ContextMenuStrip?.Items["run"] is ToolStripItem run) run.Enabled = snapshot.RunEnabled;
        _tray.Text = snapshot.Tooltip;
    }
    private async Task RunNowAsync()
    {
        var current = await _gateway.GetExtractionControlAsync();
        if (current.ManualRun?.IsActive == true)
        {
            await RefreshMenuAsync();
            return;
        }
        var settings = await _gateway.GetSettingsAsync();
        var result = await _gateway.RunExtractionNowAsync(settings.ExtractionBatchSize);
        ShowResult(result);
        await RefreshMenuAsync();
    }

    private async Task ToggleModeAsync()
    {
        var current = await _gateway.GetExtractionControlAsync();
        var result = current.IsPaused ? await _gateway.ResumeAutomaticExtractionAsync() : await _gateway.PauseExtractionAsync();
        ShowResult(result);
        await RefreshMenuAsync();
    }

    private async Task RunDailyCheckAsync(bool explicitRequest)
    {
        try
        {
            var report = await _gateway.GetHealthAsync(true, _stop.Token);
            _lastDailyCheck = DateOnly.FromDateTime(DateTime.Today);
            if (explicitRequest)
            {
                _tray.ShowBalloonTip(5000, "AI 记忆诊断", $"状态：{HealthText(report.Level)}\n待整理：{report.PendingExtraction:N0}\n数据缺口：{report.UnresolvedGaps}", report.Level >= ProductHealthLevel.Orange ? ToolTipIcon.Error : report.Level == ProductHealthLevel.Yellow ? ToolTipIcon.Warning : ToolTipIcon.Info);
            }
            else if (report.Level > ProductHealthLevel.Green)
            {
                var code = report.Components.FirstOrDefault(item => item.Level == report.Level)?.ErrorCode ?? "HEALTH_ATTENTION_REQUIRED";
                _tray.ShowBalloonTip(7000, "AI 记忆需要注意", $"请打开“查看状态”了解详情。\n错误代码：{code}", report.Level >= ProductHealthLevel.Orange ? ToolTipIcon.Error : ToolTipIcon.Warning);
            }
        }
        catch when (!explicitRequest) { }
    }

    private void OpenWinUiPreview(string page)
    {
        try
        {
            var executable = FindWinUiExecutable();
            if (!File.Exists(executable))
            {
                _tray.ShowBalloonTip(5000, "WinUI 3 预览尚未构建", "WPF 参考入口保持可用；请先构建迁移项目。\n技术代码：WINUI3_EXECUTABLE_MISSING", ToolTipIcon.Info);
                return;
            }
            Process.Start(new ProcessStartInfo(executable, $"--data-root \"{_paths.DataRoot}\" --page {page}") { UseShellExecute = true });
        }
        catch
        {
            _tray.ShowBalloonTip(5000, "无法打开 WinUI 3 预览", "迁移前端启动失败；WPF 参考入口未受影响。\n技术代码：WINUI3_START_FAILED", ToolTipIcon.Warning);
        }
    }

    private string FindWinUiExecutable()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "AI记忆馆.WinUI3.exe");
        if (File.Exists(beside)) return beside;
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "AIMemoryAgent.WinUI", "bin", "Release", "net8.0-windows10.0.19041.0", "win-x64", "AI记忆馆.WinUI3.exe");
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }
        return beside;
    }
    private void OpenLibrary(string page)
    {
        try
        {
            var executable = FindDesktopExecutable();
            if (!File.Exists(executable))
            {
                _tray.ShowBalloonTip(5000, "无法打开 AI 记忆馆", "未找到桌面程序。\n错误代码：GUI_EXECUTABLE_MISSING", ToolTipIcon.Error);
                return;
            }
            Process.Start(new ProcessStartInfo(executable, $"--data-root \"{_paths.DataRoot}\" --page {page}") { UseShellExecute = true });
        }
        catch
        {
            _tray.ShowBalloonTip(5000, "无法打开 AI 记忆馆", "桌面程序启动失败。\n错误代码：GUI_START_FAILED", ToolTipIcon.Error);
        }
    }

    private string FindDesktopExecutable()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "AI记忆馆.exe");
        if (File.Exists(beside)) return beside;
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "AIMemoryAgent.Desktop", "bin", "Release", "net8.0-windows", "AI记忆馆.exe");
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }
        return beside;
    }

    private void Set(string name, string text) { if (_tray.ContextMenuStrip?.Items[name] is ToolStripItem item) item.Text = text; }
    private static string ComponentStatus(ProductHealthReport health, string key) => health.Components.FirstOrDefault(item => item.Key == key)?.StatusZhCn ?? "状态未知";
    private static string HealthText(ProductHealthLevel level) => level switch { ProductHealthLevel.Green => "正常", ProductHealthLevel.Yellow => "需要注意", ProductHealthLevel.Orange => "采集受限", ProductHealthLevel.Red => "存在数据风险", _ => "状态未知" };
    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length];
    private void ShowResult(UserOperationResult result) => _tray.ShowBalloonTip(5000, result.TitleZhCn, result.ExplanationZhCn + (result.ErrorCode is null ? "" : $"\n技术代码：{result.ErrorCode}"), result.Succeeded ? ToolTipIcon.Info : ToolTipIcon.Warning);

    private sealed record TrayMenuSnapshot(string Health, string Raw, string Canonical, string Extraction, string Pending, string Mode, string Tooltip, bool RunEnabled)
    {
        public static TrayMenuSnapshot Starting { get; } = new("AI 记忆 ● 正在启动", "原始归档：正在检查", "标准对话：正在检查", "记忆整理：正在检查", "待整理：—", "暂停整理", "AI 记忆 · 正在启动", false);
    }
    private void ExitAgent()
    {
        _stop.Cancel();
        _timer.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _stop.Cancel(); _stop.Dispose(); _timer.Dispose(); _tray.Dispose(); }
        base.Dispose(disposing);
    }
}
