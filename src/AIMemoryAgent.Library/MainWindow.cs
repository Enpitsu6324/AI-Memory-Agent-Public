using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AIMemoryAgent.Access;

namespace AIMemoryAgent.Library;

public sealed class MainWindow : Window
{
    private readonly IAIMemoryLibraryGateway _gateway;
    private readonly string _initialPage;
    private readonly Grid _content = new();
    private readonly TextBox _query = new() { MinWidth = 420, FontSize = 16, Padding = new Thickness(8), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly RadioButton _exact = new() { Content = "精确", IsChecked = true, Margin = new Thickness(4) };
    private readonly RadioButton _fuzzy = new() { Content = "模糊", Margin = new Thickness(4) };
    private readonly DatePicker _dateFrom = new() { Width = 135, Margin = new Thickness(4) };
    private readonly DatePicker _dateTo = new() { Width = 135, Margin = new Thickness(4) };
    private readonly ComboBox _preset = new() { Width = 130, Margin = new Thickness(4) };
    private readonly ComboBox _sort = new() { Width = 100, Margin = new Thickness(4) };
    private readonly ComboBox _role = new() { Width = 110, Margin = new Thickness(4) };
    private readonly StackPanel _facets = new();
    private readonly ListBox _results = new()
    {
        Background = Brushes.Transparent,
        BorderThickness = new Thickness(0),
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
    private readonly TextBlock _summary = new() { Foreground = Brushes.DimGray, Margin = new Thickness(4) };
    private readonly TextBlock _status = new() { Foreground = Brushes.DimGray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
    private readonly Button _previous = LibraryTheme.Button("上一页");
    private readonly Button _next = LibraryTheme.Button("下一页");
    private readonly Dictionary<LibraryContentType, CheckBox> _typeChecks = new();
    private readonly HashSet<string> _selectedSources = new(StringComparer.Ordinal);
    private readonly HashSet<string> _selectedProjects = new(StringComparer.Ordinal);
    private int _page = 1;
    private SearchResponse? _last;
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _conversationCancellation;
    private long _searchGeneration;
    private bool _updatingDatePreset;
    private readonly DispatcherTimer _healthRefreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private CancellationTokenSource? _healthRefreshCancellation;
    private StackPanel? _liveExtractionConditions;
    private readonly List<(DateTime ObservedUtc, double IdleSeconds)> _idleProgress = [];
    private bool _healthRefreshInFlight;
    private Button? _livePauseButton;
    private Button? _liveResumeButton;
    private Button? _liveRunButton;
    private Button? _liveStopButton;

    public MainWindow(IAIMemoryLibraryGateway gateway, string initialPage = "search")
    {
        _gateway = gateway;
        _initialPage = initialPage;
        Title = "AI 记忆馆";
        Width = 1240;
        Height = 820;
        MinWidth = 940;
        MinHeight = 640;
        Background = LibraryTheme.Paper;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Microsoft YaHei UI");
        Content = BuildShell();
        _healthRefreshTimer.Tick += async (_, _) => await RefreshHealthConditionsAsync();
        Closed += (_, _) => StopHealthAutoRefresh();
        Loaded += async (_, _) =>
        {
            if (_initialPage == "health") await ShowHealthAsync(false);
            else if (_initialPage == "settings") await ShowSettingsAsync();
            else { ShowSearch(); await SearchAsync(); }
        };
    }

    private UIElement BuildShell()
    {
        var root = new DockPanel();
        var header = new Border { Background = LibraryTheme.Ink, Padding = new Thickness(24, 14, 24, 14) };
        DockPanel.SetDock(header, Dock.Top);
        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition());
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var brand = new StackPanel();
        brand.Children.Add(new TextBlock { Text = "AI 记忆馆", Foreground = Brushes.White, FontSize = 25, FontWeight = FontWeights.SemiBold });
        brand.Children.Add(new TextBlock { Text = "在对话、记忆与项目记录中查找过去", Foreground = new SolidColorBrush(Color.FromRgb(190, 211, 220)), FontSize = 12 });
        headerGrid.Children.Add(brand);
        var nav = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var search = NavButton("馆藏检索"); search.Click += (_, _) => ShowSearch();
        var health = NavButton("状态"); health.Click += async (_, _) => await ShowHealthAsync(false);
        var settings = NavButton("设置"); settings.Click += async (_, _) => await ShowSettingsAsync();
        nav.Children.Add(search); nav.Children.Add(health); nav.Children.Add(settings);
        Grid.SetColumn(nav, 1); headerGrid.Children.Add(nav); header.Child = headerGrid;
        root.Children.Add(header);

        var footer = new Border { Background = Brushes.White, BorderBrush = LibraryTheme.Line, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(18, 8, 18, 8) };
        DockPanel.SetDock(footer, Dock.Bottom);
        footer.Child = _status;
        root.Children.Add(footer);
        root.Children.Add(_content);
        return root;
    }

    private static Button NavButton(string text)
    {
        var button = LibraryTheme.Button(text);
        button.Background = Brushes.Transparent;
        button.Foreground = Brushes.White;
        button.BorderBrush = new SolidColorBrush(Color.FromRgb(79, 113, 129));
        return button;
    }

    private void ShowSearch()
    {
        StopHealthAutoRefresh();
        _content.Children.Clear();
        if (_content.Tag is UIElement searchView) { _content.Children.Add(searchView); return; }
        var view = BuildSearchView();
        _content.Tag = view;
        _content.Children.Add(view);
    }

    private UIElement BuildSearchView()
    {
        foreach (var (value, text) in new[]
        {
            (LibraryDatePreset.None, "不限日期"), (LibraryDatePreset.Today, "今天"), (LibraryDatePreset.Yesterday, "昨天"),
            (LibraryDatePreset.Last7Days, "最近 7 天"), (LibraryDatePreset.Last30Days, "最近 30 天"),
            (LibraryDatePreset.ThisMonth, "本月"), (LibraryDatePreset.LastMonth, "上月"), (LibraryDatePreset.ThisYear, "今年"),
            (LibraryDatePreset.Custom, "自定义范围")
        }) _preset.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        _preset.SelectedIndex = 0;
        _preset.SelectionChanged += (_, _) => ApplyPreset();
        _dateFrom.SelectedDateChanged += (_, _) => MarkCustomDate();
        _dateTo.SelectedDateChanged += (_, _) => MarkCustomDate();
        foreach (var (value, text) in new[] { (LibrarySort.Relevance, "相关度"), (LibrarySort.Newest, "最新"), (LibrarySort.Oldest, "最早") })
            _sort.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        _sort.SelectedIndex = 0;
        foreach (var (value, text) in new[] { ((LibraryRole?)null, "全部角色"), (LibraryRole.User, "我的消息"), (LibraryRole.Assistant, "AI 回复") })
            _role.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        _role.SelectedIndex = 0;

        var root = new Grid { Margin = new Thickness(22) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var searchRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition());
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _query.ToolTip = "留空即可浏览全部馆藏";
        _query.KeyDown += async (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { _page = 1; await SearchAsync(); } };
        searchRow.Children.Add(_query);
        var go = LibraryTheme.Button("搜索", true); go.Margin = new Thickness(8, 0, 0, 0); go.Click += async (_, _) => { _page = 1; await SearchAsync(); };
        Grid.SetColumn(go, 1); searchRow.Children.Add(go); root.Children.Add(searchRow);

        var filters = new WrapPanel { Margin = new Thickness(0, 0, 0, 12), VerticalAlignment = VerticalAlignment.Center };
        filters.Children.Add(Label("检索方式")); filters.Children.Add(_exact); filters.Children.Add(_fuzzy);
        filters.Children.Add(Spacer()); filters.Children.Add(Label("日期")); filters.Children.Add(_preset); filters.Children.Add(_dateFrom);
        filters.Children.Add(new TextBlock { Text = "～", VerticalAlignment = VerticalAlignment.Center }); filters.Children.Add(_dateTo);
        filters.Children.Add(Spacer()); filters.Children.Add(Label("角色")); filters.Children.Add(_role);
        filters.Children.Add(Label("排序")); filters.Children.Add(_sort);
        var apply = LibraryTheme.Button("应用筛选"); apply.Click += async (_, _) => { _page = 1; await SearchAsync(); }; filters.Children.Add(apply);
        var reset = LibraryTheme.Button("重置筛选"); reset.Click += async (_, _) => await ResetFiltersAsync(); filters.Children.Add(reset);
        Grid.SetRow(filters, 1); root.Children.Add(filters);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new StackPanel();
        left.Children.Add(LibraryTheme.Heading("缩小范围", 17));
        var coverage = new StackPanel();
        coverage.Children.Add(new TextBlock { Text = "当前馆藏范围", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        coverage.Children.Add(new TextBlock { Text = "● 本地 Work / Codex：已收录", Foreground = new SolidColorBrush(Color.FromRgb(37, 126, 75)), Margin = new Thickness(0, 2, 0, 2) });
        coverage.Children.Add(new TextBlock { Text = "○ 普通 ChatGPT 云端对话：尚未接入", Foreground = Brushes.DimGray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) });
        coverage.Children.Add(new TextBlock { Text = "○ iPhone 对话：尚未接入", Foreground = Brushes.DimGray, Margin = new Thickness(0, 2, 0, 2) });
        left.Children.Add(LibraryTheme.Card(coverage, new Thickness(0, 0, 0, 12)));
        var scope = new Expander { Header = "内容类型", IsExpanded = true, Margin = new Thickness(0, 0, 0, 10) };
        var scopePanel = new StackPanel { Margin = new Thickness(8) };
        foreach (var pair in new[]
        {
            (LibraryContentType.Conversation, "对话原文"), (LibraryContentType.LongTermMemory, "长期记忆"),
            (LibraryContentType.ProjectRecord, "项目记录"), (LibraryContentType.Timeline, "时间线")
        })
        {
            var check = new CheckBox { Content = pair.Item2, IsChecked = true, Margin = new Thickness(2, 4, 2, 4) };
            _typeChecks[pair.Item1] = check; scopePanel.Children.Add(check);
        }
        scope.Content = scopePanel; left.Children.Add(scope);
        left.Children.Add(_facets);
        body.Children.Add(new ScrollViewer { Content = left, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        VirtualizingPanel.SetIsVirtualizing(_results, true);
        VirtualizingPanel.SetVirtualizationMode(_results, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(_results, true);
        ScrollViewer.SetVerticalScrollBarVisibility(_results, ScrollBarVisibility.Auto);
        ScrollViewer.SetPanningMode(_results, PanningMode.VerticalOnly);
        _results.AddHandler(UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(RouteResultsMouseWheel), true);
        var center = new Grid();
        center.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        center.RowDefinitions.Add(new RowDefinition());
        center.Children.Add(_summary);
        Grid.SetRow(_results, 1); center.Children.Add(_results);
        Grid.SetColumn(center, 2); body.Children.Add(center);
        Grid.SetRow(body, 2); root.Children.Add(body);

        var pager = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
        _previous.Click += async (_, _) => { if (_page > 1) { _page--; await SearchAsync(); } };
        _next.Click += async (_, _) => { if (_last is not null && _page * _last.PageSize < _last.TotalCount) { _page++; await SearchAsync(); } };
        pager.Children.Add(_previous); pager.Children.Add(_next);
        Grid.SetRow(pager, 3); root.Children.Add(pager);
        return root;
    }

    private async Task SearchAsync()
    {
        var uiWatch = Stopwatch.StartNew();
        var generation = Interlocked.Increment(ref _searchGeneration);
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _searchCancellation, cancellation);
        previous?.Cancel();
        previous?.Dispose();
        SetStatus("正在检索…");
        try
        {
            var types = _typeChecks.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToHashSet();
            var role = (_role.SelectedItem as ComboBoxItem)?.Tag as LibraryRole?;
            var request = new SearchRequest(
                _query.Text,
                _fuzzy.IsChecked == true ? LibrarySearchMode.Fuzzy : LibrarySearchMode.Exact,
                types,
                ToDate(_dateFrom.SelectedDate),
                ToDate(_dateTo.SelectedDate),
                LibraryDateField.Occurred,
                _selectedSources.ToHashSet(StringComparer.Ordinal),
                _selectedProjects.ToHashSet(StringComparer.Ordinal),
                role is null ? new HashSet<LibraryRole>() : new HashSet<LibraryRole> { role.Value },
                new HashSet<string>(),
                (_sort.SelectedItem as ComboBoxItem)?.Tag is LibrarySort selectedSort ? selectedSort : LibrarySort.Relevance,
                _page,
                25);
            var response = await _gateway.SearchAsync(request, cancellation.Token);
            if (generation != Volatile.Read(ref _searchGeneration) || cancellation.IsCancellationRequested) return;
            _last = response;
            RenderResults(response);
            RenderFacets(response.Facets);
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle, cancellation.Token);
            uiWatch.Stop();
            SetStatus($"检索完成 · 数据 {response.Elapsed.TotalMilliseconds:N0} 毫秒 · 界面可用 {uiWatch.Elapsed.TotalMilliseconds:N0} 毫秒");
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { ShowError("检索暂时无法完成", "请在“状态”中检查搜索索引，必要时重新建立。", ErrorCode(exception, "SEARCH_FAILED")); }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _searchCancellation, null, cancellation), cancellation)) cancellation.Dispose();
        }
    }
    private void RenderResults(SearchResponse response)
    {
        _results.Items.Clear();
        _summary.Text = response.TotalCount == 0 ? "没有找到符合条件的馆藏。可尝试清除部分筛选。" : $"共 {response.TotalCount:N0} 条 · 第 {response.Page} 页";
        if (response.TotalCount == 0)
        {
            _results.Items.Add(LibraryTheme.Card(new TextBlock { Text = "这里暂时没有结果", FontSize = 18, Foreground = Brushes.DimGray, Margin = new Thickness(20), HorizontalAlignment = HorizontalAlignment.Center }));
        }
        foreach (var hit in response.Hits)
        {
            var panel = new StackPanel();
            var meta = new TextBlock { Foreground = LibraryTheme.Blue, FontWeight = FontWeights.SemiBold };
            meta.Text = $"[{TypeText(hit.ContentType)}]  {hit.OccurredUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {SourceText(hit.Source)}" + (hit.Project == "none" ? "" : $" · {hit.Project}");
            panel.Children.Add(meta);
            panel.Children.Add(new TextBlock { Text = hit.Title, FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = LibraryTheme.Ink, Margin = new Thickness(0, 6, 0, 5), TextTrimming = TextTrimming.CharacterEllipsis });
            panel.Children.Add(HighlightedSnippet(hit.Snippet));
            if (hit.Role is not null) panel.Children.Add(new TextBlock { Text = hit.Role == LibraryRole.User ? "我的消息" : "AI 回复", Foreground = Brushes.DimGray, FontSize = 11, Margin = new Thickness(0, 5, 0, 0) });
            var button = new Button { Content = LibraryTheme.Card(panel, new Thickness(0)), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), Margin = new Thickness(0, 0, 0, 10), HorizontalContentAlignment = HorizontalAlignment.Stretch };
            button.Click += async (_, _) => await OpenHitAsync(hit);
            _results.Items.Add(button);
        }
        _previous.IsEnabled = _page > 1;
        _next.IsEnabled = _page * response.PageSize < response.TotalCount;
    }

