using System.Diagnostics;
using AIMemoryAgent.Access;
using AIMemoryAgent.Presentation;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;

namespace AIMemoryAgent.WinUI;

public sealed partial class MainWindow : Window
{
    private readonly IAIMemoryLibraryGateway _gateway;
    private readonly LibrarySearchController _searchController;
    private readonly ConversationReaderController _readerController;
    private readonly StatusController _statusController;
    private readonly SettingsController _settingsController;
    private readonly ThemePreferenceStore _themeStore;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly NavigationView _navigation;
    private readonly Grid _contentHost = new();
    private readonly Grid _root = new();
    private readonly InfoBar _notice = new() { IsOpen = false, IsClosable = true, Margin = new Thickness(12, 8, 12, 0) };
    private readonly Dictionary<string, FrameworkElement> _pages = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherQueueTimer _liveTimer;
    private StackPanel? _coverageRows;
    private readonly object _statusRenderGate = new();
    private StatusPresentationState? _pendingStatusState;
    private bool _statusRenderQueued;
    private string _currentPage = "search";
    private AppThemeMode _themeMode = AppThemeMode.System;
    private readonly bool _initialCloseToTray;

    public MainWindow(IAIMemoryLibraryGateway gateway, string controlRoot, string initialPage, long startupTimestamp,
        UserOperationResult? startupRepair, bool closeToTray)
    {
        _initialCloseToTray = closeToTray;
        _gateway = gateway;
        _searchController = new(gateway);
        _readerController = new(gateway);
        _statusController = new(gateway);
        _settingsController = new(gateway);
        _themeStore = new(controlRoot);
        Title = "AI 记忆馆";
        SystemBackdrop = new MicaBackdrop();
        var icon = System.IO.Path.Combine(AppContext.BaseDirectory, "Tray.ico");
        if (System.IO.File.Exists(icon)) AppWindow.SetIcon(icon);

        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition());
        _root.Children.Add(_notice);
        Grid.SetRow(_contentHost, 1);
        _root.Children.Add(_contentHost);

        _navigation = new NavigationView
        {
            PaneDisplayMode = NavigationViewPaneDisplayMode.Auto,
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
            IsSettingsVisible = true,
            AlwaysShowHeader = true,
            PaneTitle = "AI 记忆馆",
            Header = "馆藏",
            Content = _root,
            IsPaneToggleButtonVisible = true,
            OpenPaneLength = 260,
            CompactPaneLength = 52
        };
        _navigation.MenuItems.Add(Item("search", "馆藏", Symbol.Find));
        _navigation.MenuItems.Add(Item("reader", "阅读器", Symbol.Document));
        _navigation.MenuItems.Add(Item("review", "候选审核", Symbol.Accept));
        _navigation.MenuItems.Add(Item("health", "状态与整理", Symbol.Repair));
        _navigation.MenuItems.Add(Item("coverage", "馆藏范围", Symbol.Library));
        _navigation.SelectionChanged += NavigationSelectionChanged;
        Content = _navigation;

        _searchController.Changed += state => Dispatch(() => RenderSearchState(state));
        _readerController.Changed += state => Dispatch(() => RenderReaderState(state));
        _statusController.Changed += QueueStatusRender;
        _settingsController.Changed += state => Dispatch(() => RenderSettingsState(state));

        _liveTimer = DispatcherQueue.CreateTimer();
        _liveTimer.Interval = TimeSpan.FromSeconds(1);
        _liveTimer.IsRepeating = true;
        _liveTimer.Tick += async (_, _) =>
        {
            _statusController.RefreshOperationProgress();
            if (_currentPage == "health") await _statusController.RefreshLightAsync(_lifetime.Token);
        };
        _liveTimer.Start();
        Closed += (_, _) => DisposeControllers();

        ResizeWindow(1280, 820);
        _navigation.Loaded += (_, _) =>
        {
            _ = WriteFirstOpenMetricAsync(controlRoot, startupTimestamp);
            if (startupRepair is not null)
                ShowNotice(startupRepair.TitleZhCn, startupRepair.ExplanationZhCn + CodeSuffix(startupRepair.ErrorCode),
                    startupRepair.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        };
        _ = LoadThemeAsync();
        Navigate(initialPage is "health" or "settings" or "coverage" ? initialPage : "search");
    }

