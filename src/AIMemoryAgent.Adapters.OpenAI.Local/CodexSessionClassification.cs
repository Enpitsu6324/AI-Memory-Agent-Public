using System.Text.Json;

namespace AIMemoryAgent.Adapters.OpenAI.Local;

internal static class CodexSessionClassification
{
    internal const string ApprovalReview = "approval-review";
    private const string ApprovalHistoryUpdate = "The following is the Codex agent history added since your last approval assessment.";
    private const string ApprovalRequestHistory = "The following is the Codex agent history whose request action you are assessing.";
    private static readonly HashSet<string> Roots = new(StringComparer.Ordinal)
    {
        "environment_context", "recommended_plugins", "app-context", "permissions instructions",
        "collaboration_mode", "apps_instructions", "plugins_instructions", "skills_instructions"
    };

    public static bool IsApprovalMetadata(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.Object
            || !source.TryGetProperty("subagent", out var subagent)) return false;

        return IsGuardian(subagent) || (subagent.ValueKind == JsonValueKind.Object
            && subagent.EnumerateObject().Any(tag =>
                tag.Name.Equals("guardian", StringComparison.OrdinalIgnoreCase)
                || (tag.Name.Equals("other", StringComparison.OrdinalIgnoreCase) && IsGuardian(tag.Value))));
    }

    private static bool IsGuardian(JsonElement value) =>
        value.ValueKind == JsonValueKind.String
        && string.Equals(value.GetString(), "guardian", StringComparison.OrdinalIgnoreCase);

    public static bool IsApprovalPrompt(ReadOnlySpan<char> text) =>
        text.StartsWith(ApprovalHistoryUpdate, StringComparison.Ordinal)
        || text.StartsWith(ApprovalRequestHistory, StringComparison.Ordinal);

    public static bool TryClassify(string text, out string kind)
    {
        kind = string.Empty;
        var remaining = text.AsSpan().TrimStart();
        if (IsApprovalPrompt(remaining))
        {
            kind = ApprovalReview;
            return true;
        }
        remaining = remaining.TrimEnd();
        var matched = new List<string>();
        while (!remaining.IsEmpty)
        {
            if (remaining[0] != '<') return false;
            var close = remaining.IndexOf('>');
            if (close <= 1) return false;
            var root = remaining.Slice(1, close - 1).ToString();
            if (!Roots.Contains(root)) return false;
            var closing = "</" + root + ">";
            var end = remaining.IndexOf(closing.AsSpan(), StringComparison.Ordinal);
            if (end < 0) return false;
            matched.Add(root);
            remaining = remaining[(end + closing.Length)..].Trim();
        }
        if (matched.Count == 0) return false;
        kind = string.Join("+", matched.Select(value => value.Replace(' ', '-')));
        return true;
    }
}
