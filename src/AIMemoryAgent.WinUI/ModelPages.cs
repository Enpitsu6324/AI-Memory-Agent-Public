using AIMemoryAgent.Access;
using AIMemoryAgent.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AIMemoryAgent.WinUI;

public sealed partial class MainWindow
{
    private ComboBox? _modelProvider;
    private ComboBox? _modelEffort;
    private ComboBox? _modelAtLimit;
    private ToggleSwitch? _modelEnabled;
    private TextBox? _openAiModel;
    private TextBox? _localModel;
    private TextBox? _localModelAddress;
    private NumberBox? _cloudSegment;
    private NumberBox? _localSegment;
    private NumberBox? _modelOutput;
    private NumberBox? _modelLimit;
    private NumberBox[] _modelPrices = [];
    private PasswordBox? _modelKey;
    private TextBlock? _modelKeyStatus;
    private ToggleSwitch? _usePonytail;
    private TextBlock? _ponyVersion;
    private TextBlock? _modelStatus;
    private TextBlock? _modelRunStatus;
    private TextBlock? _modelEstimate;
    private Button? _estimateModel;
    private Button? _cancelModelEstimate;
    private ProgressBar? _modelEstimateProgress;
    private static readonly string[] ModelEfforts = ["none", "low", "medium", "high", "xhigh", "max"];

    private FrameworkElement BuildModelSettingsCard()
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(TitleText("AI 提炼记忆"));
        panel.Children.Add(ModelText("启用模型前可以先查看只读测算。规则提取在本机运行。"));
        _modelProvider = new ComboBox { Header = "提炼提供方", ItemsSource = new[] { "OpenAI", "本地模型", "规则提取" } };
        _modelEnabled = new ToggleSwitch { Header = "允许模型提炼已收录的对话", OnContent = "已启用", OffContent = "未启用" };
        _openAiModel = new TextBox { Header = "OpenAI 模型名称" };
        _modelEffort = new ComboBox { Header = "OpenAI 推理强度", ItemsSource = ModelEfforts };
        _localModel = new TextBox { Header = "本地模型名称" };
        _localModelAddress = new TextBox { Header = "本地服务地址", PlaceholderText = "http://127.0.0.1:11434" };
        _cloudSegment = Number("OpenAI 每段输入 token 上限", 2048, 1_000_000, 1000);
        _localSegment = Number("本地模型每段输入 token 上限", 2048, 1_000_000, 1000);
        _modelOutput = Number("每段输出 token 上限", 128, 128000, 128);
        _modelLimit = Number("本机每月花费上限（美元）", 0, 100, 0.5);
        _modelAtLimit = new ComboBox { Header = "达到月度上限后", ItemsSource = new[] { "暂停模型提炼", "切换到本地模型" } };
        foreach (var element in new FrameworkElement[] { _modelProvider, _modelEnabled, _openAiModel, _modelEffort,
            _localModel, _localModelAddress, _cloudSegment, _localSegment, _modelOutput, _modelLimit, _modelAtLimit })
            panel.Children.Add(element);
        panel.Children.Add(ModelText("两台电脑共用同一份额度，请分别设置上限。切换到本地模型会占用本机显卡和算力。"));
        _usePonytail = new ToggleSwitch { Header = "使用已安装的 Ponytail 提示", OnContent = "使用", OffContent = "关闭" };
        _ponyVersion = ModelText("");
        panel.Children.Add(_usePonytail);
        panel.Children.Add(_ponyVersion);

        var prices = new StackPanel { Spacing = 8 };
        _modelPrices = new[] { "标准输入", "标准缓存输入", "标准输出", "长输入", "长输入缓存命中", "长输入对应的输出" }
            .Select(label => Number($"{label}（美元／百万 token）", 0, 10000, 0.1)).ToArray();
        foreach (var price in _modelPrices) prices.Children.Add(price);
        prices.Children.Add(ModelText("单次输入超过 272,000 token 时使用长输入价格。"));
        panel.Children.Add(new Expander { Header = "OpenAI 计价设置", Content = prices });

