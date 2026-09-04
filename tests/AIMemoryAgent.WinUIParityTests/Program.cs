using AIMemoryAgent.Access;
using AIMemoryAgent.Presentation;
using AIMemoryAgent.Testing;

var suite = new TestSuite("WinUIParity");

suite.Add("P01_DefaultFilterCoversCorpusAndUnlimitedDate", () =>
{
    var state = LibraryFilterState.Default;
    Check.Equal(4, state.ContentTypes.Count); Check.True(state.DateFrom is null); Check.True(state.DateTo is null);
});

suite.Add("P02_ApplyFilterCarriesSourceTypeRoleAndDates", () =>
{
    var gateway = new FakeGateway(); using var controller = new LibrarySearchController(gateway);
    var filter = LibraryFilterState.Default with
    {
        Query = "needle", SearchMode = LibrarySearchMode.Fuzzy,
        ContentTypes = new HashSet<LibraryContentType> { LibraryContentType.Timeline },
        Sources = new HashSet<string> { "work" }, Roles = new HashSet<LibraryRole> { LibraryRole.User },
        DateFrom = new DateOnly(2026, 8, 1), DateTo = new DateOnly(2026, 8, 27)
    };
    controller.ApplyAsync(filter).GetAwaiter().GetResult();
    Check.Equal("needle", gateway.LastSearch!.Query); Check.True(gateway.LastSearch.Sources.Contains("work"));
    Check.True(gateway.LastSearch.ContentTypes.Contains(LibraryContentType.Timeline)); Check.True(gateway.LastSearch.Roles.Contains(LibraryRole.User));
    Check.Equal(new DateOnly(2026, 8, 1), gateway.LastSearch.DateFrom!.Value);
});

suite.Add("P03_ResetClearsQueryDatesFacetsRoleAndSort", () =>
{
    var gateway = new FakeGateway(); using var controller = new LibrarySearchController(gateway);
    controller.ApplyAsync(LibraryFilterState.Default with { Query = "x", DateFrom = DateOnly.FromDateTime(DateTime.Today),
        Sources = new HashSet<string> { "work" }, Sort = LibrarySort.Newest }).GetAwaiter().GetResult();
    controller.ResetAsync().GetAwaiter().GetResult();
    var request = gateway.LastSearch!; Check.Equal("", request.Query); Check.True(request.DateFrom is null && request.DateTo is null);
    Check.Equal(0, request.Sources.Count); Check.Equal(LibrarySort.Relevance, request.Sort);
});

suite.Add("P04_NewerSearchCancelsStaleSearch", () =>
{
    var gateway = new FakeGateway
    {
        SearchHandler = async (request, token) =>
        {
            if (request.Query == "slow") await Task.Delay(500, token);
            return FakeGateway.Response(request.Query);
        }
    };
    using var controller = new LibrarySearchController(gateway);
    var slow = controller.ApplyAsync(LibraryFilterState.Default with { Query = "slow" });
    Thread.Sleep(20);
    var fast = controller.ApplyAsync(LibraryFilterState.Default with { Query = "fast" });
    Task.WhenAll(slow, fast).GetAwaiter().GetResult();
    Check.Equal("fast", controller.State.Filter.Query); Check.Equal("fast", controller.State.Response!.Hits[0].Title);
});

