using System.Diagnostics;
using AIMemoryAgent.Access;
using AIMemoryAgent.Presentation;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace AIMemoryAgent.WinUI;

public sealed partial class MainWindow
{
    private Grid? _readerRoot;
    private TextBlock? _readerTitle;
    private TextBlock? _readerMeta;
    private TextBlock? _readerWindowStatus;
    private ProgressRing? _readerBusy;
    private ListView? _conversationMessages;
    private ScrollViewer? _recordScroll;
    private TextBlock? _recordBody;
    private TextBlock? _recordEvidence;
    private TextBlock? _vaultSource;
    private StackPanel? _memoryConflict;
    private ComboBox? _conflictChoices;
    private Button? _mergeConflict;
    private Expander? _relatedExpander;
    private ListView? _relatedMemories;
    private AppBarButton? _openRecordSource;
    private AppBarButton? _returnToRecord;
    private double? _recordReturnOffset;

    private sealed record VaultConflictItem(string ContentHash, string Label);
    private AppBarButton? _earlierMessages;
    private AppBarButton? _laterMessages;
    private AppBarButton? _previousMatch;
    private AppBarButton? _nextMatch;
    private Stopwatch? _readerClickWatch;
    private readonly UiLatencySeries _readerUiLatency = new();

    private FrameworkElement BuildReaderPage()
    {
        _readerRoot = new Grid { Padding = new Thickness(22, 8, 22, 20), RowSpacing = 10 };
        _readerRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _readerRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _readerRoot.RowDefinitions.Add(new RowDefinition());

        var commands = new CommandBar { DefaultLabelPosition = CommandBarDefaultLabelPosition.Right };
        var back = new AppBarButton { Label = "返回馆藏", Icon = new SymbolIcon(Symbol.Back) };
        back.Click += (_, _) => ReturnToSearch();
        _openRecordSource = new AppBarButton { Label = "打开来源对话", Icon = new SymbolIcon(Symbol.OpenFile), Visibility = Visibility.Collapsed };
        _openRecordSource.Click += async (_, _) =>
        {
            _recordReturnOffset = _recordScroll?.VerticalOffset;
            await _readerController.OpenRecordSourceAsync(_lifetime.Token);
        };
        _returnToRecord = new AppBarButton { Label = "返回馆藏详情", Icon = new SymbolIcon(Symbol.Back), Visibility = Visibility.Collapsed };
        _returnToRecord.Click += (_, _) =>
        {
            if (!_readerController.ReturnToRecord()) return;
            AfterRender(() => { if (_recordReturnOffset is double offset) _recordScroll?.ChangeView(null, offset, null, true); });
        };
        _earlierMessages = new AppBarButton { Label = "更早消息", IsEnabled = false };
        _laterMessages = new AppBarButton { Label = "更晚消息", IsEnabled = false };
        _earlierMessages.Click += async (_, _) => await NavigateWindowAsync(ConversationWindowDirection.Earlier);
        _laterMessages.Click += async (_, _) => await NavigateWindowAsync(ConversationWindowDirection.Later);
        _previousMatch = new AppBarButton { Label = "上一个命中", Icon = new SymbolIcon(Symbol.Previous), IsEnabled = false };
        _nextMatch = new AppBarButton { Label = "下一个命中", Icon = new SymbolIcon(Symbol.Next), IsEnabled = false };
        _previousMatch.Click += async (_, _) => await NavigateMatchAsync(ConversationMatchDirection.Previous);
        _nextMatch.Click += async (_, _) => await NavigateMatchAsync(ConversationMatchDirection.Next);
        commands.PrimaryCommands.Add(back); commands.PrimaryCommands.Add(_openRecordSource); commands.PrimaryCommands.Add(_returnToRecord);
        commands.PrimaryCommands.Add(_earlierMessages); commands.PrimaryCommands.Add(_laterMessages);
        commands.PrimaryCommands.Add(_previousMatch); commands.PrimaryCommands.Add(_nextMatch);
        _readerBusy = new ProgressRing { Width = 22, Height = 22, Margin = new Thickness(12, 0, 0, 0) };
        commands.Content = _readerBusy;
        _readerRoot.Children.Add(commands);

        var header = new StackPanel { Spacing = 4 };
        _readerTitle = new TextBlock { Text = "尚未打开馆藏内容", FontSize = 25, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        _readerMeta = new TextBlock { Opacity = 0.68, TextWrapping = TextWrapping.Wrap };
        _readerWindowStatus = new TextBlock { Opacity = 0.68, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        header.Children.Add(_readerTitle); header.Children.Add(_readerMeta); header.Children.Add(_readerWindowStatus);
        Grid.SetRow(header, 1); _readerRoot.Children.Add(header);

        var content = new Grid();
        _conversationMessages = new ListView
        {
            ItemsPanel = VirtualizedItemsPanel(),
            ItemTemplate = ConversationTemplate(),
            SelectionMode = ListViewSelectionMode.None,
            Visibility = Visibility.Collapsed
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_conversationMessages, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollMode(_conversationMessages, ScrollMode.Enabled);
        _conversationMessages.ContainerContentChanging += ConversationContainerChanging;
        var conversationContent = new Grid { RowSpacing = 8 };
        conversationContent.RowDefinitions.Add(new RowDefinition());
        conversationContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        conversationContent.Children.Add(_conversationMessages);
        _relatedMemories = new ListView
        {
            ItemsPanel = VirtualizedItemsPanel(), ItemTemplate = RelatedMemoryTemplate(), SelectionMode = ListViewSelectionMode.None,
            MaxHeight = 220
        };
        _relatedExpander = new Expander { Header = "关联记忆（仅当前窗口） · 0", Content = _relatedMemories };
        Grid.SetRow(_relatedExpander, 1); conversationContent.Children.Add(_relatedExpander);
        _recordBody = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 15, LineHeight = 24 };
        _recordEvidence = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 12 };
        var recordContent = new StackPanel { Spacing = 12 };
        recordContent.Children.Add(Card(_recordBody));
        _vaultSource = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Visibility = Visibility.Collapsed };
        recordContent.Children.Add(_vaultSource);
        _memoryConflict = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        _conflictChoices = new ComboBox { Header = "有并发修改", PlaceholderText = "选择要保留的修订",
            MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Left, DisplayMemberPath = nameof(VaultConflictItem.Label) };
        _mergeConflict = new Button { Content = "合并所选修订", IsEnabled = false };
        _conflictChoices.SelectionChanged += (_, _) => _mergeConflict.IsEnabled = _conflictChoices.SelectedItem is not null
            && !_readerController.State.IsBusy;
        _mergeConflict.Click += async (_, _) =>
        {
            if (_conflictChoices.SelectedItem is VaultConflictItem choice)
                await _readerController.ResolveMemoryConflictAsync(choice.ContentHash, _lifetime.Token);
        };
        _memoryConflict.Children.Add(_conflictChoices);
        _memoryConflict.Children.Add(_mergeConflict);
        recordContent.Children.Add(_memoryConflict);
        recordContent.Children.Add(new Expander { Header = "高级来源信息", Content = Card(_recordEvidence) });
        _recordScroll = new ScrollViewer { Content = recordContent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed };
        content.Children.Add(conversationContent); content.Children.Add(_recordScroll);
        Grid.SetRow(content, 2); _readerRoot.Children.Add(content);
        RenderReaderState(_readerController.State);
        return _readerRoot;
    }