        _modelKey = new PasswordBox { Header = "OpenAI API 密钥", PasswordRevealMode = PasswordRevealMode.Hidden };
        _modelKeyStatus = ModelText("");
        panel.Children.Add(_modelKey);
        panel.Children.Add(_modelKeyStatus);
        var keyActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var save = new Button { Content = "保存密钥" };
        var clear = new Button { Content = "清除密钥" };
        var test = new Button { Content = "测试连接" };
        save.Click += async (_, _) =>
        {
            var key = _modelKey.Password;
            _modelKey.Password = "";
            await RunModelSettingsActionAsync(() => _gateway.SetCloudApiKeyAsync(key, _lifetime.Token));
        };
        clear.Click += async (_, _) => await RunModelSettingsActionAsync(() => _gateway.ClearCloudApiKeyAsync(_lifetime.Token));
        test.Click += async (_, _) => await RunModelSettingsActionAsync(() => _gateway.TestModelConnectionAsync(_lifetime.Token));
        keyActions.Children.Add(save); keyActions.Children.Add(clear); keyActions.Children.Add(test);
        panel.Children.Add(keyActions);
        panel.Children.Add(ModelText("请先保存模型设置，再测试连接。OpenAI 连接测试只发送合成文字，费用计入本月账本。"));
        return Card(panel);
    }

    private void RenderModelSettings(ModelExtractionOptions settings)
    {
        if (_modelProvider is null) return;
        _modelProvider.SelectedIndex = (int)settings.Provider;
        _modelEnabled!.IsOn = settings.Enabled;
        _openAiModel!.Text = settings.OpenAiModel;
        _modelEffort!.SelectedItem = settings.ReasoningEffort;
        _localModel!.Text = settings.LocalModel;
        _localModelAddress!.Text = settings.LocalAddress;
        _cloudSegment!.Value = settings.OpenAiSegmentTokens;
        _localSegment!.Value = settings.LocalSegmentTokens;
        _modelOutput!.Value = settings.MaximumOutputTokens;
        _modelLimit!.Value = (double)settings.MonthlyLimit;
        _modelAtLimit!.SelectedIndex = (int)settings.AtLimit;
        _usePonytail!.IsOn = settings.UseInstalledPonytail;
        var prices = settings.EffectivePrices;
        decimal[] values = [prices.Input, prices.Cached, prices.Output, prices.LongInput, prices.LongCached, prices.LongOutput];
        for (var i = 0; i < values.Length; i++) _modelPrices[i].Value = (double)values[i];
    }

    private ModelExtractionOptions ReadModelSettings(ModelExtractionOptions current)
    {
        var fallback = current.EffectivePrices;
        decimal Price(int index, decimal value) => (decimal)Value(_modelPrices[index], (double)value);
        return current with
        {
            Provider = (MemoryExtractionProvider)(_modelProvider?.SelectedIndex ?? (int)current.Provider),
            Enabled = _modelEnabled?.IsOn ?? current.Enabled,
            OpenAiModel = _openAiModel?.Text ?? current.OpenAiModel,
            ReasoningEffort = _modelEffort?.SelectedItem as string ?? current.ReasoningEffort,
            LocalModel = _localModel?.Text ?? current.LocalModel,
            LocalAddress = _localModelAddress?.Text ?? current.LocalAddress,
            OpenAiSegmentTokens = Int(_cloudSegment, current.OpenAiSegmentTokens),
            LocalSegmentTokens = Int(_localSegment, current.LocalSegmentTokens),
            MaximumOutputTokens = Int(_modelOutput, current.MaximumOutputTokens),
            MonthlyLimit = (decimal)Value(_modelLimit, (double)current.MonthlyLimit),
            AtLimit = (ModelBudgetAction)(_modelAtLimit?.SelectedIndex ?? (int)current.AtLimit),
            UseInstalledPonytail = _usePonytail?.IsOn ?? current.UseInstalledPonytail,
            Prices = new(Price(0, fallback.Input), Price(1, fallback.Cached), Price(2, fallback.Output),
                Price(3, fallback.LongInput), Price(4, fallback.LongCached), Price(5, fallback.LongOutput))
        };
    }

    private async Task<bool> ConfirmModelStartAsync(ProductSettings previous, ModelExtractionOptions next, string? vaultRoot)
    {
        if (!next.Enabled || next.Provider == MemoryExtractionProvider.Rules) return true;
        if (previous.ModelExtraction is { Enabled: true } old && old.Provider == next.Provider
            && string.Equals(previous.VaultRoot, vaultRoot, StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            var estimate = await _statusController.EstimateModelAsync(_lifetime.Token, next, vaultRoot);
            if (estimate is null)
            {
                if (_statusController.State.ModelEstimate?.FailureZhCn is { } failure)
                    ShowNotice("暂时无法启用", failure, InfoBarSeverity.Warning);
                return false;
            }
            var destination = next.Provider == MemoryExtractionProvider.OpenAi
                ? "启用后，待整理的对话片段将发送到 OpenAI。"
                : "启用后，本地模型会使用本机显卡和算力。";
            var dialog = new ContentDialog
            {
                XamlRoot = _modelEnabled!.XamlRoot,
                Title = "确认启用模型提炼",
                Content = FormatModelEstimate(estimate) + "\n\n" + destination,
                PrimaryButtonText = "确认启用",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return false; }
        catch (Exception)
        {
            ShowNotice("暂时无法启用", "无法完成只读测算，请检查模型设置与记忆库目录。", InfoBarSeverity.Warning);
            return false;
        }
    }

    private async Task RunModelSettingsActionAsync(Func<ValueTask<UserOperationResult>> action)
    {
        try
        {
            var result = await action();
            if (_lifetime.IsCancellationRequested) return;
            ShowNotice(result.TitleZhCn, result.ExplanationZhCn, result.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            await RefreshModelKeyAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception)
        { ShowNotice("模型操作未完成", "请检查模型设置和本机设置目录。", InfoBarSeverity.Warning); }
    }

    private async Task RefreshModelKeyAsync()
    {
        if (_modelKeyStatus is null) return;
        try
        {
            var key = await _gateway.GetCloudApiKeyStatusAsync(_lifetime.Token);
            var version = await _gateway.GetModelPromptRulesVersionAsync(_lifetime.Token);
            _ponyVersion!.Text = version is null ? "此电脑未找到可用的 Ponytail 规则。"
                : $"当前可用的 Ponytail 规则版本为 {version}。";
            _modelKeyStatus.Text = key.Configured ? $"已配置密钥，末四位为 {key.LastFour}。"
                : key.ErrorCode is null ? "尚未填写 OpenAI API 密钥。" : "本机密钥无法读取，请重新填写。";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private FrameworkElement BuildModelStatusCard()
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(TitleText("模型提炼与费用"));
        _modelStatus = ModelText("正在读取模型提炼状态。");
        _modelRunStatus = ModelText("");
        _modelEstimate = ModelText("");
        _estimateModel = new Button { Content = "只读测算" };
        _cancelModelEstimate = new Button { Content = "取消测算", IsEnabled = false, Visibility = Visibility.Collapsed };
        _modelEstimateProgress = new ProgressBar { Visibility = Visibility.Collapsed };
        _estimateModel.Click += async (_, _) => await _statusController.EstimateModelAsync(_lifetime.Token);
        _cancelModelEstimate.Click += (_, _) => _statusController.CancelModelEstimate();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(_estimateModel);
        buttons.Children.Add(_cancelModelEstimate);
        panel.Children.Add(_modelStatus);
        panel.Children.Add(_modelRunStatus);
        panel.Children.Add(buttons);
        panel.Children.Add(_modelEstimateProgress);
        panel.Children.Add(_modelEstimate);
        return Card(panel);
    }

    private void RenderModelProgress(ModelEstimatePresentation? estimate, ModelRunProgress? run)
    {
        var running = estimate?.IsRunning == true;
        SetContent(_estimateModel!, running ? "正在测算…" : "只读测算");
        SetEnabled(_estimateModel!, !running);
        SetEnabled(_cancelModelEstimate!, running && estimate?.IsCancelling != true);
        _cancelModelEstimate!.Visibility = _modelEstimateProgress!.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        var progress = estimate?.Progress;
        if (running)
        {
            _modelEstimateProgress.IsIndeterminate = progress is null;
            SetProgress(_modelEstimateProgress, Math.Max(1, progress?.Total ?? 0), progress?.Scanned ?? 0);
        }
        var scanned = progress is null ? "正在读取对话清单。" : $"已扫描 {progress.Scanned:N0} 个对话，共 {progress.Total:N0} 个。";
        SetText(_modelEstimate!, estimate switch
        {
            { IsCancelling: true } => "正在取消测算。" + scanned,
            { IsRunning: true } => scanned,
            { Cancelled: true } => "测算已取消。",
            { FailureZhCn: { } failure } => "测算失败。" + failure,
            { Result: { } result } => $"测算已完成，用时 {estimate.Elapsed.TotalSeconds:N1} 秒。\n" + FormatModelEstimate(result),
            _ => ""
        });
        var kind = run?.IsManual == true ? "手动" : "自动";
        var progressText = run switch
        {
            null => "",
            { CurrentSegment: 0 } => $"正在准备本轮{kind}模型提炼的分段。",
            _ => $"本轮{kind}模型提炼正在处理第 {run.CurrentSegment:N0} 段，共 {run.TotalSegments:N0} 段，已花费 {run.Spent:F4} 美元。"
        };
        SetText(_modelRunStatus!, progressText);
        _modelRunStatus!.Visibility = run is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private ModelExtractionStatus? _renderedModelStatus;
    private bool _renderedModelStatusFailure;

    private void RenderModelStatus(StatusPresentationState state)
    {
        if (_modelStatus is null || (ReferenceEquals(state.ModelStatus, _renderedModelStatus)
            && state.ModelStatusReadFailed == _renderedModelStatusFailure)) return;
        _renderedModelStatus = state.ModelStatus;
        _renderedModelStatusFailure = state.ModelStatusReadFailed;
        if (state.ModelStatus is not { } status)
        {
            SetText(_modelStatus, state.ModelStatusReadFailed ? "无法读取模型提炼状态。" : "正在读取模型提炼状态。");
            return;
        }
        var costs = status.ErrorCode == "MODEL_LEDGER_INVALID" ? "月度账本不可用。"
            : $"UTC {status.Month} 已用 {status.Spent:F4} 美元，剩余 {status.Remaining:F4} 美元。";
        var lines = new List<string>
        {
            $"已选 {status.Provider}。{costs}",
            $"已有 {status.CompletedConversations:N0} 个对话提炼完毕，{status.PendingConversations:N0} 个对话待提炼。"
        };
        if (status.DefensiveWordingCount is int wording)
            lines.Add($"当前记忆库的模型记忆中，含防御措辞 {wording:N0} 条。");
        if (status.Notice is { } notice) lines.Add(notice);
        SetText(_modelStatus, string.Join("\n", lines.Concat(status.Skipped).Concat(status.Suggestions)));
    }

    private static TextBlock ModelText(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static string FormatModelEstimate(ModelExtractionEstimate estimate) =>
        $"共有 {estimate.Conversations:N0} 个对话待提炼，瘦身后预计发送 {estimate.Segments:N0} 段，输入 {estimate.InputTokens:N0} 个 token。\n"
        + $"按输出上限合计 {estimate.MaximumOutputTokens:N0} 个 token 计算，最多预留 {estimate.EstimatedCost:F4} 美元。\n"
        + $"按预计输出合计 {estimate.EstimatedOutputTokens:N0} 个 token 计算，预计实际花费 {estimate.EstimatedActualCost:F4} 美元。";
}
