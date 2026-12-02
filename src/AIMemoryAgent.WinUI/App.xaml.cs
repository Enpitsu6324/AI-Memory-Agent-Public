using System.Diagnostics;
using System.Runtime.InteropServices;
using AIMemoryAgent.Gateway;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppLifecycle;

namespace AIMemoryAgent.WinUI;

public partial class App : Application
{
    private Window? _window;
    private AppInstance? _appInstance;
    private readonly CancellationTokenSource _shutdown = new();
    private AIMemoryLibraryGateway? _gateway;
    private Task? _maintenanceTask;
    private TrayIcon? _tray;
    private bool _exitRequested;
    private int _activationPending;
    private readonly DispatcherQueue _dispatcher;
    private readonly long _startupTimestamp = Stopwatch.GetTimestamp();

    public App()
    {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        InitializeComponent();
        UnhandledException += (_, args) =>
            Debug.WriteLine($"GUI_UNHANDLED_ERROR: {args.Exception}");
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        ProductPaths? paths = null;
        try
        {
            var launchArgs = Environment.GetCommandLineArgs();
            paths = AppBootstrap.ResolvePaths(launchArgs);
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            var registered = AppInstance.FindOrRegisterForKey(WindowLifetime.InstanceKey(paths.DataRoot));
            if (!registered.IsCurrent)
            {
                await registered.RedirectActivationToAsync(activation);
                Exit();
                return;
            }

            _appInstance = registered;
            _appInstance.Activated += (_, _) =>
            {
                Interlocked.Exchange(ref _activationPending, 1);
                _dispatcher.TryEnqueue(ActivateQueuedWindow);
            };
            var bootstrap = await AppBootstrap.InitializeAsync(launchArgs, paths);
            _gateway = bootstrap.Gateway;
            var window = AppBootstrap.CreateWindow(bootstrap, _startupTimestamp);
            _tray = new TrayIcon(WinRT.Interop.WindowNative.GetWindowHandle(window),
                () => _gateway.GetExtractionControlAsync(_shutdown.Token),
                (action, paused) => _ = RunTrayActionAsync(window, action, paused));
            window.ActiveOperationsChanged += _tray.SetActivity;
            _window = window;
            AttachLifecycle(window);
            var maintenance = new BackgroundMaintenance(bootstrap.Gateway);
            maintenance.CycleCompleted += window.OnMaintenanceCompleted;
            _maintenanceTask = Task.Run(() => maintenance.RunAsync(_shutdown.Token));
            if (!launchArgs.Contains("--minimized", StringComparer.OrdinalIgnoreCase)) window.Activate();
            ActivateQueuedWindow();
        }
        catch (Exception exception)
        {
            RecordStartupFailure(exception, paths?.SettingsPath);
            ShowStartupFailure(exception);
        }
    }

    private void ActivateQueuedWindow()
    {
        if (_window is { } window && Interlocked.Exchange(ref _activationPending, 0) != 0)
            RestoreWindow(window);
    }

    private static void RestoreWindow(Window window)
    {
        const int restore = 9;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        window.AppWindow.Show();
        ShowWindow(hwnd, restore);
        SetForegroundWindow(hwnd);
    }

    private async Task RunTrayActionAsync(MainWindow window, TrayAction action, bool paused)
    {
        if (_shutdown.IsCancellationRequested) return;
        try
        {
            switch (action)
            {
                case TrayAction.Open: RestoreWindow(window); break;
                case TrayAction.RunManual: await window.RunManualFromTrayAsync(); break;
                case TrayAction.ToggleAutomatic: await window.ToggleAutomaticFromTrayAsync(paused); break;
                case TrayAction.Exit: await ExitAsync(window); break;
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { }
        catch (Exception exception) { Debug.WriteLine($"TRAY_ACTION_FAILED: {exception}"); }
    }

    private void AttachLifecycle(Window window)
    {
        window.AppWindow.Closing += async (_, args) =>
        {
            if (_exitRequested) return;
            args.Cancel = true;
            if (_shutdown.IsCancellationRequested) return;
            if (WindowLifetime.HideOnClose(window is MainWindow { CloseToTray: true }, _tray is not null))
            {
                window.AppWindow.Hide();
                return;
            }
            await ExitAsync(window);
        };
        window.Closed += (_, _) =>
        {
            _appInstance?.UnregisterKey();
            Exit();
        };
    }

    private async Task ExitAsync(Window window)
    {
        if (_shutdown.IsCancellationRequested) return;
        _shutdown.Cancel();
        try
        {
            await Task.WhenAll(_gateway?.StopAndWaitForManualRunAsync() ?? Task.CompletedTask,
                _maintenanceTask ?? Task.CompletedTask);
        }
        catch (Exception exception) { Debug.WriteLine($"BACKGROUND_SHUTDOWN_FAILED: {exception}"); }
        finally
        {
            _tray?.Dispose();
            _exitRequested = true;
            window.Close();
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    private static void RecordStartupFailure(Exception exception, string? settingsPath) => _ = Task.Run(() =>
    {
        if (settingsPath is null) return;
        try
        {
            var directory = Path.GetDirectoryName(settingsPath)!;
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "winui-startup-failure-v1.txt"),
                $"{DateTime.UtcNow:O}\n{exception}");
        }
        catch { }
    });
    private void ShowStartupFailure(Exception exception)
    {
        Debug.WriteLine($"WINUI3_STARTUP_FAILED: {exception}");
        _window = new Window
        {
            Title = "AI 记忆馆 · 启动失败",
            Content = new StackPanel
            {
                Spacing = 12,
                Padding = new Thickness(28),
                Children =
                {
                    new TextBlock { Text = "AI 记忆馆暂时无法启动", FontSize = 24, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                    new TextBlock { Text = "后台初始化未完成。现有 Raw、Canonical 和长期记忆数据没有被修改。", TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = $"技术代码：WINUI3_STARTUP_FAILED\n诊断类型：{exception.GetType().Name}", TextWrapping = TextWrapping.Wrap, Opacity = 0.72 }
                }
            }
        };
        AttachLifecycle(_window);
        _window.Activate();
    }
}
