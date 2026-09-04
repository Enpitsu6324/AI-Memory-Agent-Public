using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppLifecycle;

namespace AIMemoryAgent.WinUI;

public partial class App : Application
{
    private const string InstanceKey = "AI-Memory-Library-WinUI3-v1";
    private Window? _window;
    private AppInstance? _appInstance;
    private readonly long _startupTimestamp = Stopwatch.GetTimestamp();

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
            Debug.WriteLine($"GUI_UNHANDLED_ERROR: {args.Exception}");
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            var registered = AppInstance.FindOrRegisterForKey(InstanceKey);
            if (!registered.IsCurrent)
            {
                await registered.RedirectActivationToAsync(activation);
                Exit();
                return;
            }

            _appInstance = registered;
            _appInstance.Activated += (_, _) => ActivateExistingWindow();
            var bootstrap = await AppBootstrap.InitializeAsync(Environment.GetCommandLineArgs());
            _window = AppBootstrap.CreateWindow(bootstrap, _startupTimestamp);
            AttachLifecycle(_window);
            _window.Activate();
        }
        catch (Exception exception)
        {
            RecordStartupFailure(exception);
            ShowStartupFailure(exception);
        }
    }

    private void ActivateExistingWindow()
    {
        var window = _window;
        if (window is null) return;
        window.DispatcherQueue.TryEnqueue(() => window.Activate());
    }

    private void AttachLifecycle(Window window)
    {
        window.Closed += (_, _) =>
        {
            _appInstance?.UnregisterKey();
            Exit();
        };
    }

    private static void RecordStartupFailure(Exception exception) => _ = Task.Run(() =>
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI Memory Agent");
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