    internal bool CloseToTray => _settingsController.State.Settings?.CloseToTray ?? _initialCloseToTray;
    internal event Action<string>? ActiveOperationsChanged;

    internal async Task RunManualFromTrayAsync()
    {
        var settings = await _gateway.GetSettingsAsync(_lifetime.Token);
        await _statusController.RunManualAsync(settings.ExtractionBatchSize, _lifetime.Token);
    }

    internal Task ToggleAutomaticFromTrayAsync(bool paused) => paused
        ? _statusController.ResumeAsync(_lifetime.Token) : _statusController.PauseAsync(_lifetime.Token);

    internal void OnMaintenanceCompleted() => Dispatch(() =>
    {
        if (_lifetime.IsCancellationRequested) return;
        _ = RefreshStatusAsync();
        if (_currentPage is "search" or "coverage") _ = RefreshSourceCoverageAsync();
    });

    private Task RefreshStatusAsync(bool diagnostics = false) =>
        StatusPageRefresh.RunAsync(_statusController, _searchController, _currentPage == "health", diagnostics, _lifetime.Token);

    private static NavigationViewItem Item(string tag, string text, Symbol symbol) => new()
    {
        Tag = tag,
        Content = text,
        Icon = new SymbolIcon(symbol)
    };

    private void NavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.IsSettingsSelected) { Navigate("settings"); return; }
        if (args.SelectedItemContainer?.Tag is string tag) Navigate(tag);
    }

    private void Navigate(string page)
    {
        _currentPage = page;
        _navigation.Header = page switch
        {
            "reader" => "阅读器",
            "health" => "状态与记忆整理",
            "review" => "候选审核",
            "settings" => "设置",
            "coverage" => "当前馆藏范围",
            _ => "馆藏"
        };
        if (!_pages.TryGetValue(page, out var content))
        {
            content = page switch
            {
                "reader" => BuildReaderPage(),
                "health" => BuildStatusPage(),
                "review" => BuildReviewPage(),
                "settings" => BuildSettingsPage(),
                "coverage" => BuildCoveragePage(),
                _ => BuildSearchPage()
            };
            _pages[page] = content;
        }
        _contentHost.Children.Clear();
        _contentHost.Children.Add(content);
        SelectNavigation(page);
        if (page == "health")
        {
            RenderOperationProgress(_statusController.State);
            _ = RefreshStatusAsync();
        }
        if (page == "settings")
        {
            RenderSettingsProgress(_statusController.State);
            _ = _settingsController.LoadAsync(_lifetime.Token);
            _ = RefreshModelKeyAsync();
        }
        if (page == "review") _ = RefreshReviewAsync();
        if (page is "search" or "coverage") _ = RefreshSourceCoverageAsync();
        if (page == "search" && _searchController.State.Response is null) _ = _searchController.ApplyAsync(_searchController.State.Filter, _lifetime.Token);
    }

    private void SelectNavigation(string page)
    {
        if (page == "settings") { _navigation.SelectedItem = _navigation.SettingsItem; return; }
        var item = _navigation.MenuItems.OfType<NavigationViewItem>()
            .FirstOrDefault(value => string.Equals(value.Tag as string, page, StringComparison.OrdinalIgnoreCase));
        if (item is not null && !ReferenceEquals(_navigation.SelectedItem, item)) _navigation.SelectedItem = item;
    }

    private FrameworkElement BuildCoveragePage()
    {
        var panel = PageStack();
        panel.Children.Add(TitleText("当前馆藏范围"));
        _coverageRows = new StackPanel { Spacing = 14 };
        _coverageRows.Children.Add(new TextBlock { Text = "正在读取来源…" });
        panel.Children.Add(Card(_coverageRows));
        panel.Children.Add(new TextBlock
        {
            Text = "馆藏来源筛选只显示当前索引中真实存在的来源；“项目未解析”不会虚构项目归属。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75
        });
        return Scroll(panel);
    }

    private async Task RefreshSourceCoverageAsync()
    {
        IReadOnlyList<ProductHealthComponent> sources;
        try { sources = await _gateway.GetSourceCoverageAsync(_lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception) { sources = []; }
        if (_lifetime.IsCancellationRequested) return;
        var summary = SourceCoverageText.Summary(sources);
        if (_searchCoverageBanner is not null) _searchCoverageBanner.Message = summary;
        if (_coverageRows is null) return;
        _coverageRows.Children.Clear();
        if (sources.Count == 0) _coverageRows.Children.Add(new TextBlock { Text = summary });
        foreach (var source in sources)
        {
            var indexed = source.StatusZhCn == "已收录";
            _coverageRows.Children.Add(CoverageLine(indexed ? "✓" : "—", source.NameZhCn,
                source.StatusZhCn, indexed ? Colors.ForestGreen : Colors.DarkGoldenrod));
        }
    }

    private static Grid CoverageLine(string glyph, string title, string state, Windows.UI.Color color)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var mark = new TextBlock { Text = glyph, Foreground = new SolidColorBrush(color), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var name = new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var value = new TextBlock { Text = state, Opacity = 0.72 };
        grid.Children.Add(mark); Grid.SetColumn(name, 1); grid.Children.Add(name); Grid.SetColumn(value, 2); grid.Children.Add(value);
        return grid;
    }

    private static Task WriteFirstOpenMetricAsync(string controlRoot, long constructedTimestamp) => Task.Run(() =>
    {
        try
        {
            var elapsed = Stopwatch.GetElapsedTime(constructedTimestamp);
            Directory.CreateDirectory(controlRoot);
            File.WriteAllText(Path.Combine(controlRoot, "gui-winui3-first-open-v1.txt"),
                elapsed.TotalMilliseconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch { }
    });
    private async Task LoadThemeAsync()
    {
        try
        {
            var mode = await _themeStore.LoadAsync(_lifetime.Token).ConfigureAwait(false);
            Dispatch(() => ApplyTheme(mode));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private void ApplyTheme(AppThemeMode mode)
    {
        _themeMode = mode;
        _navigation.RequestedTheme = mode switch
        {
            AppThemeMode.Light => ElementTheme.Light,
            AppThemeMode.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        if (_themeCombo is not null) _themeCombo.SelectedIndex = (int)mode;
    }

    private void Dispatch(Action action)
    {
        if (DispatcherQueue.HasThreadAccess) action();
        else DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () => action());
    }

    private void QueueStatusRender(StatusPresentationState state)
    {
        lock (_statusRenderGate)
        {
            _pendingStatusState = state;
            if (_statusRenderQueued) return;
            _statusRenderQueued = true;
        }

        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, DrainStatusRender))
        {
            lock (_statusRenderGate) _statusRenderQueued = false;
        }
    }

    private void DrainStatusRender()
    {
        StatusPresentationState? state;
        lock (_statusRenderGate)
        {
            state = _pendingStatusState;
            _pendingStatusState = null;
        }
        if (state is not null)
        {
            RenderStatusState(state);
            RenderSettingsProgress(state);
            ActiveOperationsChanged?.Invoke(state.ActiveOperationNames);
        }

        lock (_statusRenderGate)
        {
            if (_pendingStatusState is null)
            {
                _statusRenderQueued = false;
                return;
            }
        }
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, DrainStatusRender))
        {
            lock (_statusRenderGate) _statusRenderQueued = false;
        }
    }

    private void AfterRender(Action action) => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
    {
        try { action(); }
        catch (Exception exception) { Debug.WriteLine($"WINUI_AFTER_RENDER_FAILED: {exception}"); }
    });

    private void ShowNotice(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        _notice.Title = title; _notice.Message = message; _notice.Severity = severity; _notice.IsOpen = true;
    }

    private void ResizeWindow(int width, int height)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            var id = Win32Interop.GetWindowIdFromWindow(hwnd);
            AppWindow.GetFromWindowId(id).Resize(new SizeInt32(width, height));
        }
        catch { }
    }

    private void DisposeControllers()
    {
        _liveTimer.Stop(); _lifetime.Cancel();
        _searchController.Dispose(); _readerController.Dispose(); _statusController.Dispose(); _lifetime.Dispose();
    }

    private static StackPanel PageStack() => new() { Spacing = 16, Padding = new Thickness(24, 12, 24, 28), MaxWidth = 1180, HorizontalAlignment = HorizontalAlignment.Stretch };
    private static TextBlock TitleText(string text) => new() { Text = text, FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private static Border Card(UIElement child) => new()
    {
        Child = child,
        Padding = new Thickness(18),
        CornerRadius = new CornerRadius(10),
        Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
        BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
        BorderThickness = new Thickness(1)
    };
    private static ScrollViewer Scroll(UIElement child) => new() { Content = child, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
}