    private void RenderFacets(SearchFacets facets)
    {
        _facets.Children.Clear();
        _facets.Children.Add(FacetGroup("来源", facets.Sources, _selectedSources));
        _facets.Children.Add(FacetGroup("项目", facets.Projects, _selectedProjects));
        if (facets.Months.Count > 0)
        {
            var expander = new Expander { Header = "日期（月）", IsExpanded = true, Margin = new Thickness(0, 0, 0, 10) };
            var panel = new StackPanel { Margin = new Thickness(8) };
            foreach (var month in facets.Months.Take(18))
            {
                var button = new Button { Content = $"{month.DisplayName}  ({month.Count:N0})", HorizontalContentAlignment = HorizontalAlignment.Left, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(2) };
                button.Click += async (_, _) => { if (DateOnly.TryParse(month.Key + "-01", out var first)) { _dateFrom.SelectedDate = first.ToDateTime(TimeOnly.MinValue); _dateTo.SelectedDate = first.AddMonths(1).AddDays(-1).ToDateTime(TimeOnly.MinValue); _preset.SelectedIndex = 8; _page = 1; await SearchAsync(); } };
                panel.Children.Add(button);
            }
            expander.Content = panel; _facets.Children.Add(expander);
        }
    }

    private Expander FacetGroup(string title, IReadOnlyList<FacetValue> values, HashSet<string> selected)
    {
        var expander = new Expander { Header = title, IsExpanded = true, Margin = new Thickness(0, 0, 0, 10) };
        var panel = new StackPanel { Margin = new Thickness(8) };
        if (values.Count == 0) panel.Children.Add(new TextBlock { Text = title == "项目" ? "当前无已解析项目记录" : "暂无", Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap });
        foreach (var value in values.Take(30))
        {
            var check = new CheckBox { Content = $"{value.DisplayName}  ({value.Count:N0})", IsChecked = selected.Contains(value.Key), Margin = new Thickness(2, 3, 2, 3), Tag = value.Key };
            check.Click += async (_, _) => { if (check.IsChecked == true) selected.Add(value.Key); else selected.Remove(value.Key); _page = 1; await SearchAsync(); };
            panel.Children.Add(check);
        }
        expander.Content = panel; return expander;
    }