suite.Add("P05_ResultOpensCenteredSixtyOneMessageWindow", () =>
{
    var gateway = new FakeGateway(); using var controller = new ConversationReaderController(gateway);
    var hit = FakeGateway.Response("needle").Hits[0];
    controller.OpenHitAsync(hit, "needle", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.Equal("m70", gateway.LastConversation!.FocusMessageId!); Check.Equal(61, gateway.LastConversation.WindowSize);
    Check.Equal(61, controller.State.Conversation!.Messages.Count); Check.Equal("m70", controller.State.FocusMessageId!);
});

suite.Add("P06_PreviousNextUsesStableMatchIdentity", () =>
{
    var gateway = new FakeGateway { Match = new ConversationMatchView("m90", 90) };
    using var controller = new ConversationReaderController(gateway);
    controller.OpenHitAsync(FakeGateway.Response("needle").Hits[0], "needle", LibrarySearchMode.Fuzzy).GetAwaiter().GetResult();
    Check.True(controller.NavigateMatchAsync(ConversationMatchDirection.Next).GetAwaiter().GetResult());
    Check.Equal("m70", gateway.LastMatch!.CurrentMessageId); Check.Equal(ConversationMatchDirection.Next, gateway.LastMatch.Direction);
    Check.Equal("m90", gateway.LastConversation!.FocusMessageId!); Check.Equal(90, gateway.LastConversation.CenterSequence!.Value);
});

suite.Add("P07_TimelineOpensReadableRecord", () =>
{
    var gateway = new FakeGateway(); using var controller = new ConversationReaderController(gateway);
    var hit = FakeGateway.Response("timeline").Hits[0] with { ContentType = LibraryContentType.Timeline, ConversationId = null, MessageId = null };
    controller.OpenHitAsync(hit, "timeline", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.Equal(ReaderPresentationKind.Record, controller.State.Kind); Check.Contains("timeline", controller.State.Record!.Body);
});

suite.Add("P08_ExactAndFuzzyHighlightingIsDeterministic", () =>
{
    var exact = LexicalHighlighting.Find("alpha needle omega", "needle", LibrarySearchMode.Exact);
    Check.Equal(1, exact.Count); Check.Equal(6, exact[0].Start); Check.Equal(6, exact[0].Length);
    var fuzzy = LexicalHighlighting.Find("alpha beta alpha", "alpha beta", LibrarySearchMode.Fuzzy);
    Check.Equal(3, fuzzy.Count); Check.Equal(0, fuzzy[0].Start); Check.Equal(6, fuzzy[1].Start);
});

suite.Add("P09_LightStatusRefreshDoesNotRunFullHealth", () =>
{
    var gateway = new FakeGateway(); using var controller = new StatusController(gateway);
    controller.RefreshLightAsync().GetAwaiter().GetResult();
    Check.Equal(1, gateway.ControlCalls); Check.Equal(0, gateway.HealthCalls);
});

suite.Add("P10_FullStatusRefreshSeparatesHealthAndControl", () =>
{
    var gateway = new FakeGateway(); using var controller = new StatusController(gateway);
    controller.RefreshFullAsync(true).GetAwaiter().GetResult();
    Check.Equal(1, gateway.HealthCalls); Check.Equal(1, gateway.ControlCalls); Check.Equal(ProductHealthLevel.Green, controller.State.Health!.Level);
});

suite.Add("P11_ManualRunUsesGatewayAndReturnsTerminalCounters", () =>
{
    var gateway = new FakeGateway(); using var controller = new StatusController(gateway);
    controller.RefreshLightAsync().GetAwaiter().GetResult(); controller.RunManualAsync(25).GetAwaiter().GetResult();
    Check.Equal(1, gateway.RunCalls); Check.Equal(25, controller.State.LastOperation!.ExtractionBatch!.Scanned);
});

suite.Add("P12_ActiveManualRunPreventsDuplicateRequest", () =>
{
    var gateway = new FakeGateway();
    gateway.Control = gateway.Control with { ManualRun = new ManualRunProgressView("run-1", "正在进行", true, true, DateTime.UtcNow,
        DateTime.UtcNow, 50, 50, 25, 1, 25, 25, 1, 0, 24, 0, 25, 25, 0, null, TimeSpan.FromSeconds(2)), CanRunNow = false };
    using var controller = new StatusController(gateway);
    controller.RefreshLightAsync().GetAwaiter().GetResult(); controller.RunManualAsync(25).GetAwaiter().GetResult();
    Check.Equal(0, gateway.RunCalls);
});

suite.Add("P13_SettingsRoundTripThroughAccessGateway", () =>
{
    var gateway = new FakeGateway(); var controller = new SettingsController(gateway);
    controller.LoadAsync().GetAwaiter().GetResult();
    controller.SaveAsync(controller.State.Settings! with { UserIdleMinutes = 7, CpuStartThresholdPercent = 31 }, false).GetAwaiter().GetResult();
    Check.Equal(7, gateway.Settings.UserIdleMinutes); Check.Equal(31, gateway.Settings.CpuStartThresholdPercent);
});

suite.Add("P14_ThemeModesExposeSystemLightDark", () =>
{
    Check.Equal(3, Enum.GetValues<AppThemeMode>().Length); Check.Equal(AppThemeMode.System, (AppThemeMode)0);
});

suite.Add("P15_LatencySeriesReportsBoundedP95", () =>
{
    var series = new UiLatencySeries(); for (var value = 1; value <= 100; value++) series.Add(TimeSpan.FromMilliseconds(value));
    Check.Equal(95d, series.Percentile95Milliseconds); Check.Equal(100, series.Count);
});

suite.Add("P16_WinUiUsesNavigationViewMicaAndChineseShell", () =>
{
    var root = RepositoryRoot(); var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "MainWindow.cs"));
    Check.Contains("NavigationView", main); Check.Contains("MicaBackdrop", main); Check.Contains("馆藏", main); Check.Contains("状态与记忆整理", main);
});

