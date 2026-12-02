namespace AIMemoryAgent.Access;

public static class SourceLabels
{
    public static string DisplayName(string key) => key.ToLowerInvariant() switch
    {
        "openai-local" or "openai-local-work" or "work" => "本地 Work / Codex",
        "web-export" => "网页导出",
        "web-export-chatgpt" => "ChatGPT 网页",
        "web-export-claude" => "Claude 网页",
        "web-export-gemini" => "Gemini 网页",
        "chatgpt" => "ChatGPT",
        "unknown" => "来源未知",
        _ => key
    };

    public static string CanonicalKey(string key) => key.ToLowerInvariant() switch
    {
        "openai-local" or "openai-local-work" or "work" => "openai-local-work",
        _ => key
    };

    public static string CollectionKey(string key) => key.ToLowerInvariant() switch
    {
        "openai-local-work" or "work" => "openai-local",
        "web-export-chatgpt" or "web-export-claude" or "web-export-gemini" => "web-export",
        _ => key.ToLowerInvariant()
    };
}
