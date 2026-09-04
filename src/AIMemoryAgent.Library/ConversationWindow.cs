using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AIMemoryAgent.Access;

namespace AIMemoryAgent.Library;

public sealed class ConversationWindow : Window
{
    private readonly IAIMemoryLibraryGateway _gateway;
    private readonly string _query;
    private readonly LibrarySearchMode _mode;
    private ConversationView _view;
    private readonly ListBox _messages = new() { Background=Brushes.Transparent, BorderThickness=new Thickness(0), HorizontalContentAlignment=HorizontalAlignment.Stretch, Focusable=true };
    private readonly TextBlock _counter = new() { Foreground=Brushes.DimGray, VerticalAlignment=VerticalAlignment.Center, Margin=new Thickness(8,0,8,0) };
    private readonly TextBlock _navigationStatus = new() { Foreground=Brushes.DimGray, VerticalAlignment=VerticalAlignment.Center, Margin=new Thickness(8,0,8,0) };
    private CancellationTokenSource? _loading;
    internal event EventHandler? ReaderReady;

    public ConversationWindow(IAIMemoryLibraryGateway gateway, ConversationView view, string query, LibrarySearchMode mode)
    {
        _gateway=gateway; _view=view; _query=query; _mode=mode;
        Title="阅读对话 · AI 记忆馆"; Width=980; Height=780; MinWidth=720; MinHeight=520;
        Background=LibraryTheme.Paper; WindowStartupLocation=WindowStartupLocation.CenterOwner; FontFamily=new FontFamily("Microsoft YaHei UI");
        Content=Build();
        Loaded += async (_,_) => { await RenderAndFocusAsync(); _messages.Focus(); ReaderReady?.Invoke(this, EventArgs.Empty); };
        Closed += (_,_) => _loading?.Cancel();
    }

