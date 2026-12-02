using AIMemoryAgent.Access;
using AIMemoryAgent.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace AIMemoryAgent.WinUI;

public sealed partial class MainWindow
{
    private TextBlock? _overallHealth;
    private TextBlock? _backgroundStatus;
    private ItemsControl? _healthComponents;
    private TextBlock? _automaticStatus;
    private TextBlock? _autoCounters;
    private TextBlock? _manualStatus;
    private TextBlock? _manualCounters;
    private TextBlock? _conditionStatus;
    private ProgressBar? _manualProgress;
    private Button? _pauseAuto;
    private Button? _resumeAuto;
    private Button? _runManual;
    private Button? _stopManual;
    private ProgressRing? _healthBusy;
    private TextBlock? _indexStatus;
    private TextBlock? _indexOperation;
    private Button? _rebuildIndex;
    private Button? _cancelIndex;
    private StackPanel? _ongoingOperations;
    private TextBlock? _idleOperations;
    private readonly Dictionary<string, (TextBlock Text, ProgressBar Bar, Button Cancel)> _operationRows = new(StringComparer.Ordinal);
    private readonly HealthPanelPresentation _healthPanel = new();
    private ProductHealthReport? _lastRenderedHealth;
    private UserOperationResult? _lastPresentedOperation;
    private string? _lastPresentedError;

    private FrameworkElement BuildStatusPage()
    {
        var panel = PageStack();
        var titleRow = new Grid { ColumnSpacing = 8 };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition());
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.Children.Add(TitleText("状态与记忆整理"));
        var refresh = new Button { Content = "刷新状态" };
        var diagnose = new Button { Content = "运行完整诊断" };
        refresh.Click += async (_, _) => await RefreshStatusAsync();
        diagnose.Click += async (_, _) => await RefreshStatusAsync(diagnostics: true);
        Grid.SetColumn(refresh, 1); titleRow.Children.Add(refresh); Grid.SetColumn(diagnose, 2); titleRow.Children.Add(diagnose);
        panel.Children.Add(titleRow);

