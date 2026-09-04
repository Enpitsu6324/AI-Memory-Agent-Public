using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AIMemoryAgent.Access;

namespace AIMemoryAgent.Library;

public sealed class RecordDetailWindow : Window
{
    public RecordDetailWindow(IAIMemoryLibraryGateway gateway, LibraryRecordView record, string query, LibrarySearchMode mode)
    {
        Title = (record.ContentType == LibraryContentType.Timeline ? "时间线" : "长期记忆") + " · AI 记忆馆";
        Width=820; Height=640; MinWidth=600; MinHeight=420; Background=LibraryTheme.Paper; WindowStartupLocation=WindowStartupLocation.CenterOwner; FontFamily=new FontFamily("Microsoft YaHei UI");
        var root=new DockPanel();
        var header=new StackPanel { Margin=new Thickness(28,24,28,12) };
        header.Children.Add(LibraryTheme.Heading(record.Title));
        header.Children.Add(new TextBlock { Text=$"{record.OccurredUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {SourceText(record.Source)} · {(record.Project=="none" ? "未分类" : record.Project)}", Foreground=Brushes.DimGray });
        DockPanel.SetDock(header,Dock.Top); root.Children.Add(header);
        var footer=new WrapPanel { Margin=new Thickness(28,8,28,20) };
        if (record.ConversationId is not null) { var open=LibraryTheme.Button("打开来源对话",true); open.Click += async (_,_) => { try { var view=await gateway.OpenConversationAsync(new ConversationRequest(record.ConversationId,record.FocusMessageId,query,mode)); new ConversationWindow(gateway,view,query,mode){Owner=this}.ShowDialog(); } catch(Exception e) { MessageBox.Show(this,e.Message,"无法打开来源",MessageBoxButton.OK,MessageBoxImage.Warning); } }; footer.Children.Add(open); }
        var close=LibraryTheme.Button("关闭"); close.Click += (_,_)=>Close(); footer.Children.Add(close); DockPanel.SetDock(footer,Dock.Bottom); root.Children.Add(footer);
        var body=new StackPanel { Margin=new Thickness(28,8,28,20) };
        body.Children.Add(LibraryTheme.Card(new TextBlock { Text=record.Body, TextWrapping=TextWrapping.Wrap, FontSize=15, LineHeight=24, Foreground=LibraryTheme.Ink }));
        var provenance=new Expander { Header="高级来源信息", Margin=new Thickness(0,12,0,0), Content=new TextBlock { Text=$"Document-ID: {record.DocumentId}\nMemory-ID: {record.MemoryId}\n完整性哈希: {record.SourceHash}\n原始证据引用:\n{string.Join("\n",record.RawReferences)}", TextWrapping=TextWrapping.Wrap, FontFamily=new FontFamily("Consolas"), FontSize=11 } };
        body.Children.Add(provenance); root.Children.Add(new ScrollViewer { Content=body, VerticalScrollBarVisibility=ScrollBarVisibility.Auto }); Content=root;
    }
    private static string SourceText(string source) => source.Contains("work",StringComparison.OrdinalIgnoreCase) ? "Work" : source.Contains("chatgpt",StringComparison.OrdinalIgnoreCase) ? "ChatGPT" : source=="unknown" ? "来源未知" : source;
}