suite.Add("P17_SearchAndReaderUseRecyclingVirtualizedLists", () =>
{
    var root = RepositoryRoot(); var search = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "SearchPage.cs"));
    var reader = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "ReaderPage.cs"));
    Check.Contains("ItemsStackPanel", search); Check.Contains("ContainerContentChanging", search); Check.Contains("ScrollMode.Enabled", search);
    Check.Contains("ItemsPanel = VirtualizedItemsPanel()", reader); Check.Contains("ContainerContentChanging", reader); Check.Contains("ScrollIntoView", reader); Check.Contains("61", File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Presentation", "LibraryControllers.cs")));
});

suite.Add("P18_WinUiHasNoSynchronousGatewayOrBlockingWait", () =>
{
    var root = RepositoryRoot();
    foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "src", "AIMemoryAgent.WinUI"), "*.cs"))
    {
        var text = File.ReadAllText(path); Check.False(text.Contains(".Result", StringComparison.Ordinal));
        Check.False(text.Contains(".Wait(", StringComparison.Ordinal)); Check.False(text.Contains("GetAwaiter().GetResult", StringComparison.Ordinal));
        Check.False(text.Contains("Microsoft.Data.Sqlite", StringComparison.Ordinal));
    }
    var bootstrap = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "AppBootstrap.cs"));
    var app = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "App.xaml.cs"));
    Check.Contains("Task.Run", bootstrap); Check.Contains("await AppBootstrap.InitializeAsync", app);
});

suite.Add("P19_PresentationDependsOnlyOnAccess", () =>
{
    var root = RepositoryRoot(); var project = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Presentation", "AIMemoryAgent.Presentation.csproj"));
    Check.Contains("AIMemoryAgent.Access", project); Check.False(project.Contains("Gateway", StringComparison.Ordinal));
    Check.False(project.Contains("SearchIndex", StringComparison.Ordinal)); Check.False(project.Contains("Canonical", StringComparison.Ordinal));
});

suite.Add("P20_WinUiDoesNotReferenceFrozenWpfProjects", () =>
{
    var root = RepositoryRoot(); var project = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "AIMemoryAgent.WinUI.csproj"));
    Check.False(project.Contains("AIMemoryAgent.Library", StringComparison.Ordinal)); Check.False(project.Contains("AIMemoryAgent.Desktop", StringComparison.Ordinal));
});

suite.Add("P21_StatusUsesOneSecondLightRefreshNotFullHealth", () =>
{
    var root = RepositoryRoot(); var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "MainWindow.cs"));
    Check.Contains("TimeSpan.FromSeconds(1)", main); Check.Contains("RefreshLightAsync", main);
    var tick = main[main.IndexOf("_liveTimer.Tick", StringComparison.Ordinal)..main.IndexOf("_liveTimer.Start", StringComparison.Ordinal)];
    Check.False(tick.Contains("RefreshFullAsync", StringComparison.Ordinal));
});

suite.Add("P22_HealthDisplaysFourIndependentAgentSignals", () =>
{
    var root = RepositoryRoot(); var status = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "StatusPage.cs"));
    foreach (var value in new[] { "AgentProcessAlive", "AgentIpcReady", "AgentProtocolCompatible", "AgentHeartbeatFresh" }) Check.Contains(value, status);
});

suite.Add("P23_TrayKeepsWpfDefaultAndAddsWinUiPreview", () =>
{
    var root = RepositoryRoot(); var agent = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Agent", "Program.cs"));
    Check.Contains("打开 AI 记忆馆", agent); Check.Contains("打开 WinUI 3 迁移预览", agent); Check.Contains("FindWinUiExecutable", agent);
});

