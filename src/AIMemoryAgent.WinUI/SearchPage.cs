using System.Diagnostics;
using AIMemoryAgent.Access;
using AIMemoryAgent.Presentation;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace AIMemoryAgent.WinUI;

public sealed partial class MainWindow
{
    private TextBox? _queryBox;
    private ComboBox? _searchMode;
    private ComboBox? _sortMode;
    private CalendarDatePicker? _dateFrom;
    private CalendarDatePicker? _dateTo;
    private CheckBox? _unlimitedDate;
    private StackPanel? _sourceFacets;
    private StackPanel? _projectFacets;
    private readonly Dictionary<LibraryContentType, CheckBox> _contentTypeChecks = new();
    private readonly Dictionary<LibraryRole, CheckBox> _roleChecks = new();
    private readonly LibraryFacetDraft _facetDraft = new();
    private bool _facetDraftInitialized;
    private ListView? _searchResults;
    private TextBlock? _searchSummary;
    private InfoBar? _searchCoverageBanner;
    private ProgressRing? _searchBusy;
    private Button? _previousPage;
    private Button? _nextPage;
    private string? _searchReturnDocumentId;
    private double? _searchReturnOffset;
    private Stopwatch? _searchClickWatch;
    private readonly UiLatencySeries _searchUiLatency = new();