    private async Task OpenHitAsync(SearchHit hit)
    {
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _conversationCancellation, cancellation);
        previous?.Cancel(); previous?.Dispose();
        SetStatus(hit.ContentType == LibraryContentType.Conversation ? "正在打开对话…" : "正在打开馆藏详情…");
        try
        {
            var mode = _fuzzy.IsChecked == true ? LibrarySearchMode.Fuzzy : LibrarySearchMode.Exact;
            if (hit.ContentType == LibraryContentType.Conversation && hit.ConversationId is not null)
            {
                var uiWatch = Stopwatch.StartNew();
                var view = await _gateway.OpenConversationAsync(new ConversationRequest(hit.ConversationId, hit.MessageId, _query.Text, mode), cancellation.Token);
                var reader = new ConversationWindow(_gateway, view, _query.Text, mode) { Owner = this };
                reader.ReaderReady += (_, _) =>
                {
                    uiWatch.Stop();
                    SetStatus($"命中已呈现 · 界面可用 {uiWatch.Elapsed.TotalMilliseconds:N0} 毫秒");
                };
                reader.ShowDialog();
            }
            else
            {
                var record = await _gateway.OpenRecordAsync(new RecordRequest(hit.DocumentId), cancellation.Token);
                new RecordDetailWindow(_gateway, record, _query.Text, mode) { Owner = this }.ShowDialog();
            }
            SetStatus("已返回检索结果，筛选条件保持不变");
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { ShowError("无法打开这条馆藏", "索引可能需要更新或重新建立。", ErrorCode(exception, "RECORD_OPEN_FAILED")); }
        finally { if (ReferenceEquals(Interlocked.CompareExchange(ref _conversationCancellation, null, cancellation), cancellation)) cancellation.Dispose(); }
    }
    private async Task ShowHealthAsync(bool deep)
    {
        StopHealthAutoRefresh();
        _content.Tag = _content.Tag; _content.Children.Clear();
        var panel = new StackPanel { Margin = new Thickness(28) };
        panel.Children.Add(LibraryTheme.Heading("AI 记忆 · 状态"));
        panel.Children.Add(new TextBlock { Text = "检查本地来源、归档、标准对话、索引、整理队列与后台 Agent。", Foreground = Brushes.DimGray, Margin = new Thickness(0, 0, 0, 15) });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var refresh = LibraryTheme.Button("刷新状态", true); refresh.Click += async (_, _) => await ShowHealthAsync(false);
        var diagnose = LibraryTheme.Button("运行诊断"); diagnose.Click += async (_, _) => await ShowHealthAsync(true);
        buttons.Children.Add(refresh); buttons.Children.Add(diagnose); panel.Children.Add(buttons);
        var extractionButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 15) };
        var pause = LibraryTheme.Button("暂停自动整理");
        var resume = LibraryTheme.Button("恢复自动整理");
        var run = LibraryTheme.Button("立即整理");
        var stop = LibraryTheme.Button("停止本轮整理");
        pause.Click += async (_, _) => { ShowOperation(await _gateway.PauseExtractionAsync()); await RefreshHealthConditionsAsync(); };
        resume.Click += async (_, _) => { ShowOperation(await _gateway.ResumeAutomaticExtractionAsync()); await RefreshHealthConditionsAsync(); };
        run.Click += async (_, _) =>
        {
            var current = await _gateway.GetExtractionControlAsync();
            if (current.ManualRun?.IsActive == true)
            {
                SetStatus($"已显示现有手动任务 {current.ManualRun.RunId}；未创建第二轮任务。");
                await RefreshHealthConditionsAsync();
                return;
            }
            run.IsEnabled = false;
            SetStatus("已请求后台 Agent 开始手动整理；进度将自动刷新…");
            var progress = new Progress<ExtractionBatchView>(batch =>
                SetStatus($"手动整理：已检查 {batch.Scanned:N0}，耐久完成 {batch.DurableCompleted:N0}，剩余 {batch.PendingAfter:N0}"));
            UserOperationResult result;
            try { result = await _gateway.RunExtractionNowAsync(25, progress); }
            catch (Exception exception) { result = new UserOperationResult(false, "本次整理未完成", "待整理内容仍已保留。", ErrorCode(exception, "EXTRACTION_INTERNAL_ERROR")); }
            ShowOperation(result);
            await RefreshHealthConditionsAsync();
        };
        stop.Click += async (_, _) =>
        {
            stop.IsEnabled = false;
            SetStatus("正在安全停止；当前最小事务完成后不会再领取新批次…");
            ShowOperation(await _gateway.StopExtractionNowAsync());
            await RefreshHealthConditionsAsync();
        };
        extractionButtons.Children.Add(pause); extractionButtons.Children.Add(resume); extractionButtons.Children.Add(run); extractionButtons.Children.Add(stop); panel.Children.Add(extractionButtons);
        _livePauseButton = pause; _liveResumeButton = resume; _liveRunButton = run; _liveStopButton = stop;
        var liveStatus = new StackPanel();
        panel.Children.Add(LibraryTheme.Card(liveStatus, new Thickness(0, 0, 0, 12)));
        try
        {
            SetStatus(deep ? "正在运行完整诊断…" : "正在读取状态…");
            var report = await _gateway.GetHealthAsync(deep);
            var extractionControl = await _gateway.GetExtractionControlAsync();
            RenderExtractionConditions(liveStatus, extractionControl);
            StartHealthAutoRefresh(liveStatus);
            panel.Children.Insert(1, new TextBlock { Text = HealthText(report.Level), Foreground = HealthBrush(report.Level), FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 8) });
            foreach (var item in report.Components)
            {
                var row = new Grid(); row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) }); row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) }); row.ColumnDefinitions.Add(new ColumnDefinition());
                row.Children.Add(new TextBlock { Text = item.NameZhCn, FontWeight = FontWeights.SemiBold });
                var state = new TextBlock { Text = item.StatusZhCn, Foreground = HealthBrush(item.Level) }; Grid.SetColumn(state, 1); row.Children.Add(state);
                var detail = new TextBlock { Text = item.ExplanationZhCn + (item.ErrorCode is null ? "" : $"  错误代码：{item.ErrorCode}"), TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray }; Grid.SetColumn(detail, 2); row.Children.Add(detail);
                panel.Children.Add(LibraryTheme.Card(row, new Thickness(0, 0, 0, 6)));
            }
            SetStatus($"状态检查完成 · {report.CheckedUtc.ToLocalTime():HH:mm:ss}；实时整理数据每秒轻量更新");
        }
        catch (Exception exception) { panel.Children.Add(LibraryTheme.Card(new TextBlock { Text = $"状态检查未完成\n错误代码：{ErrorCode(exception, "HEALTH_CHECK_FAILED")}" })); }
        _content.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
    }

    private void StartHealthAutoRefresh(StackPanel conditions)
    {
        _healthRefreshCancellation = new CancellationTokenSource();
        _liveExtractionConditions = conditions;
        _healthRefreshTimer.Start();
    }

    private void StopHealthAutoRefresh()
    {
        _healthRefreshTimer.Stop();
        _healthRefreshCancellation?.Cancel();
        _healthRefreshCancellation?.Dispose();
        _healthRefreshCancellation = null;
        _liveExtractionConditions = null;
        _idleProgress.Clear();
    }

    private async Task RefreshHealthConditionsAsync()
    {
        if (_healthRefreshInFlight || _liveExtractionConditions is null || _healthRefreshCancellation is null) return;
        _healthRefreshInFlight = true;
        var cancellation = _healthRefreshCancellation;
        var target = _liveExtractionConditions;
        try
        {
            var control = await _gateway.GetExtractionControlAsync(cancellation.Token);
            if (!cancellation.IsCancellationRequested && ReferenceEquals(target, _liveExtractionConditions))
                RenderExtractionConditions(target, control);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!cancellation.IsCancellationRequested && ReferenceEquals(target, _liveExtractionConditions))
                target.Children.Add(new TextBlock { Text = "实时状态刷新暂时不可用；不会影响数据安全。", Foreground = Brushes.DarkGoldenrod, Margin = new Thickness(0, 8, 0, 0) });
        }
        finally { _healthRefreshInFlight = false; }
    }

    private void RenderExtractionConditions(StackPanel panel, ExtractionControlView control)
    {
        panel.Children.Clear();
        var ipc = control.AgentIpc;
        if (ipc is not null)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"后台 Agent：{ipc.StateZhCn}\n进程：{Mark(ipc.AgentProcessAlive)}    IPC：{Mark(ipc.AgentIpcReady)}    协议：{Mark(ipc.AgentProtocolCompatible)}    心跳：{Mark(ipc.AgentHeartbeatFresh)}",
                Foreground = ipc.AgentIpcReady ? new SolidColorBrush(Color.FromRgb(37, 126, 75)) : Brushes.DarkGoldenrod,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });
        }
        var manual = control.ManualRun;
        var manualState = manual?.StateZhCn ?? "未运行";
        panel.Children.Add(new TextBlock { Text = "手动整理：" + manualState, FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        panel.Children.Add(new TextBlock { Text = $"待整理：{control.PendingCount:N0} 条（实时）", Foreground = Brushes.DimGray, Margin = new Thickness(0, 0, 0, 8) });
        if (manual is not null && manual.RunId is not null && manual.TargetAtStart > 0)
        {
            var target = Math.Max(0, manual.TargetAtStart);
            var completed = Math.Max(0, manual.DurableCompleted);
            var percent = target == 0 ? 0 : Math.Min(100, 100.0 * completed / target);
            panel.Children.Add(new ProgressBar
            {
                Minimum = 0,
                Maximum = Math.Max(1, target),
                Value = Math.Min(completed, Math.Max(1, target)),
                IsIndeterminate = manual.IsActive && target == 0,
                Height = 18,
                Margin = new Thickness(0, 2, 0, 5)
            });
            panel.Children.Add(new TextBlock { Text = $"{completed:N0} / {target:N0}  ({percent:N1}%)", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 7) });
            panel.Children.Add(new TextBlock
            {
                Text = $"Run-ID：{manual.RunId}    执行者：{manual.ExecutionOwnerZhCn}    执行权：{manual.LeaseStateZhCn}\n" +
                       $"已检查：{manual.Scanned:N0}    新增候选：{manual.CandidateCreated:N0}    更新记忆：{manual.MemoryUpdated:N0}    无需记录：{manual.Omitted:N0}    失败：{manual.Failed:N0}\n" +
                       $"当前 batch：{manual.CurrentBatch:N0}（每批 {manual.BatchSize:N0}）    期间新增待整理：{manual.DuringRunAdded:N0}    当前剩余：{manual.PendingAfter:N0}    耗时：{manual.Elapsed:hh\\:mm\\:ss}\n" +
                       $"IPC：{manual.IpcStateZhCn}    最后进度：{(manual.LastProgressAt is DateTime progressAt ? progressAt.ToLocalTime().ToString("HH:mm:ss") : "—")}",                Foreground = Brushes.DimGray,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            });
            if (manual.IsStalled)
                panel.Children.Add(new TextBlock { Text = "进度超过安全时限未变化，Agent 正在恢复同一 Run-ID。", Foreground = Brushes.DarkGoldenrod, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
            if (!string.IsNullOrWhiteSpace(manual.BlockedReason))
            {
                var error = manual.BlockedReason == "EXTRACTION_CANCELLED" ? null : manual.BlockedReason;
                panel.Children.Add(new TextBlock { Text = error is null ? "本轮已在安全边界停止。" : $"暂停/失败原因：{error}", Foreground = error is null ? Brushes.DimGray : Brushes.DarkGoldenrod, TextWrapping = TextWrapping.Wrap });
            }
        }
        else
        {
            panel.Children.Add(new TextBlock { Text = "尚未启动手动整理。", Foreground = Brushes.DimGray, Margin = new Thickness(0, 0, 0, 8) });
        }

        panel.Children.Add(new Separator { Margin = new Thickness(0, 8, 0, 10) });
        panel.Children.Add(new TextBlock { Text = "自动整理模式：" + ExtractionModeProjection.UserModeZhCn(control), FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 5) });
        panel.Children.Add(new TextBlock { Text = "当前状态：" + control.StateZhCn, Foreground = control.IsPaused ? Brushes.DimGray : LibraryTheme.Blue, Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap });
        foreach (var condition in control.Conditions ?? [])
            panel.Children.Add(new TextBlock { Text = $"{condition.NameZhCn}：{condition.CurrentZhCn} / {condition.RequirementZhCn}    {(condition.Satisfied ? "✓" : "✗")}", Foreground = condition.Satisfied ? new SolidColorBrush(Color.FromRgb(37, 126, 75)) : Brushes.DarkGoldenrod, Margin = new Thickness(0, 2, 0, 2), TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrWhiteSpace(control.EstimatedStartZhCn))
            panel.Children.Add(new TextBlock { Text = control.EstimatedStartZhCn, Foreground = LibraryTheme.Blue, Margin = new Thickness(0, 8, 0, 0) });
        panel.Children.Add(new TextBlock { Text = IdleProgressText(control), Foreground = Brushes.DimGray, Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap });

        if (_livePauseButton is not null) _livePauseButton.IsEnabled = control.CanPause;
        if (_liveResumeButton is not null) _liveResumeButton.IsEnabled = control.CanResume;
        if (_liveRunButton is not null)
        {
            _liveRunButton.IsEnabled = control.CanRunNow;
            _liveRunButton.Content = control.ManualRun?.IsActive == true ? "手动整理进行中" : "立即整理";
        }
        if (_liveStopButton is not null) _liveStopButton.IsEnabled = control.CanStopManual;
    }

    private static string Mark(bool value) => value ? "✓" : "✗";

    private string IdleProgressText(ExtractionControlView control)
    {
        if (!control.UserIdleSourceAvailable || control.UserIdleSeconds is null)
        {
            _idleProgress.Clear();
            return "实时空闲记录：Windows 输入状态暂时无法读取。";
        }

        var now = DateTime.UtcNow;
        var idle = Math.Max(0, control.UserIdleSeconds.Value);
        if (_idleProgress.Count > 0 && idle + 1 < _idleProgress[^1].IdleSeconds)
            _idleProgress.Clear();
        _idleProgress.Add((now, idle));
        while (_idleProgress.Count > 31) _idleProgress.RemoveAt(0);
        var observed = _idleProgress.Count < 2 ? 0 : (int)Math.Floor((_idleProgress[^1].ObservedUtc - _idleProgress[0].ObservedUtc).TotalSeconds);
        var sequence = string.Join(" → ", _idleProgress.Select(sample => TimeSpan.FromSeconds(sample.IdleSeconds).ToString(@"m\:ss")));
        var state = observed >= 30 ? "30 秒无输入观察已完成" : $"无输入观察 {observed}/30 秒";
        return $"实时空闲记录（每秒只读刷新）：{state}\n{sequence}";
    }
    private async Task ShowSettingsAsync()
    {
        StopHealthAutoRefresh();
        _content.Children.Clear();
        var panel = new StackPanel { Margin = new Thickness(32), MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(LibraryTheme.Heading("设置"));
        try
        {
            var settings = await _gateway.GetSettingsAsync();
            var settingsHealth = (await _gateway.GetHealthAsync(false)).Components.FirstOrDefault(item => item.Key == "settings");
            if (settingsHealth?.Level != ProductHealthLevel.Green)
                panel.Children.Add(LibraryTheme.Card(new TextBlock { Text = settingsHealth?.ExplanationZhCn ?? "设置已使用安全默认值。", Foreground = Brushes.DarkGoldenrod, TextWrapping = TextWrapping.Wrap }, new Thickness(0, 6, 0, 12)));
            var startup = await _gateway.GetStartupRegistrationAsync();
            var startupToggle = new CheckBox { Content = "开机自动启动", IsChecked = startup.Enabled, FontSize = 15, Margin = new Thickness(0, 10, 0, 8) };
            panel.Children.Add(startupToggle);

            TextBox Number(string value, double width = 120) => new() { Text = value, Width = width, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 10) };
            void AddField(string label, Control control) { panel.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold }); panel.Children.Add(control); }
            void SelectTagged(ComboBox combo, object value)
            {
                combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().First(item => Equals(item.Tag, value));
            }

            var policyMode = new ComboBox { Width = 300, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 10) };
            foreach (var pair in new[]
            {
                (ExtractionPolicyMode.LightLoad, "轻负载时自动整理（默认）"),
                (ExtractionPolicyMode.IdleOnly, "仅系统空闲时整理"),
                (ExtractionPolicyMode.ManualOnly, "仅手动整理")
            })
                policyMode.Items.Add(new ComboBoxItem { Content = pair.Item2, Tag = pair.Item1 });
            SelectTagged(policyMode, settings.ExtractionPolicy);
            AddField("自动整理模式", policyMode);
            panel.Children.Add(new TextBlock
            {
                Text = "轻负载模式下，键盘和鼠标活动不会单独阻止整理；使用电脑时采用较小批次和较低进程优先级。仅系统空闲模式才应用“用户无操作时间”。“立即整理”仍绕过所有软自动条件。",
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 0, 0, 14),
                TextWrapping = TextWrapping.Wrap
            });

            var intensity = new ComboBox { Width = 240, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 12) };
            foreach (var pair in new[] { (ExtractionIntensity.Conservative, "保守"), (ExtractionIntensity.Balanced, "平衡（默认）"), (ExtractionIntensity.Aggressive, "积极"), (ExtractionIntensity.Custom, "自定义") })
                intensity.Items.Add(new ComboBoxItem { Content = pair.Item2, Tag = pair.Item1 });
            SelectTagged(intensity, settings.ExtractionIntensity);
            AddField("整理强度", intensity);

            var activeBatch = Number(settings.ActiveUserBatchSize.ToString());
            var normalBatch = Number(settings.ExtractionBatchSize.ToString());
            var idle = Number(settings.UserIdleMinutes.ToString());
            var cpuStart = Number(settings.CpuStartThresholdPercent.ToString());
            var cpuPause = Number(settings.CpuPauseThresholdPercent.ToString());
            var startDuration = Number(settings.StartConditionDurationSeconds.ToString());
            var pauseDuration = Number(settings.PauseConditionDurationSeconds.ToString());
            var minimumMemory = Number(settings.MinimumAvailableMemoryGb.ToString("0.##"));
            var maxPressure = Number(settings.MaximumMemoryPressurePercent.ToString());
            var manualBudget = Number(settings.ManualRunItemBudget.ToString());
            AddField("使用电脑时每批检查条数", activeBatch);
            AddField("系统空闲时每批检查条数", normalBatch);
            AddField("用户无操作时间（分钟，仅系统空闲模式）", idle);
            AddField("CPU 开始整理阈值（%）", cpuStart);
            AddField("CPU 暂停整理阈值（%）", cpuPause);
            AddField("开始条件持续时间（秒）", startDuration);
            AddField("暂停条件持续时间（秒）", pauseDuration);
            AddField("最低可用内存（GB）", minimumMemory);
            AddField("最大内存压力（%）", maxPressure);
            AddField("一次“立即整理”最多检查条数", manualBudget);

            var detectHeavy = new CheckBox { Content = "检测高负载程序", IsChecked = settings.DetectHeavyProcesses, FontSize = 15, Margin = new Thickness(0, 4, 0, 8) };
            panel.Children.Add(detectHeavy);
            var heavy = new TextBox { Text = string.Join(Environment.NewLine, settings.HeavyProcessNames), Width = 540, Height = 130, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
            AddField("高负载程序列表（每行一个，可添加或删除）", heavy);
            var restoreHeavy = LibraryTheme.Button("恢复默认程序列表"); restoreHeavy.HorizontalAlignment = HorizontalAlignment.Left;
            restoreHeavy.Click += (_, _) => heavy.Text = string.Join(Environment.NewLine, ProductSettingsDefaults.HeavyProcessNames);
            panel.Children.Add(restoreHeavy);

            var editing = false;
            intensity.SelectionChanged += (_, _) =>
            {
                if (editing || (intensity.SelectedItem as ComboBoxItem)?.Tag is not ExtractionIntensity selected || selected == ExtractionIntensity.Custom) return;
                var preset = ProductSettingsDefaults.ApplyIntensity(settings, selected);
                editing = true;
                idle.Text = preset.UserIdleMinutes.ToString(); cpuStart.Text = preset.CpuStartThresholdPercent.ToString(); cpuPause.Text = preset.CpuPauseThresholdPercent.ToString();
                editing = false;
            };
            foreach (var box in new[] { idle, cpuStart, cpuPause, startDuration, pauseDuration, minimumMemory, maxPressure })
                box.TextChanged += (_, _) => { if (!editing) SelectTagged(intensity, ExtractionIntensity.Custom); };

            var save = LibraryTheme.Button("保存设置", true); save.HorizontalAlignment = HorizontalAlignment.Left; save.Margin = new Thickness(0, 18, 0, 20);
            save.Click += async (_, _) =>
            {
                if (!int.TryParse(activeBatch.Text, out var activeBatchValue) || !int.TryParse(normalBatch.Text, out var normalBatchValue) ||
                    !int.TryParse(idle.Text, out var idleValue) || !int.TryParse(cpuStart.Text, out var cpuStartValue) || !int.TryParse(cpuPause.Text, out var cpuPauseValue) ||
                    !int.TryParse(startDuration.Text, out var startValue) || !int.TryParse(pauseDuration.Text, out var pauseValue) ||
                    !double.TryParse(minimumMemory.Text, out var memoryValue) || !int.TryParse(maxPressure.Text, out var pressureValue) || !int.TryParse(manualBudget.Text, out var budgetValue))
                { ShowError("设置格式不正确", "请输入有效数字。", "SETTINGS_NUMBER_INVALID"); return; }
                var selectedIntensity = (ExtractionIntensity)((ComboBoxItem)intensity.SelectedItem).Tag;
                var selectedPolicy = (ExtractionPolicyMode)((ComboBoxItem)policyMode.SelectedItem).Tag;
                var updated = settings with
                {
                    SchemaVersion = ProductSettingsDefaults.CurrentSchemaVersion,
                    StartupEnabled = startupToggle.IsChecked == true,
                    ExtractionPolicy = selectedPolicy,
                    ExtractionIntensity = selectedIntensity,
                    ActiveUserBatchSize = activeBatchValue,
                    ExtractionBatchSize = normalBatchValue,
                    UserIdleMinutes = idleValue,
                    CpuStartThresholdPercent = cpuStartValue,
                    CpuPauseThresholdPercent = cpuPauseValue,
                    StartConditionDurationSeconds = startValue,
                    PauseConditionDurationSeconds = pauseValue,
                    MinimumAvailableMemoryGb = memoryValue,
                    MaximumMemoryPressurePercent = pressureValue,
                    DetectHeavyProcesses = detectHeavy.IsChecked == true,
                    ManualRunItemBudget = budgetValue,
                    HeavyProcessNames = heavy.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                };
                var saved = await _gateway.SaveSettingsAsync(updated);
                if (!saved.Succeeded) { ShowOperation(saved); return; }
                var startupResult = await _gateway.SetStartupRegistrationAsync(startupToggle.IsChecked == true);
                ShowOperation(startupResult.Succeeded ? saved with { ExplanationZhCn = saved.ExplanationZhCn + " " + startupResult.ExplanationZhCn } : startupResult);
            };
            panel.Children.Add(save);
        }
        catch (Exception exception) { panel.Children.Add(new TextBlock { Text = $"设置无法读取。\n错误代码：{ErrorCode(exception, "SETTINGS_READ_FAILED")}" }); }
        _content.Children.Add(new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        SetStatus("设置会持久保存；不会影响原始归档与标准对话的持续保存");
    }
    private void ApplyPreset()
    {
        if ((_preset.SelectedItem as ComboBoxItem)?.Tag is not LibraryDatePreset preset || preset is LibraryDatePreset.None or LibraryDatePreset.Custom) return;
        var range = LibraryDatePresets.Resolve(preset, DateOnly.FromDateTime(DateTime.Today));
        _dateFrom.SelectedDate = range.From?.ToDateTime(TimeOnly.MinValue);
        _dateTo.SelectedDate = range.To?.ToDateTime(TimeOnly.MinValue);
    }

    private void MarkCustomDate()
    {
        if (_updatingDatePreset) return;
        if (_preset.Items.Count > 8) _preset.SelectedIndex = 8;
    }

    private async Task ResetFiltersAsync()
    {
        _query.Clear(); _exact.IsChecked = true; _fuzzy.IsChecked = false;
        _updatingDatePreset = true;
        try { _preset.SelectedIndex = 0; _dateFrom.SelectedDate = null; _dateTo.SelectedDate = null; }
        finally { _updatingDatePreset = false; }
        _role.SelectedIndex = 0; _sort.SelectedIndex = 0;
        foreach (var check in _typeChecks.Values) check.IsChecked = true;
        _selectedSources.Clear(); _selectedProjects.Clear(); _page = 1;
        await SearchAsync();
    }
    private void RouteResultsMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var viewer = FindVisualChild<ScrollViewer>(_results);
        if (viewer is null) return;
        var steps = Math.Max(1, Math.Abs(e.Delta) / 120) * 3;
        for (var index = 0; index < steps; index++)
        {
            if (e.Delta > 0) viewer.LineUp(); else viewer.LineDown();
        }
        e.Handled = true;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) return match;
            var nested = FindVisualChild<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }
    private static TextBlock HighlightedSnippet(string text)
    {
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = LibraryTheme.Ink, FontSize = 13.5, LineHeight = 21 };
        var cursor = 0;
        while (cursor < text.Length)
        {
            var open = text.IndexOf('【', cursor); var close = open < 0 ? -1 : text.IndexOf('】', open + 1);
            if (open < 0 || close < 0) { block.Inlines.Add(new Run(text[cursor..])); break; }
            if (open > cursor) block.Inlines.Add(new Run(text[cursor..open]));
            block.Inlines.Add(new Run(text[(open + 1)..close]) { Background = new SolidColorBrush(Color.FromRgb(255, 235, 163)), FontWeight = FontWeights.SemiBold });
            cursor = close + 1;
        }
        return block;
    }

    private static TextBlock Label(string text) => new() { Text = text, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4) };
    private static FrameworkElement Spacer() => new Border { Width = 16 };
    private static DateOnly? ToDate(DateTime? value) => value is null ? null : DateOnly.FromDateTime(value.Value);
    private static string TypeText(LibraryContentType type) => type switch { LibraryContentType.Conversation => "对话", LibraryContentType.LongTermMemory => "长期记忆", LibraryContentType.ProjectRecord => "项目记录", LibraryContentType.Timeline => "时间线", _ => "馆藏" };
    private static string SourceText(string source) => source.Contains("work", StringComparison.OrdinalIgnoreCase) ? "Work" : source.Contains("chatgpt", StringComparison.OrdinalIgnoreCase) ? "ChatGPT" : source == "unknown" ? "来源未知" : source;
    private static string HealthText(ProductHealthLevel level) => level switch { ProductHealthLevel.Green => "● 正常", ProductHealthLevel.Yellow => "● 需要注意", ProductHealthLevel.Orange => "● 采集受限", ProductHealthLevel.Red => "● 存在数据风险", _ => "● 状态未知" };
    private static Brush HealthBrush(ProductHealthLevel level) => level switch { ProductHealthLevel.Green => new SolidColorBrush(Color.FromRgb(37, 126, 75)), ProductHealthLevel.Yellow => new SolidColorBrush(Color.FromRgb(180, 125, 12)), ProductHealthLevel.Orange => new SolidColorBrush(Color.FromRgb(202, 91, 27)), ProductHealthLevel.Red => Brushes.Firebrick, _ => Brushes.Gray };
    private void SetStatus(string text) => _status.Text = text;
    private void ShowOperation(UserOperationResult result) => MessageBox.Show(this, result.ExplanationZhCn + (result.ErrorCode is null ? "" : $"\n\n技术代码：{result.ErrorCode}"), result.TitleZhCn, MessageBoxButton.OK, result.Succeeded ? MessageBoxImage.Information : MessageBoxImage.Warning);
    private void ShowError(string title, string explanation, string code) => MessageBox.Show(this, explanation + $"\n\n错误代码：{code}", title, MessageBoxButton.OK, MessageBoxImage.Warning);
    private static string ErrorCode(Exception exception, string fallback) => exception.GetType().GetProperty("Code")?.GetValue(exception) as string ?? fallback;
}
