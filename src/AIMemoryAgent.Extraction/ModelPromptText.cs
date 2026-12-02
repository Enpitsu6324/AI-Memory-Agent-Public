using System.Text;
using AIMemoryAgent.Canonical;

namespace AIMemoryAgent.Extraction;

internal sealed record PromptBlockMarker(int Number, int Start, int Length);

internal sealed record ModelPromptText(string Body, IReadOnlyList<PromptBlockMarker> Markers)
{
    private const int MessageCharacters = 2_000;
    private const int UserMessageCharacters = 4_000;
    private const int MessageNumberOffset = 5;

    public static ModelPromptText Compact(string body, bool user)
    {
        var blocks = ConversationTextBlocks.Find(body);
        var text = new ModelPromptText(body, []);
        if (blocks.Count > 0)
        {
            var output = new StringBuilder();
            var markers = new List<PromptBlockMarker>(blocks.Count);
            var position = 0;
            for (var index = 0; index < blocks.Count; index++)
            {
                var block = blocks[index];
                output.Append(body, position, block.Start - position);
                var label = block.Language is { } language
                    ? FormattableString.Invariant($"[代码 M1-{index + 1}：{language}，{block.Lines} 行]")
                    : FormattableString.Invariant($"[日志 M1-{index + 1}：{block.Lines} 行，首行：{block.FirstLine}]");
                markers.Add(new PromptBlockMarker(index + 1, output.Length, label.Length));
                output.Append(label);
                position = block.Start + block.Length;
            }
            output.Append(body, position, body.Length - position);
            text = new ModelPromptText(output.ToString(), markers);
        }

        var limit = user ? UserMessageCharacters : MessageCharacters;
        return text.Body.Length > limit && text.Body.EnumerateRunes().Count() > limit
            ? text.Clip(limit, omitted => FormattableString.Invariant($"\n[中间省略 {omitted} 字]\n")) : text;
    }

    public ModelPromptText WithMessageNumber(int number)
    {
        if (number == 1 || Markers.Count == 0) return this;
        var digits = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var text = new StringBuilder();
        var numbered = new List<PromptBlockMarker>(Markers.Count);
        var position = 0;
        foreach (var marker in Markers)
        {
            var digit = marker.Start + MessageNumberOffset;
            numbered.Add(marker with { Start = text.Length + marker.Start - position, Length = marker.Length + digits.Length - 1 });
            text.Append(Body, position, digit - position).Append(digits);
            position = digit + 1;
        }
        text.Append(Body, position, Body.Length - position);
        return new ModelPromptText(text.ToString(), numbered);
    }

    public ModelPromptText Clip(int keptCharacters, Func<int, string> omission)
    {
        var runes = Body.EnumerateRunes().ToArray();
        var head = (keptCharacters + 1) / 2;
        var headEnd = string.Concat(runes.Take(head)).Length;
        var tailStart = Body.Length - string.Concat(runes.TakeLast(keptCharacters - head)).Length;
        foreach (var marker in Markers)
        {
            var end = marker.Start + marker.Length;
            if (marker.Start < headEnd && end > headEnd) headEnd = marker.Start;
            if (marker.Start < tailStart && end > tailStart) tailStart = end;
        }
        var removed = Body[headEnd..tailStart];
        var separator = omission(removed.EnumerateRunes().Count());
        var delta = headEnd + separator.Length - tailStart;
        var kept = Markers.Where(marker => marker.Start + marker.Length <= headEnd || marker.Start >= tailStart)
            .Select(marker => marker.Start >= tailStart ? marker with { Start = marker.Start + delta } : marker).ToArray();
        return new ModelPromptText(Body[..headEnd] + separator + Body[tailStart..], kept);
    }
}