suite.Add("P24_SearchStateSurvivesReaderNavigation", () =>
{
    var gateway = new FakeGateway(); using var search = new LibrarySearchController(gateway); using var reader = new ConversationReaderController(gateway);
    var filter = LibraryFilterState.Default with { Query = "keep", Sources = new HashSet<string> { "work" }, Sort = LibrarySort.Newest };
    search.ApplyAsync(filter).GetAwaiter().GetResult(); reader.OpenHitAsync(search.State.Response!.Hits[0], "keep", LibrarySearchMode.Exact).GetAwaiter().GetResult();
    Check.Equal("keep", search.State.Filter.Query); Check.True(search.State.Filter.Sources.Contains("work")); Check.Equal(LibrarySort.Newest, search.State.Filter.Sort);
});

suite.Add("P25_FirstOpenAndClickRenderMetricsAreRecorded", () =>
{
    var root = RepositoryRoot();
    var app = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "App.xaml.cs"));
    var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "MainWindow.cs"));
    var search = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "SearchPage.cs"));
    var reader = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "ReaderPage.cs"));
    Check.Contains("gui-winui3-first-open-v1.txt", main); Check.Contains("Stopwatch.GetTimestamp()", app);
    Check.Contains("_searchUiLatency", search); Check.Contains("AfterRenderAsync", search);
    Check.Contains("_readerUiLatency", reader); Check.Contains("AfterRenderAsync", reader);
});

suite.Add("P26_UsesStableUnpackagedSelfContainedWindowsAppSdk", () =>
{
    var root = RepositoryRoot(); var project = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "AIMemoryAgent.WinUI.csproj"));
    Check.Contains("Microsoft.WindowsAppSDK\" Version=\"2.4.0", project);
    Check.Contains("<WindowsPackageType>None</WindowsPackageType>", project);
    Check.Contains("<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>", project);
    Check.Contains("<PlatformTarget>x64</PlatformTarget>", project);
});
suite.Add("P27_AppInstanceRedirectsSecondLaunchAndReleasesOnClose", () =>
{
    var root = RepositoryRoot(); var app = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "App.xaml.cs"));
    Check.Contains("AppInstance.FindOrRegisterForKey", app); Check.Contains("RedirectActivationToAsync", app);
    Check.Contains("Activated +=", app); Check.Contains("UnregisterKey", app); Check.False(app.Contains("new Mutex", StringComparison.Ordinal));
});

suite.Add("P28_MissingStartupTaskRequiresExplicitRepairAfterTermination", () =>
{
    var root = RepositoryRoot();
    var bootstrap = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "AppBootstrap.cs"));
    var agent = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Agent", "Program.cs"));
    Check.Contains("settings.StartupEnabled && !startup.Registered", bootstrap);
    Check.Contains("STARTUP_REGISTRATION_MISSING_AFTER_AGENT_TERMINATION", bootstrap);
    Check.False(bootstrap.Contains("SetStartupRegistrationAsync(true", StringComparison.Ordinal));
    Check.False(agent.Contains("--repair-startup", StringComparison.Ordinal));
});

