using AIMemoryAgent.Access;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AIMemoryAgent.WinUI;

public sealed partial class MainWindow
{
    private sealed record ReviewGroupItem(CandidateGroupView Group, string Label);
    private sealed record ReviewCandidateItem(CandidateItemView Item, string Label);

    private const string AllSources = "全部来源";
    private TextBlock? _reviewSummary;
    private ComboBox? _reviewSource;
    private ListView? _reviewGroups;
    private ListView? _reviewCandidates;
    private TextBlock? _reviewCandidateTitle;
    private Button? _reviewUndo;
    private ProgressBar? _reviewProgress;
    private TextBlock? _reviewProgressText;
    private Button? _reviewCancel;
    private readonly List<Control> _reviewActions = [];
    private IReadOnlyList<CandidateGroupView> _reviewAllGroups = [];
    private CancellationTokenSource? _reviewWork;

    private FrameworkElement BuildReviewPage()
    {
        var page = new Grid { RowSpacing = 12, Padding = new Thickness(24, 12, 24, 20) };
        page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        page.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        page.RowDefinitions.Add(new RowDefinition());

        var top = new StackPanel { Spacing = 8 };
        _reviewSummary = ModelText("正在读取候选记忆。");
        top.Children.Add(_reviewSummary);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var refresh = ReviewButton("刷新", async () => await RefreshReviewAsync());
        _reviewUndo = ReviewButton("撤销最近一次", UndoReviewAsync);
        var estimate = ReviewButton("测算合并费用", EstimateMergeAsync);
        var merge = ReviewButton("合并精简所选对话", MergeSelectedAsync);
        tools.Children.Add(refresh); tools.Children.Add(_reviewUndo); tools.Children.Add(estimate); tools.Children.Add(merge);
        top.Children.Add(tools);
        top.Children.Add(ModelText("合并精简会把所选对话里同一件事的过程记录合并成少量结论，并删掉构建号、帧时间等施工细节。只改动没有人工修订的候选，费用计入本月账本。未选对话时，测算按候选最多的 15 个对话计算，不发送请求。"));
        page.Children.Add(Card(top));

        var progressRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Visibility = Visibility.Collapsed };
        _reviewProgress = new ProgressBar { Width = 320, VerticalAlignment = VerticalAlignment.Center };
        _reviewProgressText = ModelText("");
        _reviewCancel = new Button { Content = "取消" };
        _reviewCancel.Click += (_, _) => { _reviewWork?.Cancel(); _reviewCancel.IsEnabled = false; };
        progressRow.Children.Add(_reviewProgress); progressRow.Children.Add(_reviewProgressText); progressRow.Children.Add(_reviewCancel);
        Grid.SetRow(progressRow, 1);
        page.Children.Add(progressRow);

        var lists = new Grid { ColumnSpacing = 16 };
        lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        Grid.SetRow(lists, 2);
        page.Children.Add(lists);

