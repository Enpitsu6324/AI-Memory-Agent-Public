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
        back.Click += (_, _) => Navigate("search");
        _previousMatch = new AppBarButton { Label = "上一个命中", Icon = new SymbolIcon(Symbol.Previous), IsEnabled = false };
        _nextMatch = new AppBarButton { Label = "下一个命中", Icon = new SymbolIcon(Symbol.Next), IsEnabled = false };
        _previousMatch.Click += async (_, _) => await NavigateMatchAsync(ConversationMatchDirection.Previous);
        _nextMatch.Click += async (_, _) => await NavigateMatchAsync(ConversationMatchDirection.Next);
        commands.PrimaryCommands.Add(back); commands.PrimaryCommands.Add(_previousMatch); commands.PrimaryCommands.Add(_nextMatch);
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
        _recordBody = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 15, LineHeight = 24 };
        _recordScroll = new ScrollViewer { Content = Card(_recordBody), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed };
        content.Children.Add(_conversationMessages); content.Children.Add(_recordScroll);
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

    private void RenderReaderState(ReaderPresentationState state)
    {
        if (_readerRoot is null) return;
        _readerBusy!.IsActive = state.IsBusy;
        if (state.ErrorZhCn is not null) ShowNotice("阅读失败", state.ErrorZhCn + CodeSuffix(state.ErrorCode), InfoBarSeverity.Warning);
        if (state.Kind == ReaderPresentationKind.Conversation && state.Conversation is not null)
        {
            var view = state.Conversation;
            _readerTitle!.Text = view.Title;
            _readerMeta!.Text = $"{SourceText(view.Source)} · {ProjectText(view.Project)} · {view.FirstSeenUtc.ToLocalTime():yyyy-MM-dd} — {view.LastSeenUtc.ToLocalTime():yyyy-MM-dd}";
            _readerWindowStatus!.Text = $"窗口显示 {view.Messages.Count:N0} / {view.TotalMessages:N0} 条" +
                (view.HasEarlierMessages ? " · 前方仍有内容" : "") + (view.HasLaterMessages ? " · 后方仍有内容" : "") +
                (state.ActionToReady > TimeSpan.Zero ? $" · 后端 {state.ActionToReady.TotalMilliseconds:F0} ms" : "");
            var items = view.Messages.Select(message => new ConversationMessageItem(message,
                message.Role == LibraryRole.User ? "用户" : "助手", message.OccurredUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                message.Body, message.MessageId == state.FocusMessageId ? "当前命中" : message.IsMatch ? "匹配" : "")).ToArray();
            _conversationMessages!.ItemsSource = items;
            _conversationMessages.Visibility = Visibility.Visible; _recordScroll!.Visibility = Visibility.Collapsed;
            var hasQuery = !string.IsNullOrWhiteSpace(state.Query);
            _previousMatch!.IsEnabled = hasQuery && !state.IsBusy; _nextMatch!.IsEnabled = hasQuery && !state.IsBusy;
            var focus = items.FirstOrDefault(item => item.Message.MessageId == state.FocusMessageId);
            _ = AfterRenderAsync(() =>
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
            _readerMeta!.Text = $"{TypeText(record.ContentType)} · {SourceText(record.Source)} · {ProjectText(record.Project)} · {record.OccurredUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
            _readerWindowStatus!.Text = record.MemoryStatus is null ? "馆藏详情" : $"状态：{record.MemoryStatus}";
            _recordBody!.Text = record.Body;
            ApplyHighlights(_recordBody, record.Body, state.Query, state.SearchMode, bracketAware: false);
            _recordScroll!.Visibility = Visibility.Visible; _conversationMessages!.Visibility = Visibility.Collapsed;
            _previousMatch!.IsEnabled = false; _nextMatch!.IsEnabled = false;
            _ = AfterRenderAsync(CompleteReaderMetric);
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
            ApplyHighlights(body, item.Body, _readerController.State.Query, _readerController.State.SearchMode, bracketAware: false);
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
    </StackPanel>
  </Border>
</DataTemplate>
""");
}