suite.Add("P29_StartupFailureIsVisibleAndCannotLeaveSilentZombie", () =>
{
    var root = RepositoryRoot(); var app = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "App.xaml.cs"));
    Check.False(app.Contains("args.Handled = true", StringComparison.Ordinal));
    Check.Contains("AI 记忆馆暂时无法启动", app); Check.Contains("WINUI3_STARTUP_FAILED", app); Check.Contains("RecordStartupFailure(exception);", app); Check.Contains("winui-startup-failure-v1.txt", app);
    Check.Contains("AttachLifecycle", app); Check.Contains("Exit();", app);
});
suite.Add("P30_DynamicXamlDeclaresEveryUsedPrefix", () =>
{
    var root = RepositoryRoot();
    foreach (var name in new[] { "SearchPage.cs", "ReaderPage.cs", "StatusPage.cs" })
    {
        var text = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", name));
        if (text.Contains("x:", StringComparison.Ordinal))
            Check.Contains("xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"", text);
    }
});
suite.Add("P31_ThirtyUnchangedLightPollsDoNotRepublish", () =>
{
    var gateway = new FakeGateway();
    gateway.Control = gateway.Control with
    {
        Conditions = new[] { new ExtractionConditionView("cpu", "CPU", "17%", "低于 35%", true, "资源充足") }
    };
    using var controller = new StatusController(gateway);
    var changes = 0;
    controller.Changed += _ => changes++;
    for (var second = 0; second <= 30; second++)
    {
        gateway.Control = gateway.Control with { Conditions = gateway.Control.Conditions!.ToArray() };
        controller.RefreshLightAsync().GetAwaiter().GetResult();
    }
    Check.Equal(31, gateway.ControlCalls);
    Check.Equal(1, changes);
});

suite.Add("P32_UnchangedHealthCardsRetainIdentityForThirtyPolls", () =>
{
    var panel = new HealthPanelPresentation();
    ProductHealthReport Snapshot(DateTime checkedUtc) => new(ProductHealthLevel.Green, checkedUtc,
        new[]
        {
            new ProductHealthComponent("canonical", "Canonical", ProductHealthLevel.Green, "正常", null, "209 / 209"),
            new ProductHealthComponent("agent-ipc", "Agent IPC", ProductHealthLevel.Green, "IPC 已就绪", null, "四项通过")
        }, 50, 0, TimeSpan.Zero, "兼容", "未配置");

    var initial = panel.Apply(Snapshot(DateTime.UtcNow));
    var first = panel.Items[0];
    var second = panel.Items[1];
    Check.Equal(2, initial.Created);
    for (var poll = 0; poll < 30; poll++)
        Check.True(panel.Apply(Snapshot(DateTime.UtcNow.AddSeconds(poll + 1))).IsEmpty);

    Check.True(ReferenceEquals(first, panel.Items[0]));
    Check.True(ReferenceEquals(second, panel.Items[1]));
    Check.Equal(2L, panel.CardCreations);
    Check.Equal(2L, panel.CollectionMutations);
    Check.Equal(0L, panel.PropertyNotifications);
});

suite.Add("P33_OneHealthMetricUpdatesOnlyItsProperty", () =>
{
    var panel = new HealthPanelPresentation();
    var before = new ProductHealthReport(ProductHealthLevel.Green, DateTime.UtcNow,
        new[] { new ProductHealthComponent("search-index", "搜索索引", ProductHealthLevel.Green, "正常", null, "消息 11,289") },
        0, 0, TimeSpan.Zero, "兼容", "未配置");
    panel.Apply(before);
    var item = panel.Items[0];
    var properties = new List<string>();
    item.PropertyChanged += (_, args) => properties.Add(args.PropertyName ?? "");

    var after = before with
    {
        CheckedUtc = before.CheckedUtc.AddSeconds(1),
        Components = new[] { before.Components[0] with { ExplanationZhCn = "消息 11,294" } }
    };
    var diff = panel.Apply(after);

    Check.True(ReferenceEquals(item, panel.Items[0]));
    Check.Equal(0, diff.Created);
    Check.Equal(0, diff.Removed);
    Check.Equal(0, diff.Moved);
    Check.Equal(1, diff.ChangedProperties);
    Check.Equal(1, properties.Count);
    Check.Equal("Explanation", properties[0]);
});

suite.Add("P34_HealthItemsSourceIsAssignedOnceAndNeverRebuilt", () =>
{
    var root = RepositoryRoot();
    var status = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "StatusPage.cs"));
    Check.Equal(1, status.Split("_healthComponents.ItemsSource =", StringSplitOptions.None).Length - 1);
    var render = status[status.IndexOf("private void RenderStatusState", StringComparison.Ordinal)..status.IndexOf("private static string Mark", StringComparison.Ordinal)];
    Check.False(render.Contains("ItemsSource =", StringComparison.Ordinal));
    Check.False(render.Contains(".Clear(", StringComparison.Ordinal));
    Check.False(render.Contains("new HealthComponent", StringComparison.Ordinal));
    Check.False(render.Contains("Opacity =", StringComparison.Ordinal));
});

suite.Add("P35_StatusEventsAreCoalescedIntoLowPriorityUiUpdates", () =>
{
    var root = RepositoryRoot();
    var main = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "MainWindow.cs"));
    Check.Contains("_statusController.Changed += QueueStatusRender", main);
    Check.Contains("_pendingStatusState = state", main);
    Check.Contains("DispatcherQueuePriority.Low, DrainStatusRender", main);
    Check.Contains("_pages[page] = content", main);
});