        _healthBusy = new ProgressRing { Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(_healthBusy);
        var overall = new StackPanel { Spacing = 6 };
        _overallHealth = new TextBlock { Text = "正在检查…", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        _backgroundStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        overall.Children.Add(_overallHealth); overall.Children.Add(_backgroundStatus);
        panel.Children.Add(Card(overall));

        _ongoingOperations = new StackPanel { Spacing = 8 };
        _ongoingOperations.Children.Add(new TextBlock { Text = "正在进行", FontSize = 19, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        _idleOperations = ModelText("当前没有正在进行的操作。");
        _ongoingOperations.Children.Add(_idleOperations);
        panel.Children.Add(Card(_ongoingOperations));

        var indexPanel = new StackPanel { Spacing = 8 };
        indexPanel.Children.Add(new TextBlock { Text = "搜索索引", FontSize = 19, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        _indexStatus = new TextBlock { Text = "尚未检查索引", TextWrapping = TextWrapping.Wrap };
        _indexOperation = new TextBlock { TextWrapping = TextWrapping.Wrap };
        indexPanel.Children.Add(_indexStatus);
        indexPanel.Children.Add(new TextBlock { Text = "用于检索已收录的馆藏；不会采集新内容或启动记忆整理。", TextWrapping = TextWrapping.Wrap, Opacity = 0.75 });
        var indexButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _rebuildIndex = new Button { Content = "建立/重建索引" };
        _cancelIndex = new Button { Content = "取消索引操作", IsEnabled = false };
        _rebuildIndex.Click += async (_, _) =>
        {
            var token = _lifetime.Token;
            if (await _statusController.RebuildIndexAsync(token) && !token.IsCancellationRequested)
                await Task.WhenAll(_statusController.RefreshFullAsync(false, token),
                    _searchController.ApplyAsync(_searchController.State.Filter, token));
        };
        _cancelIndex.Click += (_, _) => _statusController.CancelIndexRebuild();
        indexButtons.Children.Add(_rebuildIndex); indexButtons.Children.Add(_cancelIndex);
        indexPanel.Children.Add(indexButtons); indexPanel.Children.Add(_indexOperation);
        panel.Children.Add(Card(indexPanel));
        panel.Children.Add(BuildModelStatusCard());

        panel.Children.Add(new TextBlock { Text = "数据健康", FontSize = 19, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        _healthComponents = new ItemsControl
        {
            ItemsPanel = StableHealthItemsPanel(),
            ItemTemplate = HealthTemplate()
        };
        _healthComponents.ItemsSource = _healthPanel.Items;
        panel.Children.Add(_healthComponents);

        panel.Children.Add(new TextBlock { Text = "整理控制", FontSize = 19, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var control = new StackPanel { Spacing = 9 };
        _manualStatus = new TextBlock { Text = "手动整理：未运行", FontSize = 17, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        _automaticStatus = new TextBlock { Text = "自动整理：正在读取", TextWrapping = TextWrapping.Wrap };
        _autoCounters = new TextBlock { Text = "当前速度：0 条/秒 · 本轮已处理：0", TextWrapping = TextWrapping.Wrap, Opacity = 0.78 };
        _manualProgress = new ProgressBar { Minimum = 0, Maximum = 1, Value = 0, Height = 7 };
        _manualCounters = new TextBlock { Text = "尚无活动手动任务。", TextWrapping = TextWrapping.Wrap, Opacity = 0.78 };
        _conditionStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        control.Children.Add(_manualStatus); control.Children.Add(_manualProgress); control.Children.Add(_manualCounters);
        control.Children.Add(new Border { Height = 1, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray), Opacity = 0.25 });
        control.Children.Add(_automaticStatus); control.Children.Add(_autoCounters); control.Children.Add(_conditionStatus);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _runManual = new Button { Content = "立即整理" }; _stopManual = new Button { Content = "停止本轮整理", IsEnabled = false };
        _pauseAuto = new Button { Content = "暂停自动整理" }; _resumeAuto = new Button { Content = "恢复自动整理" };
        _runManual.Click += async (_, _) =>
        {
            var batch = _settingsController.State.Settings?.ExtractionBatchSize ?? 25;
            await _statusController.RunManualAsync(batch, _lifetime.Token);
            await _statusController.RefreshModelStatusAsync(_lifetime.Token);
        };
        _stopManual.Click += async (_, _) => await _statusController.StopManualAsync(_lifetime.Token);
        _pauseAuto.Click += async (_, _) => await _statusController.PauseAsync(_lifetime.Token);
        _resumeAuto.Click += async (_, _) => await _statusController.ResumeAsync(_lifetime.Token);
        buttons.Children.Add(_runManual); buttons.Children.Add(_stopManual); buttons.Children.Add(_pauseAuto); buttons.Children.Add(_resumeAuto);
        control.Children.Add(buttons);
        panel.Children.Add(Card(control));
        return Scroll(panel);
    }

    private void RenderStatusState(StatusPresentationState state)
    {
        if (_overallHealth is null) return;
        RenderOperationProgress(state);
        SetActive(_healthBusy!, state.IsFullRefreshRunning);
        SetText(_indexStatus!, state.IsIndexRebuildRunning ? "正在建立索引…" : state.IndexStatus is null
            ? "尚未检查索引，请刷新状态。" : !state.IndexStatus.Exists
            ? "尚未建立搜索索引；建立后才能检索馆藏。" : state.IndexStatus.StatusTextZhCn);
        SetEnabled(_rebuildIndex!, !state.IsIndexRebuildRunning && !state.IsFullRefreshRunning);
        SetEnabled(_cancelIndex!, state.IsIndexRebuildRunning);
        SetText(_indexOperation!, state.IndexOperation is null ? "" :
            state.IndexOperation.TitleZhCn + "：" + state.IndexOperation.ExplanationZhCn + CodeSuffix(state.IndexOperation.ErrorCode));
        if (state.Health is not null && !ReferenceEquals(state.Health, _lastRenderedHealth))
        {
            _lastRenderedHealth = state.Health;
            SetText(_overallHealth, state.Health.Level switch
            {
                ProductHealthLevel.Green => "● 数据管线正常",
                ProductHealthLevel.Yellow => "● 有项目需要注意",
                ProductHealthLevel.Orange => "● 采集能力受限",
                ProductHealthLevel.Red => "● 存在数据风险",
                _ => "● 状态未知"
            });
            _healthPanel.Apply(state.Health);
        }

        var extraction = state.Extraction;
        RenderModelStatus(state);
        RenderModelProgress(state.ModelEstimate, extraction?.ModelRun);
        if (extraction is not null)
        {
            var maintenance = extraction.BackgroundMaintenance;
            var background = maintenance?.IsRunning == true ? "运行中" : extraction.IsPaused ? "整理已暂停" : "等待下轮";
            var last = maintenance?.LastCompletedUtc is DateTime checkedAt
                ? $"{checkedAt.ToLocalTime():HH:mm:ss} · {maintenance.ErrorCode ?? "完成"}" : "尚无结果";
            SetText(_backgroundStatus!, $"后台维护：{background} · 上次结果：{last}");
            SetText(_automaticStatus!, $"自动整理：{ExtractionModeProjection.UserModeZhCn(extraction)} · {extraction.StateZhCn}\n待整理：{extraction.PendingCount:N0}");
            RenderAutoProgress(state.AutoProgress);
            SetText(_conditionStatus!, extraction.Conditions is null ? "" : string.Join("\n", extraction.Conditions.Select(condition =>
                $"{(condition.Satisfied ? "✓" : "✗")} {condition.NameZhCn}：{condition.CurrentZhCn} / {condition.RequirementZhCn}")));

            RenderManualProgress(state.ManualProgress);

            SetEnabled(_runManual!, extraction.CanRunNow && !state.IsManualRequestRunning);
            SetContent(_runManual!, state.IsManualRequestRunning ? "正在请求…" : extraction.ManualRun?.IsActive == true ? "手动整理进行中" : "立即整理");
            SetEnabled(_stopManual!, extraction.CanStopManual && state.ManualProgress?.Snapshot.IsActive == true);
            SetEnabled(_pauseAuto!, extraction.CanPause);
            SetEnabled(_resumeAuto!, extraction.CanResume);
        }

        if (state.LastOperation is not null && !ReferenceEquals(state.LastOperation, _lastPresentedOperation))
        {
            _lastPresentedOperation = state.LastOperation;
            ShowNotice(state.LastOperation.TitleZhCn, state.LastOperation.ExplanationZhCn + CodeSuffix(state.LastOperation.ErrorCode),
                state.LastOperation.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        if (state.LastOperation is null) _lastPresentedOperation = null;

        var error = state.ErrorZhCn is null ? null : state.ErrorZhCn + "|" + state.ErrorCode;
        if (error is not null && !string.Equals(error, _lastPresentedError, StringComparison.Ordinal))
        {
            _lastPresentedError = error;
            ShowNotice("状态读取失败", state.ErrorZhCn! + CodeSuffix(state.ErrorCode), InfoBarSeverity.Warning);
        }
        if (error is null)
        {
            if (_notice.Title == "状态读取失败") _notice.IsOpen = false;
            _lastPresentedError = null;
        }
    }

    private void RenderOperationProgress(StatusPresentationState state)
    {
        if (_ongoingOperations is null) return;
        var operations = (state.Operations ?? []).ToList();
        if (state.ModelEstimate is { } estimate)
        {
            var scan = estimate.Progress;
            var text = estimate.IsCancelling ? "正在取消测算。" : scan is null ? "正在读取对话清单。"
                : $"已扫描 {scan.Scanned:N0} 个对话，共 {scan.Total:N0} 个。";
            var result = estimate.Cancelled ? "测算已取消。" : estimate.FailureZhCn is { } failure ? "测算失败。" + failure
                : estimate is { Result: { } measured } ? FormatModelEstimate(measured) : null;
            operations.Add(new("model-estimate", "只读测算", text, scan?.Scanned, scan?.Total,
                estimate.IsRunning && !estimate.IsCancelling, estimate.IsRunning ? null : estimate.Elapsed, result));
        }

        _idleOperations!.Visibility = operations.Any(operation => operation.IsRunning) ? Visibility.Collapsed : Visibility.Visible;
        foreach (var operation in operations)
        {
            if (!_operationRows.TryGetValue(operation.Key, out var row))
            {
                var group = new StackPanel { Spacing = 4 };
                var text = ModelText("");
                var bar = new ProgressBar();
                var cancel = new Button { Content = "取消" };
                var key = operation.Key;
                cancel.Click += (_, _) =>
                {
                    if (key == "model-estimate") _statusController.CancelModelEstimate();
                    else _statusController.CancelOperation(key);
                };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cancel, "取消" + operation.NameZhCn);
                group.Children.Add(text); group.Children.Add(bar); group.Children.Add(cancel);
                _ongoingOperations.Children.Add(group);
                _operationRows.Add(key, row = (text, bar, cancel));
            }
            var detail = operation.IsRunning ? operation.StepZhCn
                : $"{operation.OutcomeZhCn}用时 {operation.Elapsed?.TotalSeconds:N1} 秒。";
            SetText(row.Text, $"{operation.NameZhCn}\n{detail}");
            row.Bar.Visibility = operation.IsRunning ? Visibility.Visible : Visibility.Collapsed;
            row.Bar.IsIndeterminate = operation.Total is null;
            SetProgress(row.Bar, Math.Max(1, operation.Total ?? 0), operation.Processed ?? 0);
            row.Cancel.Visibility = operation.CanCancel ? Visibility.Visible : Visibility.Collapsed;
        }
        var keys = operations.Select(operation => operation.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, row) in _operationRows)
        {
            if (row.Text.Parent is StackPanel panel)
                panel.Visibility = keys.Contains(key) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void RenderManualProgress(ManualProgressPresentation? presentation)
    {
        var manual = presentation?.Snapshot;
        if (manual is null || string.IsNullOrWhiteSpace(manual.RunId) || manual.TargetAtStart <= 0)
        {
            SetText(_manualStatus!, "手动整理：未运行");
            SetProgress(_manualProgress!, 1, 0);
            SetText(_manualCounters!, "没有有效的耐久 Run-ID；不会显示 0/0 伪任务。");
            return;
        }

        SetText(_manualStatus!, $"手动整理：{manual.StateZhCn}");
        SetProgress(_manualProgress!, manual.TargetAtStart, Math.Min(manual.DurableCompleted, manual.TargetAtStart));
        var reason = presentation!.Rate.NoProgressReasonZhCn is null ? "" : $"\n说明：{presentation.Rate.NoProgressReasonZhCn}";
        SetText(_manualCounters!, $"{manual.DurableCompleted:N0} / {manual.TargetAtStart:N0}（{presentation.Percentage:F1}%）\n" +
            $"当前速度：{FormatRate(presentation.Rate.CurrentItemsPerSecond)} · 平均速度：{FormatRate(presentation.Rate.AverageItemsPerSecond)} · ETA：{presentation.Rate.EtaZhCn}\n" +
            $"Run-ID：{manual.RunId}\n" +
            $"已检查：{manual.Scanned:N0} · 新增候选：{manual.CandidateCreated:N0} · 更新：{manual.MemoryUpdated:N0} · 无需记录：{manual.Omitted:N0} · 失败：{manual.Failed:N0}\n" +
            $"当前 batch：{manual.CurrentBatch:N0}（每批最多 {manual.BatchSize:N0}） · 期间新增：{manual.DuringRunAdded:N0} · 当前 Pending：{manual.PendingAfter:N0} · 最后进度：{manual.LastProgressAt?.ToLocalTime():HH:mm:ss}" +
            reason);
    }

    private void RenderAutoProgress(AutoProgressPresentation? presentation)
    {
        if (presentation is null)
        {
            SetText(_autoCounters!, "当前速度：0.0 条/秒 · 平均速度：0.0 条/秒\n本轮已处理：0 · Pending：— · 当前状态：尚无状态");
            return;
        }

        var auto = presentation.Snapshot;
        var reason = presentation.Rate.NoProgressReasonZhCn is null ? "" : $"\n说明：{presentation.Rate.NoProgressReasonZhCn}";
        SetText(_autoCounters!, auto is null
            ? $"当前速度：0.0 条/秒 · 平均速度：0.0 条/秒\n本轮已处理：0 · Pending：{presentation.CurrentPending:N0} · 当前状态：尚无 cycle{reason}"
            : $"当前速度：{FormatRate(presentation.Rate.CurrentItemsPerSecond)} · 平均速度：{FormatRate(presentation.Rate.AverageItemsPerSecond)}\n" +
              $"本轮已处理：{auto.DurableCompleted:N0} · 已检查：{auto.Scanned:N0} · 候选：{auto.CandidateCreated:N0} · 更新：{auto.MemoryUpdated:N0} · 无需记录：{auto.Omitted:N0} · 失败：{auto.Failed:N0}\n" +
              $"Pending：{presentation.CurrentPending:N0} · 当前 batch：{auto.CurrentBatch:N0}（上限 {auto.BatchSize:N0}） · 当前状态：{auto.StateZhCn}{reason}");
    }

    private static string FormatRate(double value) => $"{Math.Max(0, value):F1} 条/秒";

    private static void SetText(TextBlock target, string value)
    {
        if (!string.Equals(target.Text, value, StringComparison.Ordinal)) target.Text = value;
    }

    private static void SetText(InfoBar target, string value)
    {
        if (!string.Equals(target.Message, value, StringComparison.Ordinal)) target.Message = value;
    }

    private static void SetTitle(InfoBar target, string value)
    {
        if (!string.Equals(target.Title, value, StringComparison.Ordinal)) target.Title = value;
    }

    private static void SetEnabled(Control target, bool value)
    {
        if (target.IsEnabled != value) target.IsEnabled = value;
    }

    private static void SetContent(ContentControl target, string value)
    {
        if (!string.Equals(target.Content as string, value, StringComparison.Ordinal)) target.Content = value;
    }

    private static void SetProgress(ProgressBar target, double maximum, double value)
    {
        if (target.Maximum != maximum) target.Maximum = maximum;
        if (target.Value != value) target.Value = value;
    }

    private static void SetActive(ProgressRing target, bool value)
    {
        if (target.IsActive != value) target.IsActive = value;
    }

    private static void SetOpen(InfoBar target, bool value)
    {
        if (target.IsOpen != value) target.IsOpen = value;
    }

    private static string Mark(bool value) => value ? "✓" : "✗";
    private static ItemsPanelTemplate StableHealthItemsPanel() => (ItemsPanelTemplate)XamlReader.Load("""
<ItemsPanelTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
  <StackPanel/>
</ItemsPanelTemplate>
""");
    private static DataTemplate HealthTemplate() => (DataTemplate)XamlReader.Load("""
<DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
  <Border Margin="0,0,0,6" Padding="14" CornerRadius="8" Background="{ThemeResource CardBackgroundFillColorDefaultBrush}" BorderBrush="{ThemeResource CardStrokeColorDefaultBrush}" BorderThickness="1">
    <Grid ColumnSpacing="12">
      <Grid.ColumnDefinitions><ColumnDefinition Width="32"/><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
      <TextBlock Text="{Binding Glyph}" FontSize="18"/>
      <StackPanel Grid.Column="1" Spacing="3">
        <TextBlock Text="{Binding Name}" FontWeight="SemiBold"/>
        <TextBlock Text="{Binding Explanation}" TextWrapping="Wrap" Opacity="0.72" FontSize="12"/>
        <TextBlock Text="{Binding TechnicalCode}" TextWrapping="Wrap" Opacity="0.62" FontFamily="Consolas" FontSize="11"/>
      </StackPanel>
      <TextBlock Grid.Column="2" Text="{Binding Status}" FontWeight="SemiBold"/>
    </Grid>
  </Border>
</DataTemplate>
""");
}