    private FrameworkElement BuildSearchPage()
    {
        var root = new Grid { Padding = new Thickness(20, 8, 20, 20), ColumnSpacing = 16 };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(292) });
        root.ColumnDefinitions.Add(new ColumnDefinition());

        var filters = new StackPanel { Spacing = 12 };
        filters.Children.Add(new TextBlock { Text = "筛选", FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        filters.Children.Add(new TextBlock { Text = "检索方式" });
        _searchMode = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { "精确检索", "模糊检索" }, SelectedIndex = 0 };
        filters.Children.Add(_searchMode);
        filters.Children.Add(new TextBlock { Text = "内容类型", Margin = new Thickness(0, 8, 0, 0) });
        foreach (var type in Enum.GetValues<LibraryContentType>())
        {
            var check = new CheckBox { Content = TypeText(type), IsChecked = true, Tag = type };
            _contentTypeChecks[type] = check; filters.Children.Add(check);
        }
        filters.Children.Add(new TextBlock { Text = "馆藏记录日期", Margin = new Thickness(0, 8, 0, 0) });
        _unlimitedDate = new CheckBox { Content = "不限日期", IsChecked = true };
        _unlimitedDate.Checked += (_, _) => { if (_dateFrom is not null) _dateFrom.Date = null; if (_dateTo is not null) _dateTo.Date = null; };
        filters.Children.Add(_unlimitedDate);
        _dateFrom = new CalendarDatePicker { PlaceholderText = "开始日期", HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
        _dateTo = new CalendarDatePicker { PlaceholderText = "结束日期", HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
        _unlimitedDate.Checked += (_, _) => { _dateFrom.IsEnabled = false; _dateTo.IsEnabled = false; };
        _unlimitedDate.Unchecked += (_, _) => { _dateFrom.IsEnabled = true; _dateTo.IsEnabled = true; };
        filters.Children.Add(_dateFrom); filters.Children.Add(_dateTo);
        filters.Children.Add(new TextBlock { Text = "来源", Margin = new Thickness(0, 8, 0, 0) });
        _sourceFacets = new StackPanel { Spacing = 2 };
        filters.Children.Add(_sourceFacets);
        filters.Children.Add(new TextBlock { Text = "项目", Margin = new Thickness(0, 8, 0, 0) });
        _projectFacets = new StackPanel { Spacing = 2 };
        filters.Children.Add(_projectFacets);
        filters.Children.Add(new TextBlock { Text = "角色", Margin = new Thickness(0, 8, 0, 0) });
        foreach (var role in Enum.GetValues<LibraryRole>())
        {
            var check = new CheckBox { Content = role == LibraryRole.User ? "用户" : "助手", Tag = role };
            _roleChecks[role] = check; filters.Children.Add(check);
        }
        filters.Children.Add(new TextBlock { Text = "排序", Margin = new Thickness(0, 8, 0, 0) });
        _sortMode = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { "相关度", "最新", "最早" }, SelectedIndex = 0 };
        filters.Children.Add(_sortMode);
        var actions = new Grid { ColumnSpacing = 8 };
        actions.ColumnDefinitions.Add(new ColumnDefinition()); actions.ColumnDefinitions.Add(new ColumnDefinition());
        var apply = new Button { Content = "应用筛选", HorizontalAlignment = HorizontalAlignment.Stretch };
        var reset = new Button { Content = "重置筛选", HorizontalAlignment = HorizontalAlignment.Stretch };
        Grid.SetColumn(reset, 1); actions.Children.Add(apply); actions.Children.Add(reset); filters.Children.Add(actions);
        apply.Click += async (_, _) => await ApplySearchFromUiAsync();
        reset.Click += async (_, _) => await ResetSearchAsync();
        var filterScroll = new ScrollViewer { Content = filters, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        root.Children.Add(Card(filterScroll));

        var main = new Grid { RowSpacing = 12 };
        main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        main.RowDefinitions.Add(new RowDefinition());
        main.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var searchRow = new Grid { ColumnSpacing = 8 };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition());
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _queryBox = new TextBox { PlaceholderText = "搜索对话、记忆、项目记录或时间线…", HorizontalAlignment = HorizontalAlignment.Stretch };
        _queryBox.KeyDown += async (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) await ApplySearchFromUiAsync(); };
        var search = new Button { Content = "搜索", MinWidth = 88 };
        search.Click += async (_, _) => await ApplySearchFromUiAsync();
        Grid.SetColumn(search, 1); searchRow.Children.Add(_queryBox); searchRow.Children.Add(search); main.Children.Add(searchRow);

        _searchCoverageBanner = new InfoBar
        {
            IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Informational,
            Title = "当前馆藏范围",
            Message = "正在读取来源…"
        };
        Grid.SetRow(_searchCoverageBanner, 1); main.Children.Add(_searchCoverageBanner);

        _searchResults = new ListView
        {
            IsItemClickEnabled = true,
            SelectionMode = ListViewSelectionMode.Single,
            ItemTemplate = SearchResultTemplate(),
            ItemsPanel = VirtualizedItemsPanel(),
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_searchResults, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollMode(_searchResults, ScrollMode.Enabled);
        _searchResults.ItemClick += SearchResultClicked;
        _searchResults.ContainerContentChanging += SearchContainerChanging;
        Grid.SetRow(_searchResults, 2); main.Children.Add(_searchResults);

        var footer = new Grid { ColumnSpacing = 10 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition());
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _searchBusy = new ProgressRing { Width = 22, Height = 22, IsActive = false };
        _searchSummary = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.75 };
        _previousPage = new Button { Content = "上一页" }; _nextPage = new Button { Content = "下一页" };
        _previousPage.Click += async (_, _) => await _searchController.GoToPageAsync(_searchController.State.Filter.Page - 1, _lifetime.Token);
        _nextPage.Click += async (_, _) => await _searchController.GoToPageAsync(_searchController.State.Filter.Page + 1, _lifetime.Token);
        footer.Children.Add(_searchBusy); Grid.SetColumn(_searchSummary, 1); footer.Children.Add(_searchSummary);
        Grid.SetColumn(_previousPage, 2); footer.Children.Add(_previousPage); Grid.SetColumn(_nextPage, 3); footer.Children.Add(_nextPage);
        Grid.SetRow(footer, 3); main.Children.Add(footer);
        Grid.SetColumn(main, 1); root.Children.Add(main);
        return root;
    }

    private async Task ApplySearchFromUiAsync()
    {
        if (_queryBox is null) return;
        CaptureFacetDraft();
        _searchClickWatch = Stopwatch.StartNew();
        var contentTypes = _contentTypeChecks.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToHashSet();
        if (contentTypes.Count == 0) contentTypes = Enum.GetValues<LibraryContentType>().ToHashSet();
        var roles = _roleChecks.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToHashSet();
        var unlimited = _unlimitedDate?.IsChecked == true;
        var filter = _facetDraft.ApplyTo(new LibraryFilterState(
            _queryBox.Text,
            _searchMode?.SelectedIndex == 1 ? LibrarySearchMode.Fuzzy : LibrarySearchMode.Exact,
            contentTypes,
            unlimited ? null : ToDate(_dateFrom?.Date),
            unlimited ? null : ToDate(_dateTo?.Date),
            LibraryDateField.Occurred,
            new HashSet<string>(), new HashSet<string>(), roles, new HashSet<string>(),
            _sortMode?.SelectedIndex switch { 1 => LibrarySort.Newest, 2 => LibrarySort.Oldest, _ => LibrarySort.Relevance },
            1, 25));
        await _searchController.ApplyAsync(filter, _lifetime.Token);
        await RefreshSourceCoverageAsync();
    }

    private async Task ResetSearchAsync()
    {
        if (_queryBox is not null) _queryBox.Text = "";
        if (_searchMode is not null) _searchMode.SelectedIndex = 0;
        if (_sortMode is not null) _sortMode.SelectedIndex = 0;
        if (_unlimitedDate is not null) _unlimitedDate.IsChecked = true;
        foreach (var check in _contentTypeChecks.Values) check.IsChecked = true;
        foreach (var check in _roleChecks.Values) check.IsChecked = false;
        SetFacetChecks(_sourceFacets, new HashSet<string>()); SetFacetChecks(_projectFacets, new HashSet<string>());
        _facetDraft.Reset(); _facetDraftInitialized = true;
        _searchClickWatch = Stopwatch.StartNew();
        await _searchController.ResetAsync(_lifetime.Token);
    }

    private void RenderSearchState(SearchPresentationState state)
    {
        if (_searchResults is null) return;
        _searchBusy!.IsActive = state.IsBusy;
        if (state.ErrorZhCn is not null) ShowNotice("检索失败", state.ErrorZhCn + CodeSuffix(state.ErrorCode), InfoBarSeverity.Warning);
        if (state.Response is null)
        {
            _searchResults.ItemsSource = null;
            _searchSummary!.Text = state.ErrorZhCn ?? (state.IsBusy ? "正在检索…" : "尚未检索");
            _previousPage!.IsEnabled = false; _nextPage!.IsEnabled = false;
            return;
        }
        if (!state.IsBusy && state.ErrorZhCn is null && _notice.Title == "检索失败") _notice.IsOpen = false;
        CaptureFacetDraft();
        if (!_facetDraftInitialized)
        {
            _facetDraft.ReplaceSources(state.Filter.Sources);
            _facetDraft.ReplaceProjects(state.Filter.Projects);
            _facetDraftInitialized = true;
        }
        var items = state.Response.Hits.Select(hit => new SearchResultItem(hit, hit.Title,
            $"{TypeText(hit.ContentType)} · {SourceLabels.DisplayName(hit.Source)} · {ProjectText(hit.Project)} · {hit.OccurredUtc.ToLocalTime():yyyy-MM-dd HH:mm}",
            hit.Snippet, TypeText(hit.ContentType))).ToArray();
        _searchResults.ItemsSource = items;
        _searchSummary!.Text = $"共 {state.Response.TotalCount:N0} 条索引记录 · 第 {state.Response.Page:N0} 页 · 后端 {state.Response.Elapsed.TotalMilliseconds:F0} ms";
        _previousPage!.IsEnabled = state.Response.Page > 1;
        _nextPage!.IsEnabled = state.Response.Page * state.Response.PageSize < state.Response.TotalCount;
        UpdateFacets(_sourceFacets!, _facetDraft.PresentSources(state.Response.Facets.Sources));
        UpdateFacets(_projectFacets!, _facetDraft.PresentProjects(state.Response.Facets.Projects));
        if (!state.IsBusy && _searchClickWatch is not null)
        {
            var watch = _searchClickWatch; _searchClickWatch = null;
            AfterRender(() =>
            {
                watch.Stop(); _searchUiLatency.Add(watch.Elapsed);
                _searchSummary.Text += $" · 界面可交互 {watch.Elapsed.TotalMilliseconds:F0} ms · p95 {_searchUiLatency.Percentile95Milliseconds:F0} ms";
            });
        }
    }

    private async void SearchResultClicked(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is not SearchResultItem item) return;
        _searchReturnDocumentId = item.Hit.DocumentId;
        _searchResults!.SelectedItem = item;
        _searchReturnOffset = FindVisualChild<ScrollViewer>(_searchResults)?.VerticalOffset;
        _readerClickWatch = Stopwatch.StartNew();
        Navigate("reader");
        await _readerController.OpenHitAsync(item.Hit, _searchController.State.Filter.Query,
            _searchController.State.Filter.SearchMode, _lifetime.Token);
    }

    private void ReturnToSearch()
    {
        Navigate("search");
        AfterRender(() =>
        {
            if (_searchResults?.ItemsSource is not IEnumerable<SearchResultItem> items) return;
            var selected = items.FirstOrDefault(item => item.Hit.DocumentId == _searchReturnDocumentId);
            if (selected is not null) { _searchResults.SelectedItem = selected; _searchResults.ScrollIntoView(selected); }
            if (_searchReturnOffset is double offset) FindVisualChild<ScrollViewer>(_searchResults)?.ChangeView(null, offset, null, true);
        });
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

    private void SearchContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue) return;
        if (args.Item is not SearchResultItem item) return;
        if (args.ItemContainer.ContentTemplateRoot is FrameworkElement root && root.FindName("SnippetText") is TextBlock text)
            ApplyHighlights(text, item.Snippet, _searchController.State.Filter.Query, _searchController.State.Filter.SearchMode, bracketAware: true);
    }

    private static DataTemplate SearchResultTemplate() => (DataTemplate)XamlReader.Load("""
<DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
  <Border Margin="0,0,0,8" Padding="16" CornerRadius="10" Background="{ThemeResource CardBackgroundFillColorDefaultBrush}" BorderBrush="{ThemeResource CardStrokeColorDefaultBrush}" BorderThickness="1">
    <StackPanel Spacing="7">
      <TextBlock Text="{Binding Title}" FontSize="17" FontWeight="SemiBold" TextTrimming="CharacterEllipsis"/>
      <TextBlock Text="{Binding Meta}" Opacity="0.68" FontSize="12"/>
      <TextBlock x:Name="SnippetText" Text="{Binding Snippet}" TextWrapping="Wrap" MaxLines="4"/>
    </StackPanel>
  </Border>
</DataTemplate>
""");

    private static ItemsPanelTemplate VirtualizedItemsPanel() => (ItemsPanelTemplate)XamlReader.Load("""
<ItemsPanelTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
  <ItemsStackPanel CacheLength="2"/>
</ItemsPanelTemplate>
""");

    private static void ApplyHighlights(TextBlock text, string value, string query, LibrarySearchMode mode, bool bracketAware,
        ConversationBlockHighlight? evidence = null)
    {
        text.TextHighlighters.Clear();
        var ranges = new List<HighlightRange>();
        if (bracketAware)
        {
            var cursor = 0;
            while (cursor < value.Length)
            {
                var open = value.IndexOf('【', cursor); var close = open < 0 ? -1 : value.IndexOf('】', open + 1);
                if (open < 0 || close < 0) break;
                if (close > open + 1) ranges.Add(new HighlightRange(open + 1, close - open - 1));
                cursor = close + 1;
            }
        }
        if (ranges.Count == 0) ranges.AddRange(LexicalHighlighting.Find(value, query, mode));
        if (evidence is { Start: >= 0, Length: > 0 } && evidence.Start <= value.Length - evidence.Length)
        {
            var end = evidence.Start + evidence.Length;
            ranges.RemoveAll(range => range.Start < end && range.Start + range.Length > evidence.Start);
            ranges.Add(new HighlightRange(evidence.Start, evidence.Length));
        }
        if (ranges.Count == 0) return;
        var highlighter = new TextHighlighter
        {
            Background = new SolidColorBrush(Colors.Gold),
            Foreground = new SolidColorBrush(Colors.Black)
        };
        foreach (var range in ranges) highlighter.Ranges.Add(new TextRange { StartIndex = range.Start, Length = range.Length });
        text.TextHighlighters.Add(highlighter);
    }

    private static HashSet<string> SelectedFacetKeys(StackPanel? panel) => panel?.Children.OfType<CheckBox>()
        .Where(check => check.IsChecked == true && check.Tag is string).Select(check => (string)check.Tag).ToHashSet(StringComparer.OrdinalIgnoreCase)
        ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private void CaptureFacetDraft()
    {
        if (!_facetDraftInitialized && _sourceFacets?.Children.OfType<CheckBox>().Any() != true &&
            _projectFacets?.Children.OfType<CheckBox>().Any() != true) return;
        _facetDraft.ReplaceSources(SelectedFacetKeys(_sourceFacets));
        _facetDraft.ReplaceProjects(SelectedFacetKeys(_projectFacets));
        _facetDraftInitialized = true;
    }
    private static void SetFacetChecks(StackPanel? panel, IReadOnlySet<string> selected)
    { if (panel is not null) foreach (var check in panel.Children.OfType<CheckBox>()) check.IsChecked = check.Tag is string key && selected.Contains(key); }
    private static void UpdateFacets(StackPanel panel, IReadOnlyList<FacetValue> facets)
    {
        panel.Children.Clear();
        foreach (var facet in facets)
        {
            panel.Children.Add(new CheckBox
            { Content = facet.Count > 0 ? $"{facet.DisplayName} ({facet.Count:N0})" : facet.DisplayName, Tag = facet.Key, IsChecked = facet.Selected });
        }
        if (facets.Count == 0) panel.Children.Add(new TextBlock { Text = "当前无可用项", Opacity = 0.6, FontSize = 12 });
    }
    private static DateOnly? ToDate(DateTimeOffset? value) => value is null ? null : DateOnly.FromDateTime(value.Value.LocalDateTime);
    private static string TypeText(LibraryContentType type) => type switch { LibraryContentType.Conversation => "对话", LibraryContentType.LongTermMemory => "长期记忆", LibraryContentType.ProjectRecord => "项目记录", LibraryContentType.Timeline => "时间线", _ => "馆藏" };
    private static string ProjectText(string project) => LibraryEvidencePresentation.Project(project);
    private static string CodeSuffix(string? code) => code is null ? "" : $" 技术代码：{code}";
}
