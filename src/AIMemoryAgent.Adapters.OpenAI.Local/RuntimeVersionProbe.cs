using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace AIMemoryAgent.Adapters.OpenAI.Local;

public sealed class RuntimeVersionProbe
{
    public RuntimeFingerprint Read()
    {
        var adapter = typeof(RuntimeVersionProbe).Assembly.GetName().Version?.ToString() ?? "unknown";
        var observed = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in new[] { "ChatGPT", "Codex" })
        {
            TryReadProcessVersion(name, observed);
        }

        var components = new[]
        {
            "adapter:" + adapter,
            "runtime:" + Environment.Version,
            "os:" + RuntimeInformation.OSDescription
        }.Concat(observed.Select(pair => $"client:{pair.Key}:{pair.Value}"));

        return new RuntimeFingerprint(
            adapter,
            Environment.Version.ToString(),
            RuntimeInformation.OSDescription,
            observed,
            Sanitization.Fingerprint(components));
    }

    private static void TryReadProcessVersion(string processName, IDictionary<string, string> destination)
    {
        try
        {
            var version = Process.GetProcessesByName(processName)
                .Select(process =>
                {
                    using (process)
                    {
                        try { return process.MainModule?.FileVersionInfo.FileVersion; }
                        catch { return null; }
                    }
                })
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            if (!string.IsNullOrWhiteSpace(version))
            {
                destination[processName] = version;
            }
        }
        catch
        {
            // Version observation is optional and must never prevent read-only source discovery.
        }
    }
}