suite.Add("P36_PassiveHealthRenderPreservesNavigationFocusAndScroll", () =>
{
    var root = RepositoryRoot();
    var status = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "StatusPage.cs"));
    var render = status[status.IndexOf("private void RenderStatusState", StringComparison.Ordinal)..status.IndexOf("private static string Mark", StringComparison.Ordinal)];
    foreach (var forbidden in new[] { "_contentHost", "SelectedItem", "ScrollToVerticalOffset", "ChangeView(", ".Focus(" })
        Check.False(render.Contains(forbidden, StringComparison.Ordinal));
});

suite.Add("P37_ManualProgressCountersRemainMonotonic", () =>
{
    var start = new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc);
    var tracker = new ManualProgressTracker();
    tracker.Observe(ManualSnapshot(start, 20, 2), true, start.AddSeconds(2));
    var stale = tracker.Observe(ManualSnapshot(start, 10, 3), true, start.AddSeconds(3))!;
    Check.Equal(20, stale.Snapshot.DurableCompleted);
    Check.Equal(20, stale.Snapshot.Scanned);
});

suite.Add("P38_ManualTargetDenominatorIsImmutable", () =>
{
    var start = new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc);
    var tracker = new ManualProgressTracker();
    tracker.Observe(ManualSnapshot(start, 0, 0, target: 100), true, start);
    var changed = tracker.Observe(ManualSnapshot(start, 25, 5, target: 200), true, start.AddSeconds(5))!;
    Check.Equal(100, changed.Snapshot.TargetAtStart);
    Check.True(Math.Abs(changed.Percentage - 25d) < 0.001);
});

suite.Add("P39_ThroughputUsesTenSecondRollingDurableDelta", () =>
{
    var start = new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc);
    var tracker = new ManualProgressTracker();
    tracker.Observe(ManualSnapshot(start, 0, 0), true, start);
    var moving = tracker.Observe(ManualSnapshot(start, 25, 5), true, start.AddSeconds(5))!;
    Check.True(Math.Abs(moving.Rate.CurrentItemsPerSecond - 5d) < 0.001);
    Check.True(Math.Abs(moving.Rate.AverageItemsPerSecond - 5d) < 0.001);
    var stopped = tracker.Observe(ManualSnapshot(start, 25, 8), true, start.AddSeconds(8))!;
    Check.Equal(0d, stopped.Rate.CurrentItemsPerSecond);
    Check.Contains("耐久批次", stopped.Rate.NoProgressReasonZhCn!);
});

suite.Add("P40_ManualEtaIsRealAndUnavailableWhenPaused", () =>
{
    var start = new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc);
    var tracker = new ManualProgressTracker();
    tracker.Observe(ManualSnapshot(start, 0, 0), true, start);
    var moving = tracker.Observe(ManualSnapshot(start, 25, 5), true, start.AddSeconds(5))!;
    Check.Equal(TimeSpan.FromSeconds(15), moving.Rate.Eta!.Value);
    var paused = tracker.Observe(ManualSnapshot(start, 25, 6, stalled: true), true, start.AddSeconds(6))!;
    Check.True(paused.Rate.Eta is null);
    Check.Equal("暂无法估算", paused.Rate.EtaZhCn);
    Check.Equal(0d, paused.Rate.CurrentItemsPerSecond);
});

suite.Add("P41_AutoThroughputHasNoFakePercentage", () =>
{
    var start = new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc);
    var tracker = new AutoProgressTracker();
    tracker.Observe(AutoSnapshot(start, 0, 0), 100, true, start);
    var moving = tracker.Observe(AutoSnapshot(start, 10, 5), 90, true, start.AddSeconds(5));
    Check.True(Math.Abs(moving.Rate.CurrentItemsPerSecond - 2d) < 0.001);
    Check.Equal(10, moving.Snapshot!.DurableCompleted);
    Check.Equal(90, moving.CurrentPending);
    var root = RepositoryRoot();
    var contract = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.Access", "LibraryContracts.cs"));
    var block = contract[contract.IndexOf("public sealed record AutoExtractionProgressView", StringComparison.Ordinal)..contract.IndexOf("public sealed record AgentIpcHealthView", StringComparison.Ordinal)];
    Check.False(block.Contains("TargetAtStart", StringComparison.Ordinal));
    Check.False(block.Contains("Percentage", StringComparison.Ordinal));
});

