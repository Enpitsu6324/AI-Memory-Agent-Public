using AIMemoryAgent.Access;
using AIMemoryAgent.Gateway;

namespace AIMemoryAgent.WinUI;

internal sealed record WinUiBootstrapState(
    AIMemoryLibraryGateway Gateway,
    ProductPaths Paths,
    string InitialPage,
    UserOperationResult? StartupRepair,
    bool CloseToTray);

internal static class AppBootstrap
{
    public static ProductPaths ResolvePaths(string[] args) =>
        ProductPaths.Resolve(Value(args, "--data-root"));

    public static Task<WinUiBootstrapState> InitializeAsync(string[] args, ProductPaths paths, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startupRegistrar = RunStartupRegistrar.ForLaunch(Environment.ProcessPath!, args.Skip(1),
            Environment.GetEnvironmentVariable("AIMEMORY_DATA_ROOT"));
        var gateway = new AIMemoryLibraryGateway(paths, Value(args, "--codex-home"), resetAutoStabilityOnStartup: true,
            startupRegistrar: startupRegistrar, promptRules: ModelPromptRules.LoadInstalled());
        var settings = await gateway.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var startup = await gateway.GetStartupRegistrationAsync(cancellationToken).ConfigureAwait(false);
        UserOperationResult? startupRepair = null;
        if (settings.StartupEnabled && !startup.Enabled)
            startupRepair = startup.State switch
            {
                StartupRegistrationState.Unknown => new UserOperationResult(false, "无法确认后台自动启动", startup.StatusZhCn,
                    startup.ErrorCode ?? "STARTUP_QUERY_FAILED"),
                StartupRegistrationState.DisabledByUser or StartupRegistrationState.DisabledByPolicy =>
                    new UserOperationResult(false, "后台自动启动未启用", startup.StatusZhCn,
                        startup.ErrorCode ?? "STARTUP_STATE_AUTHORITATIVE"),
                _ when !startup.Registered => new UserOperationResult(false, "后台自动启动需要修复",
                    "登录启动项不存在；可在设置中明确启用。",
                    "STARTUP_MISSING"),
                _ => new UserOperationResult(false, "后台自动启动未启用",
                    "登录启动当前未启用；程序不会自动改写，请在设置中明确启用。", "STARTUP_REGISTRATION_DISABLED")
            };
        return new WinUiBootstrapState(gateway, paths, Value(args, "--page") ?? "search", startupRepair, settings.CloseToTray != false);
    }, cancellationToken);

    public static MainWindow CreateWindow(WinUiBootstrapState bootstrap, long startupTimestamp) =>
        new(bootstrap.Gateway, bootstrap.Paths.ControlRoot, bootstrap.InitialPage, startupTimestamp, bootstrap.StartupRepair, bootstrap.CloseToTray);

    private static string? Value(string[] args, string name)
    {
        var index = Array.FindIndex(args, item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
