using System.Text.Json;
using AIMemoryAgent.Presentation;

namespace AIMemoryAgent.WinUI;

internal sealed class ThemePreferenceStore
{
    private readonly string _path;
    public ThemePreferenceStore(string controlRoot) => _path = Path.Combine(controlRoot, "winui-theme-v1.json");

    public Task<AppThemeMode> LoadAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!File.Exists(_path)) return AppThemeMode.System;
            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            var value = document.RootElement.GetProperty("theme").GetString();
            return Enum.TryParse<AppThemeMode>(value, true, out var mode) ? mode : AppThemeMode.System;
        }
        catch { return AppThemeMode.System; }
    }, cancellationToken);

    public Task SaveAsync(AppThemeMode mode, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new { schemaVersion = 1, theme = mode.ToString() }));
        File.Move(temporary, _path, true);
    }, cancellationToken);
}

internal sealed record SearchResultItem(
    AIMemoryAgent.Access.SearchHit Hit,
    string Title,
    string Meta,
    string Snippet,
    string TypeZhCn);

internal sealed record ConversationMessageItem(
    AIMemoryAgent.Access.ConversationMessageView Message,
    string RoleZhCn,
    string TimeZhCn,
    string Body,
    string FocusZhCn);

internal sealed record FacetOption(string Key, string Display, bool Selected);
