using System.IO;
using System.Diagnostics;
using System.Windows;
using AIMemoryAgent.Gateway;
using AIMemoryAgent.Library;

namespace AIMemoryAgent.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        using var mutex = new Mutex(true, "Local\\AI-Memory-Library-v1", out var first);
        if (!first)
        {
            MessageBox.Show("AI 记忆馆已经打开。", "AI 记忆馆", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dataRoot = Value(args, "--data-root");
        var page = Value(args, "--page") ?? "search";
        var codexHome = Value(args, "--codex-home");
        var paths = ProductPaths.Resolve(dataRoot);
        var gateway = new AIMemoryLibraryGateway(paths, FindAgentExecutable(), codexHome, isAgentHost: false);
        var watch = Stopwatch.StartNew();
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.DispatcherUnhandledException += (_, eventArgs) =>
        {
            MessageBox.Show("界面遇到未处理错误，但原始归档和标准对话不会因此删除。\n\n错误代码：GUI_UNHANDLED_ERROR", "AI 记忆馆", MessageBoxButton.OK, MessageBoxImage.Error);
            eventArgs.Handled = true;
        };
        var window = new MainWindow(gateway, page);
        window.ContentRendered += (_, _) => WriteFirstOpenMetric(paths.ControlRoot, watch.Elapsed);
        app.Run(window);
    }

    private static string FindAgentExecutable()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "AIMemoryAgent.Agent.exe");
        if (File.Exists(beside)) return beside;
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "AIMemoryAgent.Agent", "bin", "Release", "net8.0-windows", "AIMemoryAgent.Agent.exe");
            if (File.Exists(candidate)) return candidate;
            directory = directory.Parent;
        }
        return beside;
    }

    private static void WriteFirstOpenMetric(string controlRoot, TimeSpan elapsed)
    {
        try
        {
            Directory.CreateDirectory(controlRoot);
            File.WriteAllText(Path.Combine(controlRoot, "gui-first-open-v1.txt"), elapsed.TotalMilliseconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
        }
        catch { }
    }

    private static string? Value(string[] args, string name)
    {
        var index = Array.FindIndex(args, item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}