    private async Task NavigateMatchAsync(ConversationMatchDirection direction)
    {
        _readerClickWatch = Stopwatch.StartNew();
        var found = await _readerController.NavigateMatchAsync(direction, _lifetime.Token);
        if (!found) ShowNotice("没有更多命中", direction == ConversationMatchDirection.Next ? "已经到达最后一个命中。" : "已经到达第一个命中。");
    }

    private async Task NavigateWindowAsync(ConversationWindowDirection direction)
    {
        _readerClickWatch = Stopwatch.StartNew();
        var moved = await _readerController.NavigateWindowAsync(direction, _lifetime.Token);
        if (!moved) ShowNotice("没有更多上下文", direction == ConversationWindowDirection.Later ? "已经到达对话末尾。" : "已经到达对话开头。");
    }

    private void RenderReaderState(ReaderPresentationState state)
    {
        if (_readerRoot is null) return;
        _readerBusy!.IsActive = state.IsBusy;
        if (state.ErrorZhCn is not null) ShowNotice("阅读失败", state.ErrorZhCn + CodeSuffix(state.ErrorCode), InfoBarSeverity.Warning);
        if (state.Kind == ReaderPresentationKind.Conversation && state.Conversation is not null)
        {
            var view = state.Conversation;
            _readerTitle!.Text = view.Title;
            _readerMeta!.Text = $"{SourceLabels.DisplayName(view.Source)} · {ProjectText(view.Project)} · {view.FirstSeenUtc.ToLocalTime():yyyy-MM-dd} — {view.LastSeenUtc.ToLocalTime():yyyy-MM-dd}";
            _readerWindowStatus!.Text = $"窗口显示 {view.Messages.Count:N0} / {view.TotalMessages:N0} 条" +
                (view.HasEarlierMessages ? " · 前方仍有内容" : "") + (view.HasLaterMessages ? " · 后方仍有内容" : "") +
                (state.ActionToReady > TimeSpan.Zero ? $" · 后端 {state.ActionToReady.TotalMilliseconds:F0} ms" : "");
            var items = view.Messages.Select(message => new ConversationMessageItem(message,
                message.Role == LibraryRole.User ? "用户" : "助手", message.OccurredUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                message.Body, message.BlockHighlight is not null ? "当前证据块"
                    : message.MessageId == state.FocusMessageId ? message.IsMatch ? "当前命中" : "当前阅读位置" : message.IsMatch ? "匹配" : "",
                LibraryEvidencePresentation.Message(message))).ToArray();
            _conversationMessages!.ItemsSource = items;
            _conversationMessages.Visibility = Visibility.Visible; _recordScroll!.Visibility = Visibility.Collapsed;
            var related = LibraryEvidencePresentation.Related(view.RelatedMemories).Select(item => new RelatedMemoryItem(
                item.TypesZhCn, item.Statement, item.StatusZhCn, item.OccurredUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))).ToArray();
            _relatedMemories!.ItemsSource = related;
            _relatedExpander!.Header = $"关联记忆（仅当前窗口） · {related.Length:N0}";
            _relatedExpander.Visibility = Visibility.Visible;
            _openRecordSource!.Visibility = Visibility.Collapsed;
            _returnToRecord!.Visibility = state.ReturnRecord is null ? Visibility.Collapsed : Visibility.Visible;
            var hasQuery = !string.IsNullOrWhiteSpace(state.Query);
            _earlierMessages!.IsEnabled = view.HasEarlierMessages && !state.IsBusy;
            _laterMessages!.IsEnabled = view.HasLaterMessages && !state.IsBusy;
            _previousMatch!.IsEnabled = hasQuery && !state.IsBusy; _nextMatch!.IsEnabled = hasQuery && !state.IsBusy;
            var focus = items.FirstOrDefault(item => item.Message.MessageId == state.FocusMessageId);
            AfterRender(() =>
            {
                if (focus is not null)
                {
                    _conversationMessages.ScrollIntoView(focus, ScrollIntoViewAlignment.Leading);
                    _conversationMessages.UpdateLayout();
                    _conversationMessages.ScrollIntoView(focus, ScrollIntoViewAlignment.Leading);
                }
                CompleteReaderMetric();
            });
        }
        else if (state.Kind == ReaderPresentationKind.Record && state.Record is not null)
        {
            var record = state.Record;
            _readerTitle!.Text = record.Title;
            _readerMeta!.Text = $"{TypeText(record.ContentType)} · {SourceLabels.DisplayName(record.Source)} · {ProjectText(record.Project)} · {record.OccurredUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
            _readerWindowStatus!.Text = record.MemoryStatus is null ? "馆藏详情" : $"状态：{LibraryEvidencePresentation.Status(record.MemoryStatus)}";
            _recordBody!.Text = record.Body;
            _recordEvidence!.Text = LibraryEvidencePresentation.Record(record);
            var source = record.VaultSource;
            _vaultSource!.Visibility = source is { IsRemote: true } ? Visibility.Visible : Visibility.Collapsed;
            if (source is { IsRemote: true })
                _vaultSource.Text = string.Join("\n", new[] { source.Label, source.Title, source.Excerpt }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
            _memoryConflict!.Visibility = record.ConflictChoices is { Count: > 1 } ? Visibility.Visible : Visibility.Collapsed;
            _conflictChoices!.IsEnabled = !state.IsBusy;
            _mergeConflict!.IsEnabled = !state.IsBusy && _conflictChoices.SelectedItem is not null;
            if (!state.IsBusy)
                _conflictChoices.ItemsSource = record.ConflictChoices?.Select(choice => new VaultConflictItem(
                    choice.ContentHash, $"{LibraryEvidencePresentation.Status(choice.Status)} · {choice.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {choice.MachineId[..8]}\n{choice.Statement}")).ToArray();
            ApplyHighlights(_recordBody, record.Body, state.Query, state.SearchMode, bracketAware: false);
            _recordScroll!.Visibility = Visibility.Visible; _conversationMessages!.Visibility = Visibility.Collapsed;
            _relatedExpander!.Visibility = Visibility.Collapsed;
            _openRecordSource!.Visibility = Visibility.Visible;
            _openRecordSource.IsEnabled = !state.IsBusy && (source?.IsRemote == true
                || !string.IsNullOrWhiteSpace(record.ConversationId) && !string.IsNullOrWhiteSpace(record.FocusMessageId));
            _returnToRecord!.Visibility = Visibility.Collapsed;
            _earlierMessages!.IsEnabled = false; _laterMessages!.IsEnabled = false;
            _previousMatch!.IsEnabled = false; _nextMatch!.IsEnabled = false;
            AfterRender(CompleteReaderMetric);
        }
    }

