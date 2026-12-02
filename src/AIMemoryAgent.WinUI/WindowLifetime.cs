using System.Security.Cryptography;
using System.Text;

namespace AIMemoryAgent.WinUI;

internal static class WindowLifetime
{
    public static string InstanceKey(string dataRoot)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot)).ToUpperInvariant();
        return "AI-Memory-WinUI-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    public static bool HideOnClose(bool closeToTray, bool trayPresent) => closeToTray && trayPresent;
}