    private UIElement Build()
    {
        var root=new DockPanel();
        var header=new Border { Background=LibraryTheme.Ink, Padding=new Thickness(24,16,24,16), Child=new TextBlock { Text=_view.Title, Foreground=Brushes.White, FontSize=21, FontWeight=FontWeights.SemiBold, TextTrimming=TextTrimming.CharacterEllipsis } };
        DockPanel.SetDock(header,Dock.Top); root.Children.Add(header);
        var tools=new WrapPanel { Margin=new Thickness(18,7,18,7) };
        var earlier=LibraryTheme.Button("更早消息"); earlier.Click += async (_,_) => await ShiftWindowAsync(-1);
        var later=LibraryTheme.Button("更晚消息"); later.Click += async (_,_) => await ShiftWindowAsync(1);
        var previous=LibraryTheme.Button("上一个匹配"); previous.Click += async (_,_) => await MoveMatchAsync(ConversationMatchDirection.Previous);
        var next=LibraryTheme.Button("下一个匹配"); next.Click += async (_,_) => await MoveMatchAsync(ConversationMatchDirection.Next);
        var close=LibraryTheme.Button("返回检索结果",true); close.Click += (_,_) => Close();
        tools.Children.Add(earlier); tools.Children.Add(later); tools.Children.Add(previous); tools.Children.Add(next); tools.Children.Add(_counter); tools.Children.Add(_navigationStatus); tools.Children.Add(close);
        DockPanel.SetDock(tools,Dock.Top); root.Children.Add(tools);
        VirtualizingPanel.SetIsVirtualizing(_messages,true);
        VirtualizingPanel.SetVirtualizationMode(_messages,VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(_messages,true);
        ScrollViewer.SetPanningMode(_messages,PanningMode.VerticalOnly);
        _messages.Margin=new Thickness(24);
        _messages.AddHandler(UIElement.PreviewMouseWheelEvent,new MouseWheelEventHandler(RouteMouseWheel),true);
        root.Children.Add(_messages);
        return root;
    }

    private async Task RenderAndFocusAsync()
    {
        _messages.Items.Clear();
        foreach(var message in _view.Messages.OrderBy(item=>item.Sequence))
        {
            var panel=new StackPanel();
            panel.Children.Add(new TextBlock { Text=(message.Role==LibraryRole.User ? "我" : "AI")+$" · {message.OccurredUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}", FontWeight=FontWeights.SemiBold, Foreground=LibraryTheme.Blue });
            panel.Children.Add(Highlight(message.Body));
            var card=LibraryTheme.Card(panel,new Thickness(message.Role==LibraryRole.User ? 70 : 0,0,message.Role==LibraryRole.User ? 0 : 70,12));
            card.Background=message.IsFocus ? new SolidColorBrush(Color.FromRgb(255,225,118)) : message.Role==LibraryRole.User ? LibraryTheme.PaleBlue : Brushes.White;
            card.BorderBrush=message.IsFocus ? LibraryTheme.Gold : LibraryTheme.Line;
            card.BorderThickness=new Thickness(message.IsFocus ? 3 : 1);
            card.Tag=message.MessageId;
            _messages.Items.Add(card);
        }
        var first=_view.Messages.FirstOrDefault()?.Sequence ?? 0; var last=_view.Messages.LastOrDefault()?.Sequence ?? 0;
        _counter.Text=$"显示 {first}–{last} / {_view.TotalMessages:N0} 条";
        await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Loaded);
        var focus=_messages.Items.OfType<FrameworkElement>().FirstOrDefault(item=>Equals(item.Tag,_view.FocusMessageId))
            ?? _messages.Items.OfType<FrameworkElement>().FirstOrDefault();
        if(focus is null) return;
        _messages.SelectedItem=focus;
        _messages.ScrollIntoView(focus);
        await Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ContextIdle);
        if(_messages.ItemContainerGenerator.ContainerFromItem(focus) is ListBoxItem container) container.BringIntoView();
    }

    private async Task MoveMatchAsync(ConversationMatchDirection direction)
    {
        var current=_view.FocusMessageId ?? _view.Messages.FirstOrDefault(message=>message.IsMatch)?.MessageId;
        if(string.IsNullOrWhiteSpace(current) || string.IsNullOrWhiteSpace(_query)){_navigationStatus.Text="当前没有可导航的匹配";return;}
        var cancellation=ReplaceLoading();
        var uiWatch=Stopwatch.StartNew();
        try
        {
            _navigationStatus.Text="正在查找匹配…";
            var match=await _gateway.FindConversationMatchAsync(new ConversationMatchRequest(_view.ConversationId,current,_query,_mode,direction),cancellation.Token);
            if(match is null){_navigationStatus.Text=direction==ConversationMatchDirection.Next ? "已到最后一个匹配" : "已到第一个匹配";return;}
            _view=await _gateway.OpenConversationAsync(new ConversationRequest(_view.ConversationId,match.MessageId,_query,_mode,match.Sequence,61),cancellation.Token);
            await RenderAndFocusAsync();
            uiWatch.Stop();
            _navigationStatus.Text=$"已定位第 {match.Sequence:N0} 条消息 · 界面可用 {uiWatch.Elapsed.TotalMilliseconds:N0} 毫秒";
        }
        catch(OperationCanceledException){}
    }

    private async Task ShiftWindowAsync(int direction)
    {
        if((direction<0 && !_view.HasEarlierMessages)||(direction>0 && !_view.HasLaterMessages)) return;
        var anchor=direction<0 ? _view.Messages.First().Sequence-30 : _view.Messages.Last().Sequence+30;
        var cancellation=ReplaceLoading();
        try
        {
            _view=await _gateway.OpenConversationAsync(new ConversationRequest(_view.ConversationId,null,_query,_mode,anchor,61),cancellation.Token);
            await RenderAndFocusAsync();
        }
        catch(OperationCanceledException){}
    }

    private CancellationTokenSource ReplaceLoading()
    {
        var next=new CancellationTokenSource();
        var old=Interlocked.Exchange(ref _loading,next); old?.Cancel(); old?.Dispose();
        return next;
    }

    private void RouteMouseWheel(object sender,MouseWheelEventArgs e)
    {
        var viewer=FindVisualChild<ScrollViewer>(_messages);
        if(viewer is null) return;
        var steps=Math.Max(1,Math.Abs(e.Delta)/120)*3;
        for(var index=0;index<steps;index++)
        {
            if(e.Delta>0) viewer.LineUp(); else viewer.LineDown();
        }
        e.Handled=true;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T:DependencyObject
    {
        for(var index=0;index<VisualTreeHelper.GetChildrenCount(parent);index++)
        {
            var child=VisualTreeHelper.GetChild(parent,index);
            if(child is T match) return match;
            var nested=FindVisualChild<T>(child); if(nested is not null) return nested;
        }
        return null;
    }

    private TextBlock Highlight(string text)
    {
        var block=new TextBlock { TextWrapping=TextWrapping.Wrap, Foreground=LibraryTheme.Ink, FontSize=14, LineHeight=22, Margin=new Thickness(0,7,0,0) };
        var terms=_mode==LibrarySearchMode.Exact ? new[]{_query.Trim()} : _query.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        var ranges=new List<(int Start,int Length)>();
        foreach(var term in terms.Where(item=>item.Length>0))
            for(var at=text.IndexOf(term,StringComparison.OrdinalIgnoreCase);at>=0;at=text.IndexOf(term,at+Math.Max(1,term.Length),StringComparison.OrdinalIgnoreCase)) ranges.Add((at,term.Length));
        var merged=ranges.OrderBy(item=>item.Start).Aggregate(new List<(int Start,int End)>(),(list,item)=>{if(list.Count==0||item.Start>list[^1].End)list.Add((item.Start,item.Start+item.Length));else list[^1]=(list[^1].Start,Math.Max(list[^1].End,item.Start+item.Length));return list;});
        var cursor=0; foreach(var range in merged){if(range.Start>cursor)block.Inlines.Add(new Run(text[cursor..range.Start]));block.Inlines.Add(new Run(text[range.Start..range.End]){Background=new SolidColorBrush(Color.FromRgb(255,225,118)),FontWeight=FontWeights.Bold});cursor=range.End;} if(cursor<text.Length)block.Inlines.Add(new Run(text[cursor..]));
        return block;
    }
}