suite.Add("P42_IpcDisconnectPreservesLastDurableProgress", () =>
{
    var start = new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc);
    var tracker = new ManualProgressTracker();
    tracker.Observe(ManualSnapshot(start, 25, 5), true, start.AddSeconds(5));
    var disconnected = tracker.Observe(null, false, start.AddSeconds(6))!;
    Check.Equal("run-1", disconnected.Snapshot.RunId!);
    Check.Equal(25, disconnected.Snapshot.DurableCompleted);
    Check.Equal(100, disconnected.Snapshot.TargetAtStart);
    Check.True(disconnected.Snapshot.ConnectionInterrupted);
    Check.Equal(0d, disconnected.Rate.CurrentItemsPerSecond);
});

suite.Add("P43_ReconnectResumesSameRunAndCounters", () =>
{
    var start = new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc);
    var tracker = new ManualProgressTracker();
    tracker.Observe(ManualSnapshot(start, 25, 5), true, start.AddSeconds(5));
    tracker.Observe(null, false, start.AddSeconds(6));
    var resumed = tracker.Observe(ManualSnapshot(start, 30, 7), true, start.AddSeconds(7))!;
    Check.Equal("run-1", resumed.Snapshot.RunId!);
    Check.Equal(30, resumed.Snapshot.DurableCompleted);
    Check.Equal(100, resumed.Snapshot.TargetAtStart);
    Check.False(resumed.Snapshot.ConnectionInterrupted);
});

suite.Add("P44_AgentUnavailableIsExplicitAndControlsStayDisabled", () =>
{
    var root = RepositoryRoot();
    var status = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "StatusPage.cs"));
    Check.Contains("后台 Agent 未运行，当前无法进行记忆整理。", status);
    Check.Contains("运行 Agent 诊断", status);
    Check.Contains("agentReady && extraction.CanRunNow", status);
    Check.Contains("agentReady && extraction.CanStopManual", status);
    var render = status[status.IndexOf("private void RenderStatusState", StringComparison.Ordinal)..status.IndexOf("private static string Mark", StringComparison.Ordinal)];
    Check.False(render.Contains("new ProgressBar", StringComparison.Ordinal));
    Check.False(render.Contains("new TextBlock", StringComparison.Ordinal));
});

suite.Add("P45_SecurityTerminationGuidanceAndStableAgentPathAreExplicit", () =>
{
    var root = RepositoryRoot();
    var status = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "StatusPage.cs"));
    var bootstrap = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "AppBootstrap.cs"));
    Check.Contains("后台 Agent 可能被安全软件阻止或隔离", status);
    Check.Contains("AGENT_EXECUTABLE_MISSING_OR_QUARANTINED", status);
    Check.Contains("\"app\", \"current\", \"agent\", \"AIMemoryAgent.Agent.exe\"", bootstrap);
    Check.False(bootstrap.Contains("\"src\", \"AIMemoryAgent.Agent\", \"bin\"", StringComparison.Ordinal));
});

suite.Add("P46_HealthCardsAvoidNestedVirtualizationDuringLiveProgress", () =>
{
    var root = RepositoryRoot();
    var status = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "StatusPage.cs"));
    var start = status.IndexOf("Text = \"数据与 Agent 健康\"", StringComparison.Ordinal);
    var end = status.IndexOf("Text = \"整理控制\"", start, StringComparison.Ordinal);
    var healthBuild = status[start..end];
    Check.Contains("private ItemsControl? _healthComponents", status);
    Check.Contains("new ItemsControl", healthBuild);
    Check.Contains("ItemsPanel = StableHealthItemsPanel()", healthBuild);
    Check.Contains("<StackPanel/>", status);
    Check.False(healthBuild.Contains("new ListView", StringComparison.Ordinal));
    Check.False(healthBuild.Contains("VirtualizedItemsPanel", StringComparison.Ordinal));
});

