using AIMemoryAgent.Access;
using AIMemoryAgent.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace AIMemoryAgent.WinUI;

public sealed partial class MainWindow
{
    private TextBlock? _overallHealth;
    private TextBlock? _agentIpcStatus;
    private ItemsControl? _healthComponents;
    private InfoBar? _agentUnavailable;
    private Button? _agentDiagnostic;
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
        refresh.Click += async (_, _) => await _statusController.RefreshFullAsync(false, _lifetime.Token);
        diagnose.Click += async (_, _) => await _statusController.RefreshFullAsync(true, _lifetime.Token);
        Grid.SetColumn(refresh, 1); titleRow.Children.Add(refresh); Grid.SetColumn(diagnose, 2); titleRow.Children.Add(diagnose);
        panel.Children.Add(titleRow);

        _healthBusy = new ProgressRing { Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(_healthBusy);
        var overall = new StackPanel { Spacing = 6 };
        _overallHealth = new TextBlock { Text = "正在检查…", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        _agentIpcStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        overall.Children.Add(_overallHealth); overall.Children.Add(_agentIpcStatus);
        panel.Children.Add(Card(overall));

        panel.Children.Add(new TextBlock { Text = "数据与 Agent 健康", FontSize = 19, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        _healthComponents = new ItemsControl
        {
            ItemsPanel = StableHealthItemsPanel(),
            ItemTemplate = HealthTemplate()
        };
        _healthComponents.ItemsSource = _healthPanel.Items;
        panel.Children.Add(_healthComponents);

        panel.Children.Add(new TextBlock { Text = "整理控制", FontSize = 19, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var control = new StackPanel { Spacing = 9 };
        _agentDiagnostic = new Button { Content = "运行 Agent 诊断" };
        _agentDiagnostic.Click += async (_, _) => await _statusController.RefreshFullAsync(true, _lifetime.Token);
        _agentUnavailable = new InfoBar
        {
            IsOpen = false,
            IsClosable = false,
            Severity = InfoBarSeverity.Warning,
            Title = "后台 Agent 不可用",
            Message = "后台 Agent 未运行，当前无法进行记忆整理。",
            ActionButton = _agentDiagnostic
        };
        _manualStatus = new TextBlock { Text = "手动整理：未运行", FontSize = 17, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        _automaticStatus = new TextBlock { Text = "自动整理：正在读取", TextWrapping = TextWrapping.Wrap };
        _autoCounters = new TextBlock { Text = "当前速度：0 条/秒 · 本轮已处理：0", TextWrapping = TextWrapping.Wrap, Opacity = 0.78 };
        _manualProgress = new ProgressBar { Minimum = 0, Maximum = 1, Value = 0, Height = 7 };
        _manualCounters = new TextBlock { Text = "尚无活动手动任务。", TextWrapping = TextWrapping.Wrap, Opacity = 0.78 };
        _conditionStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
        control.Children.Add(_agentUnavailable);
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
        SetActive(_healthBusy!, state.IsFullRefreshRunning);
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
        if (extraction is not null)
        {
            var ipc = extraction.AgentIpc;
            var agentReady = ipc is
            {
                AgentProcessAlive: true,
                AgentIpcReady: true,
                AgentProtocolCompatible: true,
                AgentHeartbeatFresh: true
            };
            var agentMissing = ipc is null || !ipc.AgentProcessAlive;
            var unavailableTitle = ipc?.ErrorCode switch
            {
                "AGENT_EXECUTABLE_MISSING_OR_QUARANTINED" or "AGENT_PROCESS_TERMINATED_UNEXPECTEDLY" => "后台 Agent 异常终止",
                "AGENT_RESTART_LIMIT_REACHED" => "后台 Agent 已停止自动恢复",
                _ => "后台 Agent 不可用"
            };
            var unavailableMessage = ipc?.ErrorCode switch
            {
                "AGENT_EXECUTABLE_MISSING_OR_QUARANTINED" =>
                    "后台 Agent 可能被安全软件阻止或隔离，请检查安全软件事件记录。程序不会反复自动重启。",
                "AGENT_PROCESS_TERMINATED_UNEXPECTEDLY" =>
                    "后台 Agent 进程异常终止。请先运行诊断并检查安全软件事件记录。",
                "AGENT_RESTART_LIMIT_REACHED" =>
                    "Agent 多次异常终止，已停止自动重启以避免循环。请检查安全软件事件记录。",
                "AGENT_RESTART_BACKOFF_ACTIVE" =>
                    "Agent 异常终止后正在安全退避，暂不重复启动。最后一次耐久进度已保留。",
                "AGENT_RESTART_STATE_INVALID" =>
                    "Agent 恢复状态损坏，已停止自动重启。请运行诊断。",
                _ when agentMissing => "后台 Agent 未运行，当前无法进行记忆整理。",
                _ => "后台 Agent 暂未就绪，当前无法进行记忆整理；可运行诊断查看原因。"
            };
            SetText(_agentIpcStatus!, ipc is null ? "Agent IPC：状态未知" :
                $"Agent 进程：{Mark(ipc.AgentProcessAlive)} · IPC：{Mark(ipc.AgentIpcReady)} · 协议：{Mark(ipc.AgentProtocolCompatible)} · 心跳：{Mark(ipc.AgentHeartbeatFresh)}" +
                (ipc.ErrorCode is null ? "" : $" · 技术代码：{ipc.ErrorCode}"));
            SetTitle(_agentUnavailable!, unavailableTitle);
            SetText(_agentUnavailable!, unavailableMessage);
            SetOpen(_agentUnavailable!, !agentReady);

            SetText(_automaticStatus!, agentReady
                ? $"自动整理：{ExtractionModeProjection.UserModeZhCn(extraction)} · {extraction.StateZhCn}\n执行者：{extraction.ExecutionOwnerZhCn} · 执行权：{extraction.LeaseStateZhCn} · Pending：{extraction.PendingCount:N0}"
                : $"自动整理：不可用\n{unavailableMessage}");
            RenderAutoProgress(state.AutoProgress);
            SetText(_conditionStatus!, extraction.Conditions is null ? "" : string.Join("\n", extraction.Conditions.Select(condition =>
                $"{(condition.Satisfied ? "✓" : "✗")} {condition.NameZhCn}：{condition.CurrentZhCn} / {condition.RequirementZhCn}")));

            RenderManualProgress(state.ManualProgress);

            SetEnabled(_runManual!, agentReady && extraction.CanRunNow && !state.IsManualRequestRunning);
            SetContent(_runManual!, state.IsManualRequestRunning ? "正在请求…" : extraction.ManualRun?.IsActive == true ? "手动整理进行中" : "立即整理");
            SetEnabled(_stopManual!, agentReady && extraction.CanStopManual && state.ManualProgress?.Snapshot.IsActive == true);
            SetEnabled(_pauseAuto!, agentReady && extraction.CanPause);
            SetEnabled(_resumeAuto!, agentReady && extraction.CanResume);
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
        if (error is null) _lastPresentedError = null;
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

        SetText(_manualStatus!, $"手动整理：{manual.StateZhCn}" +
            (manual.ConnectionInterrupted ? "（连接中断，保留最后耐久进度）" : ""));
        SetProgress(_manualProgress!, manual.TargetAtStart, Math.Min(manual.DurableCompleted, manual.TargetAtStart));
        var reason = presentation!.Rate.NoProgressReasonZhCn is null ? "" : $"\n说明：{presentation.Rate.NoProgressReasonZhCn}";
        SetText(_manualCounters!, $"{manual.DurableCompleted:N0} / {manual.TargetAtStart:N0}（{presentation.Percentage:F1}%）\n" +
            $"当前速度：{FormatRate(presentation.Rate.CurrentItemsPerSecond)} · 平均速度：{FormatRate(presentation.Rate.AverageItemsPerSecond)} · ETA：{presentation.Rate.EtaZhCn}\n" +
            $"Run-ID：{manual.RunId} · 执行者：{manual.ExecutionOwnerZhCn} · 执行权：{manual.LeaseStateZhCn}\n" +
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
