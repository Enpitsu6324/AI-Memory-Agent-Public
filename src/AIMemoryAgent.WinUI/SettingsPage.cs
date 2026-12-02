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
    private ToggleSwitch? _closeToTrayToggle;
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
    private TextBox? _webExportDirectory;
    private TextBox? _vaultDirectory;
    private TextBlock? _settingsDataRoot;
    private ProgressRing? _settingsBusy;
    private Button? _migrateMemory;
    private Button? _saveSettings;
    private Button? _cancelMemoryMigration;
    private Button? _cancelVaultSwitch;
    private TextBlock? _memoryMigrationProgress;
    private TextBlock? _vaultSwitchProgress;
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
            await SaveThemeAsync(mode);
        };
        panel.Children.Add(Card(_themeCombo));
        _closeToTrayToggle = new ToggleSwitch
        {
            Header = "Close window | 关闭窗口",
            OnContent = "缩到托盘",
            OffContent = "退出程序"
        };
        panel.Children.Add(Card(_closeToTrayToggle));

        var exportRow = new Grid { ColumnSpacing = 8 };
        exportRow.ColumnDefinitions.Add(new ColumnDefinition());
        exportRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _webExportDirectory = new TextBox
        {
            Header = "Web export directory | 网页导出目录",
            PlaceholderText = "留空可关闭网页导出采集"
        };
        var browse = new Button { Content = "浏览…", VerticalAlignment = VerticalAlignment.Bottom };
        browse.Click += async (_, _) => await BrowseFolderAsync(_webExportDirectory);
        Add(exportRow, _webExportDirectory, 0, 0);
        Add(exportRow, browse, 0, 1);
        panel.Children.Add(Card(exportRow));

        var vaultRow = new Grid { ColumnSpacing = 8 };
        vaultRow.ColumnDefinitions.Add(new ColumnDefinition());
        vaultRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _vaultDirectory = new TextBox { Header = "Memory vault | 记忆库目录", PlaceholderText = "留空使用数据目录下的 vault" };
        var browseVault = new Button { Content = "浏览…", VerticalAlignment = VerticalAlignment.Bottom };
        browseVault.Click += async (_, _) => await BrowseFolderAsync(_vaultDirectory);
        Add(vaultRow, _vaultDirectory, 0, 0);
        Add(vaultRow, browseVault, 0, 1);
        var vaultCard = new StackPanel { Spacing = 8 };
        vaultCard.Children.Add(vaultRow);
        vaultCard.Children.Add(new TextBlock { Text = "记忆以明文同步到云盘。使用 Google Drive 时请选择“镜像文件”。",
            TextWrapping = TextWrapping.Wrap });
        _migrateMemory = new Button { Content = "一键迁移现有记忆" };
        _migrateMemory.Click += async (_, _) => await MigrateMemoryFromUiAsync(_migrateMemory);
        _cancelMemoryMigration = new Button { Content = "取消迁移", Visibility = Visibility.Collapsed };
        _cancelMemoryMigration.Click += (_, _) => _statusController.CancelOperation(LibraryOperationProgress.MemoryMigration);
        var migrationButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        migrationButtons.Children.Add(_migrateMemory);
        migrationButtons.Children.Add(_cancelMemoryMigration);
        _memoryMigrationProgress = ModelText("");
        vaultCard.Children.Add(migrationButtons);
        vaultCard.Children.Add(_memoryMigrationProgress);
        panel.Children.Add(Card(vaultCard));
        panel.Children.Add(BuildModelSettingsCard());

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
        _intensityCombo.SelectionChanged += (_, _) =>
        {
            if (_renderingSettings || _intensityCombo.SelectedIndex is < 0 or 3 || _settingsController.State.Settings is not { } current) return;
            var preset = ProductSettingsDefaults.ApplyIntensity(current, (ExtractionIntensity)_intensityCombo.SelectedIndex);
            _renderingSettings = true;
            _idleMinutes.Value = preset.UserIdleMinutes; _cpuStart.Value = preset.CpuStartThresholdPercent; _cpuPause.Value = preset.CpuPauseThresholdPercent;
            _renderingSettings = false;
        };
        foreach (var box in new[] { _idleMinutes, _cpuStart, _cpuPause, _startDuration, _pauseDuration, _minimumMemory, _memoryPressure })
            box.ValueChanged += (_, _) => { if (!_renderingSettings) _intensityCombo.SelectedIndex = (int)ExtractionIntensity.Custom; };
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
        _startupToggle = new ToggleSwitch { Header = "登录后启动后台维护", OnContent = "开", OffContent = "关" };
        _settingsDataRoot = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.7 };
        startupCard.Children.Add(_startupToggle); startupCard.Children.Add(_settingsDataRoot); panel.Children.Add(Card(startupCard));

        var action = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        _saveSettings = new Button { Content = "保存设置", MinWidth = 110 };
        _cancelVaultSwitch = new Button { Content = "取消切换", Visibility = Visibility.Collapsed };
        _cancelVaultSwitch.Click += (_, _) =>
        {
            if (_statusController.State.ModelEstimate is { ForSettings: true, IsRunning: true })
                _statusController.CancelModelEstimate();
            else _statusController.CancelOperation(LibraryOperationProgress.VaultSwitch);
        };
        var reload = new Button { Content = "重新读取" };
        _settingsBusy = new ProgressRing { Width = 24, Height = 24 };
        _saveSettings.Click += async (_, _) => await SaveSettingsFromUiAsync();
        reload.Click += async (_, _) => await _settingsController.LoadAsync(_lifetime.Token);
        action.Children.Add(_saveSettings); action.Children.Add(reload); action.Children.Add(_cancelVaultSwitch);
        action.Children.Add(_settingsBusy); panel.Children.Add(action);
        _vaultSwitchProgress = ModelText("");
        panel.Children.Add(_vaultSwitchProgress);
        return Scroll(panel);
    }

    private async Task SaveThemeAsync(AppThemeMode mode)
    {
        try { await _themeStore.SaveAsync(mode, _lifetime.Token); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!_lifetime.IsCancellationRequested)
                ShowNotice("主题设置未保存", "无法保存主题偏好。", InfoBarSeverity.Warning);
        }
    }

    private async Task SaveSettingsFromUiAsync()
    {
        var current = _settingsController.State.Settings;
        if (current is null) return;
        var mode = _policyCombo?.SelectedIndex switch { 1 => ExtractionPolicyMode.IdleOnly, 2 => ExtractionPolicyMode.ManualOnly, _ => ExtractionPolicyMode.LightLoad };
        var intensity = _intensityCombo?.SelectedIndex switch { 0 => ExtractionIntensity.Conservative, 1 => ExtractionIntensity.Balanced, 2 => ExtractionIntensity.Aggressive, _ => ExtractionIntensity.Custom };
        var names = (_heavyProcesses?.Text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToArray();
        var model = ReadModelSettings(current.ModelExtraction ?? new());
        var vaultRoot = _vaultDirectory?.Text ?? current.VaultRoot;
        if (!await ConfirmModelStartAsync(current, model, vaultRoot)) return;
        var settings = current with
        {
            ModelExtraction = model,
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
            HeavyProcessNames = names,
            WebExportDirectory = _webExportDirectory?.Text ?? current.WebExportDirectory,
            VaultRoot = vaultRoot,
            CloseToTray = _closeToTrayToggle?.IsOn ?? current.CloseToTray
        };
        await _settingsController.SaveAsync(settings, _startupToggle?.IsOn == true, _lifetime.Token);
        _statusController.RefreshOperationProgress();
        if (!string.Equals(current.VaultRoot, _settingsController.State.Settings?.VaultRoot, StringComparison.OrdinalIgnoreCase))
            await _searchController.RefreshAfterVaultSwitchAsync(_lifetime.Token);
    }

    private async Task MigrateMemoryFromUiAsync(Button button)
    {
        var settings = _settingsController.State.Settings;
        if (settings is null) return;
        var target = string.IsNullOrWhiteSpace(_vaultDirectory?.Text) ? System.IO.Path.Combine(settings.DataRoot, "vault")
            : _vaultDirectory.Text.Trim();
        button.IsEnabled = false;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = button.XamlRoot,
                Title = "迁移现有记忆",
                Content = $"将本机旧记忆复制到：\n{target}\n\n迁移后点击“保存设置”可切换到此记忆库。",
                PrimaryButtonText = "迁移",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var result = await _gateway.MigrateMemoryAsync(target, _lifetime.Token);
            _statusController.RefreshOperationProgress();
            if (!_lifetime.IsCancellationRequested)
                ShowNotice(result.TitleZhCn, result.ExplanationZhCn + CodeSuffix(result.ErrorCode),
                    result.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally { button.IsEnabled = true; }
    }

    private async Task BrowseFolderAsync(TextBox input)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd);
            var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(windowId);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null && !_lifetime.IsCancellationRequested) input.Text = folder.Path;
        }
        catch (Exception)
        {
            if (!_lifetime.IsCancellationRequested)
                ShowNotice("无法浏览文件夹", "可以直接输入目录。", InfoBarSeverity.Warning);
        }
    }

    private void RenderSettingsState(SettingsPresentationState state)
    {
        if (_themeCombo is null) return;
        _settingsBusy!.IsActive = state.IsBusy;
        RenderSettingsProgress(_statusController.State);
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
            _webExportDirectory!.Text = settings.WebExportDirectory ?? "";
            _vaultDirectory!.Text = settings.VaultRoot ?? "";
            RenderModelSettings(settings.ModelExtraction ?? new());
            _startupToggle!.IsOn = state.Startup?.Enabled == true;
            _closeToTrayToggle!.IsOn = settings.CloseToTray != false;
            _startupToggle.IsEnabled = state.Startup?.CanChange != false;
            _settingsDataRoot!.Text = $"数据目录（只读）：{settings.DataRoot}\n启动状态：{state.Startup?.StatusZhCn ?? "正在读取"}";
            _renderingSettings = false;
        }
        if (state.LastOperation is not null) ShowNotice(state.LastOperation.TitleZhCn,
            state.LastOperation.ExplanationZhCn + CodeSuffix(state.LastOperation.ErrorCode), state.LastOperation.Succeeded ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        if (state.ErrorZhCn is not null) ShowNotice("设置失败", state.ErrorZhCn + CodeSuffix(state.ErrorCode), InfoBarSeverity.Warning);
    }

    private void RenderSettingsProgress(StatusPresentationState state)
    {
        if (_saveSettings is null) return;
        var migration = state.Operations?.FirstOrDefault(value => value.Key == LibraryOperationProgress.MemoryMigration);
        var switching = state.Operations?.FirstOrDefault(value => value.Key == LibraryOperationProgress.VaultSwitch);
        var estimate = state.ModelEstimate;
        var measuring = estimate is { ForSettings: true, IsRunning: true };
        var busy = _settingsController.State.IsBusy || migration?.IsRunning == true || switching?.IsRunning == true || measuring;
        SetEnabled(_saveSettings, !busy);
        SetEnabled(_migrateMemory!, !busy);
        Render(migration, _memoryMigrationProgress!, _cancelMemoryMigration!);
        if (measuring)
        {
            SetContent(_cancelVaultSwitch!, "取消测算");
            _cancelVaultSwitch!.Visibility = estimate!.IsCancelling ? Visibility.Collapsed : Visibility.Visible;
            _vaultSwitchProgress!.Visibility = Visibility.Visible;
            SetText(_vaultSwitchProgress, estimate.IsCancelling ? "正在取消测算。"
                : estimate.Progress is { } scan ? $"正在测算新设置。已扫描 {scan.Scanned:N0} 个对话，共 {scan.Total:N0} 个。"
                : "正在为新设置读取对话清单。");
        }
        else
        {
            SetContent(_cancelVaultSwitch!, "取消切换");
            Render(switching, _vaultSwitchProgress!, _cancelVaultSwitch!);
        }

        static void Render(LibraryOperationProgress? progress, TextBlock text, Button cancel)
        {
            SetText(text, progress is null ? "" : progress.IsRunning ? progress.StepZhCn
                : $"{progress.OutcomeZhCn}用时 {progress.Elapsed?.TotalSeconds:N1} 秒。");
            text.Visibility = progress is null ? Visibility.Collapsed : Visibility.Visible;
            cancel.Visibility = progress?.CanCancel == true ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static NumberBox Number(string header, double minimum, double maximum, double step = 1) => new()
    { Header = header, Minimum = minimum, Maximum = maximum, SmallChange = step, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, HorizontalAlignment = HorizontalAlignment.Stretch };
    private static void Add(Grid grid, FrameworkElement element, int row, int column)
    { Grid.SetRow(element, row); Grid.SetColumn(element, column); grid.Children.Add(element); }
    private static int Int(NumberBox? box, int fallback) => box is null || double.IsNaN(box.Value) ? fallback : (int)Math.Round(box.Value);
    private static double Value(NumberBox? box, double fallback) => box is null || double.IsNaN(box.Value) ? fallback : box.Value;
}