suite.Add("P47_LightProgressRendersNeverTouchUnchangedHealth", () =>
{
    var root = RepositoryRoot();
    var status = File.ReadAllText(Path.Combine(root, "src", "AIMemoryAgent.WinUI", "StatusPage.cs"));
    var render = status[status.IndexOf("private void RenderStatusState", StringComparison.Ordinal)..status.IndexOf("private void RenderManualProgress", StringComparison.Ordinal)];
    Check.Contains("!ReferenceEquals(state.Health, _lastRenderedHealth)", render);
    Check.Contains("_lastRenderedHealth = state.Health", render);
    Check.Contains("_healthPanel.Apply(state.Health)", render);
});

suite.Add("P48_AuthoritativeModeIgnoresStaleCycleTelemetry", () =>
{
    var pausedTelemetry = AutoSnapshot(DateTime.UtcNow, 0, 0, active: false, blockedReason: "EXTRACTION_PAUSED_BY_USER");
    var runningTelemetry = AutoSnapshot(DateTime.UtcNow, 4, 4, active: true);
    var automatic = new ExtractionControlView("自动整理", "已暂停", 10, false, true, false, true, null,
        AutoProgress: pausedTelemetry);
    var paused = automatic with { ModeZhCn = "已暂停整理", StateZhCn = "正在自动整理", IsPaused = true,
        CanPause = false, CanResume = true, AutoProgress = runningTelemetry };

    Check.Equal("自动整理", ExtractionModeProjection.UserModeZhCn(automatic));
    Check.Equal("已暂停整理", ExtractionModeProjection.UserModeZhCn(paused));
    Check.True(automatic.AutoProgress is not null && paused.AutoProgress is not null);
    Check.Equal("EXTRACTION_PAUSED_BY_USER", automatic.AutoProgress!.BlockedReason!);
    Check.True(paused.AutoProgress!.IsActive);
});

suite.Add("P49_PauseResumeDoesNotLetOldTelemetryReverseMode", () =>
{
    var stale = AutoSnapshot(DateTime.UtcNow, 1, 1, active: true, blockedReason: "EXTRACTION_PAUSED_BY_USER");
    var paused = new ExtractionControlView("已暂停整理", "已暂停", 2, true, false, true, false, null, AutoProgress: stale);
    var resumed = paused with { ModeZhCn = "自动整理", IsPaused = false, CanPause = true, CanResume = false };

    Check.Equal("已暂停整理", ExtractionModeProjection.UserModeZhCn(paused));
    Check.Equal("自动整理", ExtractionModeProjection.UserModeZhCn(resumed));
    Check.True(resumed.AutoProgress!.IsActive);
});

return suite.Run();

static string RepositoryRoot()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null)
    {
        if (File.Exists(Path.Combine(directory.FullName, "AIMemoryAgent.sln"))) return directory.FullName;
        directory = directory.Parent;
    }
    throw new DirectoryNotFoundException("Repository root not found.");
}

static ManualRunProgressView ManualSnapshot(DateTime startedUtc, int completed, int elapsedSeconds,
    int target = 100, bool active = true, bool stalled = false, bool interrupted = false) => new(
    "run-1",
    stalled ? "进度停滞，正在恢复" : active ? "正在进行" : "已完成",
    active,
    active && !interrupted,
    startedUtc,
    startedUtc.AddSeconds(elapsedSeconds),
    target,
    target,
    25,
    completed == 0 ? 0 : (completed - 1) / 25 + 1,
    completed,
    completed,
    0,
    0,
    completed,
    0,
    completed,
    Math.Max(0, target - completed),
    0,
    null,
    TimeSpan.FromSeconds(elapsedSeconds),
    interrupted ? "连接中断" : "IPC 已就绪",
    completed > 0 ? startedUtc.AddSeconds(elapsedSeconds) : null,
    interrupted,
    "手动整理",
    active ? "已持有" : "已释放",
    stalled);

static AutoExtractionProgressView AutoSnapshot(DateTime startedUtc, int completed, int elapsedSeconds,
    bool active = true, string? blockedReason = null) => new(
    "cycle-1",
    active ? "正在进行" : "已完成",
    active,
    startedUtc,
    startedUtc.AddSeconds(elapsedSeconds),
    25,
    completed == 0 ? 0 : 1,
    completed,
    0,
    0,
    completed,
    0,
    completed,
    100,
    Math.Max(0, 100 - completed),
    blockedReason,
    TimeSpan.FromSeconds(elapsedSeconds),
    completed > 0 ? startedUtc.AddSeconds(elapsedSeconds) : null,
    false);
