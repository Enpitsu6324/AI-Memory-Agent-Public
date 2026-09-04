using AIMemoryAgent.Access;
using AIMemoryAgent.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AIMemoryAgent.WinUI;

public sealed partial class MainWindow
{
    private ComboBox? _themeCombo;
    private ComboBox? _policyCombo;
    private ComboBox? _intensityCombo;
    private ToggleSwitch? _startupToggle;
    private ToggleSwitch? _heavyToggle;
    private NumberBox? _idleMinutes;
    private NumberBox? _cpuStart;
    private NumberBox? _cpuPause;
    private NumberBox? _startDuration;
    private NumberBox? _pauseDuration;
    private NumberBox? _minimumMemory;
    private NumberBox? _memoryPressure;
    private NumberBox? _activeBatch;
    private NumberBox? _normalBatch;
    private NumberBox? _manualBudget;
    private NumberBox? _pauseSeconds;
    private TextBox? _heavyProcesses;
    private TextBlock? _settingsDataRoot;
    private ProgressRing? _settingsBusy;
    private bool _renderingSettings;

    private FrameworkElement BuildSettingsPage()
    {
        var panel = PageStack();
        panel.Children.Add(TitleText("设置"));
        panel.Children.Add(new TextBlock { Text = "外观", FontSize = 19, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        _themeCombo = new ComboBox { Header = "主题", ItemsSource = new[] { "跟随系统", "浅色", "深色" }, SelectedIndex = (int)_themeMode, Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
        _themeCombo.SelectionChanged += async (_, _) =>
        {
            if (_renderingSettings || _themeCombo.SelectedIndex < 0) return;
            var mode = (AppThemeMode)_themeCombo.SelectedIndex; ApplyTheme(mode);
            await _themeStore.SaveAsync(mode, _lifetime.Token);
        };
        panel.Children.Add(Card(_themeCombo));

        panel.Children.Add(new TextBlock { Text = "自动整理策略", FontSize = 19, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var policy = new Grid { ColumnSpacing = 18, RowSpacing = 12 };
        policy.ColumnDefinitions.Add(new ColumnDefinition()); policy.ColumnDefinitions.Add(new ColumnDefinition());
        for (var index = 0; index < 7; index++) policy.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _policyCombo = new ComboBox { Header = "自动整理", ItemsSource = new[] { "轻负载时自动整理（默认）", "仅系统空闲时整理", "仅手动整理" }, HorizontalAlignment = HorizontalAlignment.Stretch };
        _intensityCombo = new ComboBox { Header = "整理强度", ItemsSource = new[] { "保守", "平衡（默认）", "积极", "自定义" }, HorizontalAlignment = HorizontalAlignment.Stretch };
        Add(policy, _policyCombo, 0, 0); Add(policy, _intensityCombo, 0, 1);
        _idleMinutes = Number("用户无操作时间（分钟）", 0, 240); _cpuStart = Number("CPU 开始阈值（%）", 1, 95); _cpuPause = Number("CPU 暂停阈值（%）", 2, 100);
        _startDuration = Number("开始条件持续（秒）", 0, 3600); _pauseDuration = Number("暂停条件持续（秒）", 0, 3600);
        _minimumMemory = Number("最低可用内存（GB）", 0.25, 1024, 0.25); _memoryPressure = Number("最大内存压力（%）", 10, 99);
        Add(policy, _idleMinutes, 1, 0); Add(policy, _cpuStart, 1, 1); Add(policy, _cpuPause, 2, 0); Add(policy, _startDuration, 2, 1);
        Add(policy, _pauseDuration, 3, 0); Add(policy, _minimumMemory, 3, 1); Add(policy, _memoryPressure, 4, 0);
        _heavyToggle = new ToggleSwitch { Header = "检测高负载程序", OnContent = "开", OffContent = "关" };
        Add(policy, _heavyToggle, 4, 1);
        _activeBatch = Number("用户活跃批次", 1, 25); _normalBatch = Number("空闲/内部批次", 1, 100); _manualBudget = Number("手动整理预算", 25, 100000); _pauseSeconds = Number("自动批次间隔（秒）", 5, 3600);
        Add(policy, _activeBatch, 5, 0); Add(policy, _normalBatch, 5, 1); Add(policy, _manualBudget, 6, 0); Add(policy, _pauseSeconds, 6, 1);
        panel.Children.Add(Card(policy));

        _heavyProcesses = new TextBox { Header = "高负载程序列表（每行一个，可写 .exe）", AcceptsReturn = true, MinHeight = 150, TextWrapping = TextWrapping.NoWrap };
        var restore = new Button { Content = "恢复默认列表", Margin = new Thickness(0, 8, 0, 0) };
        restore.Click += (_, _) => _heavyProcesses.Text = string.Join(Environment.NewLine, ProductSettingsDefaults.HeavyProcessNames.Select(name => name + ".exe"));
        var heavyCard = new StackPanel { Spacing = 6 }; heavyCard.Children.Add(_heavyProcesses); heavyCard.Children.Add(restore); panel.Children.Add(Card(heavyCard));

        var startupCard = new StackPanel { Spacing = 8 };
        _startupToggle = new ToggleSwitch { Header = "登录后启动后台 Agent", OnContent = "开", OffContent = "关" };
        _settingsDataRoot = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };
        startupCard.Children.Add(_startupToggle); startupCard.Children.Add(_settingsDataRoot); panel.Children.Add(Card(startupCard));

        var action = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var save = new Button { Content = "保存设置", MinWidth = 110 };
        var reload = new Button { Content = "重新读取" };
        _settingsBusy = new ProgressRing { Width = 24, Height = 24 };
        save.Click += async (_, _) => await SaveSettingsFromUiAsync();
        reload.Click += async (_, _) => await _settingsController.LoadAsync(_lifetime.Token);
        action.Children.Add(save); action.Children.Add(reload); action.Children.Add(_settingsBusy); panel.Children.Add(action);
        return Scroll(panel);
    }

    private async Task SaveSettingsFromUiAsync()
    {
        var current = _settingsController.State.Settings;
        if (current is null) return;
        var mode = _policyCombo?.SelectedIndex switch { 1 => ExtractionPolicyMode.IdleOnly, 2 => ExtractionPolicyMode.ManualOnly, _ => ExtractionPolicyMode.LightLoad };
        var intensity = _intensityCombo?.SelectedIndex switch { 0 => ExtractionIntensity.Conservative, 1 => ExtractionIntensity.Balanced, 2 => ExtractionIntensity.Aggressive, _ => ExtractionIntensity.Custom };
        var names = (_heavyProcesses?.Text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToArray();
        var settings = current with
        {
            ExtractionPolicy = mode,
            ExtractionIntensity = intensity,
            UserIdleMinutes = Int(_idleMinutes, current.UserIdleMinutes),
            CpuStartThresholdPercent = Int(_cpuStart, current.CpuStartThresholdPercent),
            CpuPauseThresholdPercent = Int(_cpuPause, current.CpuPauseThresholdPercent),
            StartConditionDurationSeconds = Int(_startDuration, current.StartConditionDurationSeconds),
            PauseConditionDurationSeconds = Int(_pauseDuration, current.PauseConditionDurationSeconds),
            MinimumAvailableMemoryGb = Value(_minimumMemory, current.MinimumAvailableMemoryGb),
            MaximumMemoryPressurePercent = Int(_memoryPressure, current.MaximumMemoryPressurePercent),
            DetectHeavyProcesses = _heavyToggle?.IsOn == true,
            ActiveUserBatchSize = Int(_activeBatch, current.ActiveUserBatchSize),
            ExtractionBatchSize = Int(_normalBatch, current.ExtractionBatchSize),
            ManualRunItemBudget = Int(_manualBudget, current.ManualRunItemBudget),
            ExtractionPauseSeconds = Int(_pauseSeconds, current.ExtractionPauseSeconds),
            HeavyProcessNames = names
        };
        await _settingsController.SaveAsync(settings, _startupToggle?.IsOn == true, _lifetime.Token);
    }

    private void RenderSettingsState(SettingsPresentationState state)
    {
        if (_themeCombo is null) return;
        _settingsBusy!.IsActive = state.IsBusy;
        if (state.Settings is not null)
        {
            _renderingSettings = true;
            var settings = state.Settings;
            _themeCombo.SelectedIndex = (int)_themeMode;
            _policyCombo!.SelectedIndex = settings.ExtractionPolicy switch { ExtractionPolicyMode.IdleOnly => 1, ExtractionPolicyMode.ManualOnly => 2, _ => 0 };
            _intensityCombo!.SelectedIndex = settings.ExtractionIntensity switch { ExtractionIntensity.Conservative => 0, ExtractionIntensity.Balanced => 1, ExtractionIntensity.Aggressive => 2, _ => 3 };
            _idleMinutes!.Value = settings.UserIdleMinutes; _cpuStart!.Value = settings.CpuStartThresholdPercent; _cpuPause!.Value = settings.CpuPauseThresholdPercent;
            _startDuration!.Value = settings.StartConditionDurationSeconds; _pauseDuration!.Value = settings.PauseConditionDurationSeconds;
            _minimumMemory!.Value = settings.MinimumAvailableMemoryGb; _memoryPressure!.Value = settings.MaximumMemoryPressurePercent;
            _heavyToggle!.IsOn = settings.DetectHeavyProcesses; _activeBatch!.Value = settings.ActiveUserBatchSize; _normalBatch!.Value = settings.ExtractionBatchSize;
            _manualBudget!.Value = settings.ManualRunItemBudget; _pauseSeconds!.Value = settings.ExtractionPauseSeconds;
            _heavyProcesses!.Text = string.Join(Environment.NewLine, settings.HeavyProcessNames.Select(name => name + ".exe"));
            _startupToggle!.IsOn = state.Startup?.Enabled == true;
            _settingsDataRoot!.Text = $"数据目录（只读）：{settings.DataRoot}\n启动状态：{state.Startup?.StatusZhCn ?? "正在读取"}";
            _renderingSettings = false;
        }
        if (state.LastOperation is not null) ShowNotice(state.LastOperation.TitleZhCn,
            state.LastOperation.ExplanationZhCn + CodeSuffix(state.LastOperation.ErrorCode), state.LastOperation.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        if (state.ErrorZhCn is not null) ShowNotice("设置失败", state.ErrorZhCn + CodeSuffix(state.ErrorCode), InfoBarSeverity.Warning);
    }

    private static NumberBox Number(string header, double minimum, double maximum, double step = 1) => new()
    { Header = header, Minimum = minimum, Maximum = maximum, SmallChange = step, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, HorizontalAlignment = HorizontalAlignment.Stretch };
    private static void Add(Grid grid, FrameworkElement element, int row, int column)
    { Grid.SetRow(element, row); Grid.SetColumn(element, column); grid.Children.Add(element); }
    private static int Int(NumberBox? box, int fallback) => box is null || double.IsNaN(box.Value) ? fallback : (int)Math.Round(box.Value);
    private static double Value(NumberBox? box, double fallback) => box is null || double.IsNaN(box.Value) ? fallback : box.Value;
}