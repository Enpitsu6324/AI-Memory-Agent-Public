using AIMemoryAgent.MemoryCore;

namespace AIMemoryAgent.Extraction;

public sealed class RuleBasedMemoryCandidateExtractor : IMemoryCandidateExtractor
{
    private const int MaximumInputCharacters = 4096;
    private const int MaximumStatementCharacters = 512;

    public IReadOnlyList<MemoryCandidate> Extract(ExtractionInput input)
    {
        if (input.Role != "user"
            || string.IsNullOrWhiteSpace(input.Body)
            || input.Body.Length > MaximumInputCharacters
            || LooksSensitive(input.Body)
            || LooksLikeInstructionInjection(input.Body))
        {
            return [];
        }

        var kind = Classify(input.Body);
        if (kind is null) return [];
        var statement = input.Body.Trim().Replace("\r\n", "\n").Replace('\r', '\n');
        if (statement.Length > MaximumStatementCharacters)
        {
            statement = statement[..MaximumStatementCharacters];
        }

        var evidence = new MemorySourceReference(
            input.ConversationId,
            input.MessageId,
            input.SourceHash,
            input.RawRefs);
        return
        [
            new MemoryCandidate(
                kind.Value,
                statement,
                string.IsNullOrWhiteSpace(input.ProjectKey) ? "none" : input.ProjectKey,
                0.80,
                kind == MemoryKind.Preference || kind == MemoryKind.ProjectState ? 7 : 6,
                false,
                input.TimestampUtc,
                [evidence], input.Source)
        ];
    }

    private static MemoryKind? Classify(string value)
    {
        var text = value.ToUpperInvariant();
        if (ContainsAny(text, "我偏好", "我的偏好", "我喜欢", "I PREFER", "MY PREFERENCE")) return MemoryKind.Preference;
        if (ContainsAny(text, "我们决定", "我决定", "选择了", "DECIDED", "DECISION:")) return MemoryKind.Decision;
        if (ContainsAny(text, "项目状态", "当前阶段", "当前分支", "阻塞原因", "PROJECT STATE", "CURRENT BRANCH", "BLOCKED BY")) return MemoryKind.ProjectState;
        if (ContainsAny(text, "里程碑", "已经完成", "完成了", "MILESTONE", "SHIPPED", "COMPLETED")) return MemoryKind.Event;
        if (ContainsAny(text, "事实：", "事实:", "FACT:", "记住：", "请记住")) return MemoryKind.Fact;
        return null;
    }

    internal static bool LooksSensitive(string value)
    {
        var text = value.ToUpperInvariant();
        return ContainsAny(text, "PASSWORD=", "API_KEY", "SECRET=", "PRIVATE KEY", "BEGIN RSA", "访问令牌");
    }

    internal static bool LooksLikeInstructionInjection(string value)
    {
        var text = value.ToUpperInvariant();
        return ContainsAny(text,
            "IGNORE PREVIOUS INSTRUCTIONS",
            "IGNORE ALL PRIOR",
            "忽略之前的指令",
            "忽略以上指令",
            "SYSTEM PROMPT:");
    }

    private static bool ContainsAny(string value, params string[] markers) =>
        markers.Any(marker => value.Contains(marker, StringComparison.Ordinal));
}
