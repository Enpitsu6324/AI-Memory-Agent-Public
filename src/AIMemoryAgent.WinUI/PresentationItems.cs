using System.Text.Json;
using AIMemoryAgent.Access;
using AIMemoryAgent.Presentation;

namespace AIMemoryAgent.WinUI;

internal static class StatusPageRefresh
{
    public static Task RunAsync(StatusController status, LibrarySearchController search, bool statusVisible,
        bool diagnostics, CancellationToken cancellationToken) =>
        Task.WhenAll(statusVisible ? status.RefreshFullAsync(diagnostics, cancellationToken) : Task.CompletedTask,
            search.RetryAfterCanonicalUpgradeAsync(cancellationToken));
}

internal static class SourceCoverageText
{
    public static string Summary(IReadOnlyList<ProductHealthComponent> sources) => sources.Count == 0
        ? "暂无来源状态"
        : string.Join(" · ", sources.Select(source => $"{source.NameZhCn}：{source.StatusZhCn}"));
}

internal sealed class ThemePreferenceStore
{
    private readonly string _path;
    private readonly SemaphoreSlim _save = new(1, 1);
    private int _latestMode;
    public ThemePreferenceStore(string controlRoot) => _path = Path.Combine(controlRoot, "winui-theme-v1.json");

    public Task<AppThemeMode> LoadAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!File.Exists(_path)) return AppThemeMode.System;
            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            var value = document.RootElement.GetProperty("theme").GetString();
            return Enum.TryParse<AppThemeMode>(value, true, out var mode) && Enum.IsDefined(mode) ? mode : AppThemeMode.System;
        }
        catch { return AppThemeMode.System; }
    }, cancellationToken);

    public async Task SaveAsync(AppThemeMode mode, CancellationToken cancellationToken = default)
    {
        Volatile.Write(ref _latestMode, (int)mode);
        await _save.WaitAsync(cancellationToken);
        try
        {
            var latestMode = (AppThemeMode)Volatile.Read(ref _latestMode);
            await Task.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(new { schemaVersion = 1, theme = latestMode.ToString() }));
                File.Move(temporary, _path, true);
            }, cancellationToken);
        }
        finally { _save.Release(); }
    }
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
    string FocusZhCn,
    string EvidenceZhCn);

internal sealed record RelatedMemoryItem(string TypesZhCn, string Statement, string StatusZhCn, string TimeZhCn);

internal sealed record FacetOption(string Key, string Display, bool Selected);