    private void CompleteReaderMetric()
    {
        if (_readerClickWatch is null) return;
        _readerClickWatch.Stop(); _readerUiLatency.Add(_readerClickWatch.Elapsed);
        _readerWindowStatus!.Text += $" · 界面可读 {_readerClickWatch.Elapsed.TotalMilliseconds:F0} ms · p95 {_readerUiLatency.Percentile95Milliseconds:F0} ms";
        _readerClickWatch = null;
    }

    private void ConversationContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not ConversationMessageItem item) return;
        if (args.ItemContainer.ContentTemplateRoot is FrameworkElement root && root.FindName("MessageBody") is TextBlock body)
            ApplyHighlights(body, item.Body, _readerController.State.Query, _readerController.State.SearchMode,
                bracketAware: false, item.Message.BlockHighlight);
    }

    private static DataTemplate ConversationTemplate() => (DataTemplate)XamlReader.Load("""
<DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
  <Border Margin="0,0,0,10" Padding="16" CornerRadius="10" Background="{ThemeResource CardBackgroundFillColorDefaultBrush}" BorderBrush="{ThemeResource CardStrokeColorDefaultBrush}" BorderThickness="1">
    <StackPanel Spacing="8">
      <Grid ColumnSpacing="10">
        <Grid.ColumnDefinitions><ColumnDefinition Width="Auto"/><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
        <TextBlock Text="{Binding RoleZhCn}" FontWeight="SemiBold"/>
        <TextBlock Grid.Column="1" Text="{Binding TimeZhCn}" Opacity="0.62" FontSize="12"/>
        <TextBlock Grid.Column="2" Text="{Binding FocusZhCn}" Foreground="{ThemeResource AccentTextFillColorPrimaryBrush}" FontWeight="SemiBold"/>
      </Grid>
      <TextBlock x:Name="MessageBody" Text="{Binding Body}" TextWrapping="Wrap" IsTextSelectionEnabled="True" FontSize="14" LineHeight="22"/>
      <Expander Header="消息来源信息">
        <TextBlock Text="{Binding EvidenceZhCn}" TextWrapping="Wrap" IsTextSelectionEnabled="True" FontSize="11" Opacity="0.72"/>
      </Expander>
    </StackPanel>
  </Border>
</DataTemplate>
""");

    private static DataTemplate RelatedMemoryTemplate() => (DataTemplate)XamlReader.Load("""
<DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
  <Border Margin="0,0,0,6" Padding="10" CornerRadius="8" Background="{ThemeResource CardBackgroundFillColorDefaultBrush}">
    <StackPanel Spacing="4">
      <TextBlock Text="{Binding TypesZhCn}" FontWeight="SemiBold"/>
      <TextBlock Text="{Binding Statement}" TextWrapping="Wrap" IsTextSelectionEnabled="True"/>
      <TextBlock Text="{Binding StatusZhCn}" Opacity="0.72" FontSize="12"/>
      <TextBlock Text="{Binding TimeZhCn}" Opacity="0.62" FontSize="11"/>
    </StackPanel>
  </Border>
</DataTemplate>
""");
}