        var left = new Grid { RowSpacing = 8 };
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition());
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _reviewSource = new ComboBox { Header = "按来源和对话分组", MinWidth = 220 };
        _reviewSource.SelectionChanged += (_, _) => RenderReviewGroups();
        left.Children.Add(_reviewSource);
        _reviewGroups = new ListView { SelectionMode = ListViewSelectionMode.Extended, DisplayMemberPath = nameof(ReviewGroupItem.Label) };
        _reviewGroups.SelectionChanged += async (_, _) => await ShowGroupCandidatesAsync();
        Grid.SetRow(_reviewGroups, 1);
        left.Children.Add(_reviewGroups);
        var groupActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        groupActions.Children.Add(ReviewButton("整组确认", () => ReviewGroupsAsync(CandidateReviewAction.Confirm)));
        groupActions.Children.Add(ReviewButton("整组拒绝", () => ReviewGroupsAsync(CandidateReviewAction.Reject)));
        Grid.SetRow(groupActions, 2);
        left.Children.Add(groupActions);
        lists.Children.Add(left);

        var right = new Grid { RowSpacing = 8 };
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition());
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _reviewCandidateTitle = ModelText("在左侧选择一个对话查看候选。按住 Ctrl 或 Shift 可以多选。");
        right.Children.Add(_reviewCandidateTitle);
        _reviewCandidates = new ListView { SelectionMode = ListViewSelectionMode.Extended, DisplayMemberPath = nameof(ReviewCandidateItem.Label) };
        Grid.SetRow(_reviewCandidates, 1);
        right.Children.Add(_reviewCandidates);
        var itemActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        itemActions.Children.Add(ReviewButton("确认所选", () => ReviewItemsAsync(CandidateReviewAction.Confirm)));
        itemActions.Children.Add(ReviewButton("拒绝所选", () => ReviewItemsAsync(CandidateReviewAction.Reject)));
        itemActions.Children.Add(ReviewButton("编辑陈述", EditSelectedAsync));
        Grid.SetRow(itemActions, 2);
        right.Children.Add(itemActions);
        Grid.SetColumn(right, 1);
        lists.Children.Add(right);
        return page;
    }

    private Button ReviewButton(string text, Func<Task> action)
    {
        var button = new Button { Content = text };
        button.Click += async (_, _) => await action();
        _reviewActions.Add(button);
        return button;
    }

    private async Task RefreshReviewAsync()
    {
        if (_reviewSummary is null) return;
        try
        {
            _reviewAllGroups = await _gateway.GetCandidateGroupsAsync(_lifetime.Token);
            var undo = await _gateway.GetLastReviewUndoAsync(_lifetime.Token);
            _reviewUndo!.Content = undo is null ? "撤销最近一次" : $"撤销：{undo.DescriptionZhCn}";
            _reviewUndo.IsEnabled = undo is not null && _reviewWork is null;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception) { _reviewSummary.Text = "无法读取候选记忆，请检查记忆库目录。"; return; }
        _reviewSummary.Text = $"共有 {_reviewAllGroups.Sum(group => group.Count):N0} 条候选，分布在 {_reviewAllGroups.Count:N0} 个对话里。";
        var selected = _reviewSource!.SelectedItem as string;
        var sources = _reviewAllGroups.Select(group => group.SourceLabel).Distinct().Order().Prepend(AllSources).ToArray();
        _reviewSource.ItemsSource = sources;
        _reviewSource.SelectedItem = selected is not null && sources.Contains(selected) ? selected : AllSources;
        RenderReviewGroups();
    }

    private void RenderReviewGroups()
    {
        if (_reviewGroups is null) return;
        var source = _reviewSource?.SelectedItem as string ?? AllSources;
        _reviewGroups.ItemsSource = _reviewAllGroups.Where(group => source == AllSources || group.SourceLabel == source)
            .Select(group => new ReviewGroupItem(group, $"{group.Title}\n{group.SourceLabel} · {group.Count:N0} 条候选"
                + (group.Mergeable != group.Count ? $"（{group.Count - group.Mergeable:N0} 条有人工修订）" : "")))
            .ToArray();
        _reviewCandidates!.ItemsSource = null;
        _reviewCandidateTitle!.Text = "在左侧选择一个对话查看候选。按住 Ctrl 或 Shift 可以多选。";
    }

    private IReadOnlyList<string> SelectedConversations() =>
        _reviewGroups?.SelectedItems.OfType<ReviewGroupItem>().Select(item => item.Group.ConversationId).ToArray() ?? [];

    private async Task ShowGroupCandidatesAsync()
    {
        var group = _reviewGroups?.SelectedItems.OfType<ReviewGroupItem>().LastOrDefault();
        if (group is null) return;
        try
        {
            var items = await _gateway.GetCandidatesAsync(group.Group.ConversationId, _lifetime.Token);
            if (!ReferenceEquals(_reviewGroups!.SelectedItems.OfType<ReviewGroupItem>().LastOrDefault(), group)) return;
            _reviewCandidateTitle!.Text = $"{group.Group.Title}：{items.Count:N0} 条候选";
            _reviewCandidates!.ItemsSource = items.Select(item => new ReviewCandidateItem(item,
                $"{item.Statement}\n{item.Kind} · {item.Origin}{(item.HasManualRevision ? " · 已人工修改" : "")} · {item.CreatedUtc.ToLocalTime():yyyy-MM-dd}")).ToArray();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { _reviewCandidateTitle!.Text = "无法读取这个对话的候选。"; }
    }

    private Task ReviewGroupsAsync(CandidateReviewAction action)
    {
        var conversations = SelectedConversations();
        if (conversations.Count == 0) { ShowNotice("请先选择对话", "在左侧选择一个或多个对话。"); return Task.CompletedTask; }
        return RunReviewWorkAsync(action == CandidateReviewAction.Confirm ? "正在确认" : "正在拒绝", (progress, token) =>
            _gateway.ReviewCandidatesAsync(new CandidateReviewRequest(action, ConversationIds: conversations), progress, token));
    }

    private Task ReviewItemsAsync(CandidateReviewAction action)
    {
        var ids = _reviewCandidates?.SelectedItems.OfType<ReviewCandidateItem>().Select(item => item.Item.MemoryId).ToArray() ?? [];
        if (ids.Length == 0) { ShowNotice("请先选择候选", "在右侧选择一条或多条候选。"); return Task.CompletedTask; }
        return RunReviewWorkAsync(action == CandidateReviewAction.Confirm ? "正在确认" : "正在拒绝", (progress, token) =>
            _gateway.ReviewCandidatesAsync(new CandidateReviewRequest(action, MemoryIds: ids), progress, token));
    }

    private Task UndoReviewAsync() =>
        RunReviewWorkAsync("正在撤销", (progress, token) => _gateway.UndoLastReviewAsync(progress, token));

    private async Task MergeSelectedAsync()
    {
        var conversations = SelectedConversations();
        if (conversations.Count == 0) { ShowNotice("请先选择对话", "在左侧选择要合并精简的对话。"); return; }
        CandidateMergeEstimate estimate;
        try { estimate = await _gateway.EstimateCandidateMergeAsync(conversations, _lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (Exception) { ShowNotice("无法测算", "请检查模型设置。", InfoBarSeverity.Warning); return; }
        if (estimate.Requests == 0) { ShowNotice("没有可合并的候选", "所选对话里没有两条以上未经人工修订的候选。"); return; }
        var dialog = new ContentDialog
        {
            XamlRoot = _reviewGroups!.XamlRoot,
            Title = "确认合并精简",
            Content = FormatMergeEstimate(estimate) + "\n\n确认后会把这些候选发送给模型整理。",
            PrimaryButtonText = "开始合并",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await RunReviewWorkAsync("正在合并精简", (progress, token) => _gateway.MergeCandidatesAsync(conversations, progress, token));
    }

    private async Task EstimateMergeAsync()
    {
        var conversations = SelectedConversations();
        SetReviewBusy(true, "正在测算（只读，不发送请求）。", indeterminate: true);
        try
        {
            var estimate = await _gateway.EstimateCandidateMergeAsync(conversations.Count == 0 ? null : conversations, _lifetime.Token);
            var lines = estimate.Conversations.Select(item =>
                $"{item.Title}：{item.Candidates:N0} 条，{item.Requests:N0} 次请求，预计 {item.EstimatedCost:F4} 美元");
            var dialog = new ContentDialog
            {
                XamlRoot = _reviewGroups!.XamlRoot,
                Title = conversations.Count == 0 ? "候选最多的 15 个对话" : "所选对话",
                Content = new ScrollViewer
                {
                    MaxHeight = 480,
                    Content = ModelText(FormatMergeEstimate(estimate) + "\n\n" + string.Join("\n", lines))
                },
                CloseButtonText = "关闭"
            };
            SetReviewBusy(false);
            await dialog.ShowAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { ShowNotice("无法测算", "请检查模型设置。", InfoBarSeverity.Warning); }
        finally { SetReviewBusy(false); }
    }

    private static string FormatMergeEstimate(CandidateMergeEstimate estimate) =>
        $"共 {estimate.Conversations.Count:N0} 个对话、{estimate.Conversations.Sum(item => item.Candidates):N0} 条候选，"
        + $"需要 {estimate.Requests:N0} 次请求，输入约 {estimate.InputTokens:N0} 个 token。\n"
        + $"按输出上限计最多预留 {estimate.MaximumCost:F4} 美元；按预计输出 {estimate.EstimatedOutputTokens:N0} 个 token 计，预计花费 {estimate.EstimatedCost:F4} 美元。";

    private async Task EditSelectedAsync()
    {
        var selected = _reviewCandidates?.SelectedItems.OfType<ReviewCandidateItem>().ToArray() ?? [];
        if (selected.Length != 1) { ShowNotice("请选择一条候选", "编辑陈述一次只能改一条。"); return; }
        var box = new TextBox { Text = selected[0].Item.Statement, TextWrapping = TextWrapping.Wrap, AcceptsReturn = false, MinWidth = 480 };
        var dialog = new ContentDialog
        {
            XamlRoot = _reviewCandidates!.XamlRoot,
            Title = "编辑陈述",
            Content = box,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            var result = await _gateway.EditMemoryStatementAsync(selected[0].Item.MemoryId, box.Text, _lifetime.Token);
            ShowNotice(result.TitleZhCn, result.ExplanationZhCn, result.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            await ShowGroupCandidatesAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private async Task RunReviewWorkAsync(string step,
        Func<IProgress<CandidateWorkProgress>, CancellationToken, ValueTask<UserOperationResult>> work)
    {
        if (_reviewWork is not null) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _reviewWork = cancellation;
        SetReviewBusy(true, step + "…", indeterminate: true);
        var progress = new Progress<CandidateWorkProgress>(value =>
        {
            if (_reviewProgress is null) return;
            _reviewProgress.IsIndeterminate = false;
            SetProgress(_reviewProgress, Math.Max(1, value.Total), value.Processed);
            _reviewProgressText!.Text = $"{step}：{value.Processed:N0} / {value.Total:N0}"
                + (value.Spent > 0 ? $"，已花费 {value.Spent:F4} 美元" : "");
        });
        try
        {
            var result = await work(progress, cancellation.Token);
            ShowNotice(result.TitleZhCn, result.ExplanationZhCn, result.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { ShowNotice("操作已取消", "尚未开始处理。"); }
        catch (Exception) { ShowNotice("操作未完成", "请刷新后重试。", InfoBarSeverity.Warning); }
        finally
        {
            _reviewWork = null;
            SetReviewBusy(false);
        }
        if (_lifetime.IsCancellationRequested) return;
        await RefreshReviewAsync();
    }

    private void SetReviewBusy(bool busy, string text = "", bool indeterminate = false)
    {
        if (_reviewProgress is null) return;
        foreach (var action in _reviewActions) action.IsEnabled = !busy;
        ((FrameworkElement)_reviewProgress.Parent).Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _reviewProgress.IsIndeterminate = indeterminate;
        _reviewProgressText!.Text = text;
        _reviewCancel!.IsEnabled = busy && _reviewWork is not null;
        _reviewCancel.Visibility = _reviewWork is not null ? Visibility.Visible : Visibility.Collapsed;
    }
}
