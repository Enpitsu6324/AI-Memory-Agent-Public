using System.Text.RegularExpressions;

namespace AIMemoryAgent.Canonical;

public sealed record ConversationTextBlock(int Start, int Length, int Lines, string? Language, string? FirstLine);

public static class ConversationTextBlocks
{
    private const int MinimumOutputLines = 15;
    private const int MinimumFenceLength = 3;
    private const int MaximumFenceIndent = 3;
    private static readonly Regex LogPrefix = new(
        @"^(?:\[?(?:\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}|\d{2}:\d{2}:\d{2})(?=[Z+.,\s\]]|$)|\[(?:TRACE|DEBUG|INFO|WARN|WARNING|ERROR|FATAL)\]|(?:TRACE|DEBUG|INFO|WARN|WARNING|ERROR|FATAL)[:\s])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex StackPrefix = new(
        @"^(?:at\s+\S[^\n]*\([^\n]*|File\s+""[^""]+"",\s+line\s+\d+\b|#\d+\s+0x[0-9a-fA-F]+\b)",
        RegexOptions.CultureInvariant);

    public static IReadOnlyList<ConversationTextBlock> Find(string body)
    {
        var lines = body.Split('\n');
        var offsets = new int[lines.Length + 1];
        for (var index = 0; index < lines.Length; index++) offsets[index + 1] = offsets[index] + lines[index].Length + 1;
        var blocks = new List<ConversationTextBlock>();
        for (var index = 0; index < lines.Length;)
        {
            if (ReadFence(lines[index]) is { } fence)
            {
                var end = index + 1;
                while (end < lines.Length && !ClosesFence(lines[end], fence.Marker, fence.Length)) end++;
                var count = end - index - 1;
                if (end == lines.Length && lines[^1].Length == 0) count--;
                var language = fence.Info.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "未标注";
                var following = Math.Min(end + 1, lines.Length);
                blocks.Add(new ConversationTextBlock(offsets[index], offsets[following] - 1 - offsets[index], count, language, null));
                index = following;
                continue;
            }

            var kind = OutputType(lines[index]);
            var next = index + 1;
            if (kind != OutputKind.None)
                while (next < lines.Length && OutputType(lines[next]) == kind) next++;
            if (next - index >= MinimumOutputLines)
                blocks.Add(new ConversationTextBlock(offsets[index], offsets[next] - 1 - offsets[index], next - index, null, lines[index].Trim()));
            index = next;
        }
        return blocks;
    }

    private static (char Marker, int Length, string Info)? ReadFence(string original)
    {
        var line = WithoutFenceIndent(original);
        if (line.IsEmpty || line[0] is not ('\u0060' or '~')) return null;
        var length = FenceLength(line, line[0]);
        var info = line[length..];
        if (length < MinimumFenceLength || (line[0] == '\u0060' && info.Contains('\u0060'))) return null;
        return (line[0], length, info.ToString());
    }

    private static bool ClosesFence(string original, char marker, int openingLength)
    {
        var line = WithoutFenceIndent(original);
        var length = FenceLength(line, marker);
        return length >= openingLength && line[length..].Trim().IsEmpty;
    }

    private static ReadOnlySpan<char> WithoutFenceIndent(string original)
    {
        var line = original.AsSpan();
        var trimmed = line.TrimStart(' ');
        return line.Length - trimmed.Length <= MaximumFenceIndent ? trimmed : line;
    }

    private static int FenceLength(ReadOnlySpan<char> line, char marker)
    {
        var length = 0;
        while (length < line.Length && line[length] == marker) length++;
        return length;
    }

    private static OutputKind OutputType(string original)
    {
        var line = original.Trim();
        if (line.Length == 0) return OutputKind.None;
        if (LogPrefix.IsMatch(line)) return OutputKind.Log;
        if (StackPrefix.IsMatch(line)) return OutputKind.Stack;
        var pipe = line.IndexOf('|');
        var tab = line.IndexOf('\t');
        if ((pipe >= 0 && line.LastIndexOf('|') > pipe && (pipe == 0 || line.Contains(" | ", StringComparison.Ordinal)))
            || (tab > 0 && line.LastIndexOf('\t') > tab))
            return OutputKind.Table;
        return OutputKind.None;
    }

    private enum OutputKind { None, Log, Stack, Table }
}
