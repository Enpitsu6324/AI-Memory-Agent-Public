using AIMemoryAgent.Access;
using AIMemoryAgent.Gateway;
using Microsoft.UI.Xaml;

namespace AIMemoryAgent.WinUI;

internal sealed record WinUiBootstrapState(
    IAIMemoryLibraryGateway Gateway,
    ProductPaths Paths,
    string InitialPage,
    UserOperationResult? StartupRepair);

internal static class AppBootstrap
{
    public static Task<WinUiBootstrapState> InitializeAsync(string[] args, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var paths = ProductPaths.Resolve(Value(args, "--data-root"));
        var gateway = new AIMemoryLibraryGateway(paths, FindAgentExecutable(), Value(args, "--codex-home"), isAgentHost: false);
        var settings = await gateway.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var startup = await gateway.GetStartupRegistrationAsync(cancellationToken).ConfigureAwait(false);
        UserOperationResult? startupRepair = null;
        if (settings.StartupEnabled && !startup.Registered)
            startupRepair = new UserOperationResult(false, "后台自动启动需要修复",
                "登录启动任务不存在。为避免安全软件终止后的反复重建，程序不会自动修复；请先检查安全软件事件，再在设置中明确重新启用。",
                "STARTUP_REGISTRATION_MISSING_AFTER_AGENT_TERMINATION");
        return new WinUiBootstrapState(gateway, paths, Value(args, "--page") ?? "search", startupRepair);
    }, cancellationToken);

    public static Window CreateWindow(WinUiBootstrapState bootstrap, long startupTimestamp) =>
        new MainWindow(bootstrap.Gateway, bootstrap.Paths.ControlRoot, bootstrap.InitialPage, startupTimestamp, bootstrap.StartupRepair);

    private static string FindAgentExecutable()
    {
        var configured = Environment.GetEnvironmentVariable("AIMEMORY_AGENT_PATH");
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
        var beside = Path.Combine(AppContext.BaseDirectory, "AIMemoryAgent.Agent.exe");
        if (File.Exists(beside)) return beside;
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AI Memory Agent", "app", "current", "agent", "AIMemoryAgent.Agent.exe");
    }

    private static string? Value(string[] args, string name)
    {
        var index = Array.FindIndex(args, item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
