using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIMemoryAgent.Extraction;

namespace AIMemoryAgent.Gateway;

internal sealed record ModelUsage(int Input, int CachedInput, int Output, int CacheWrittenInput = 0, int ReasoningOutput = 0);
internal sealed record ModelExchange(ModelReply Reply, ModelUsage? Usage = null, TimeSpan? RetryAfter = null,
    bool MayHaveCharged = false);

internal sealed class OpenAiResponsesAdapter(HttpClient client, Uri endpoint, string model, string effort, int outputLimit)
{
    public Task<ModelExchange> SendAsync(ModelPrompt prompt, string key, CancellationToken cancellationToken) =>
        ModelHttp.SendAsync(client, endpoint, new
        {
            model,
            instructions = "Return only the JSON operations.",
            input = new[] { new { role = "developer", content = prompt.Instructions }, new { role = "user", content = prompt.Input } },
            text = new { format = new { type = "json_schema", name = prompt.Format, strict = true, schema = ModelHttp.SchemaFor(prompt.Format) } },
            reasoning = new { effort },
            max_output_tokens = outputLimit,
            store = false
        }, key, Decode, cancellationToken);

    private static ModelExchange Decode(JsonElement root)
    {
        var usage = ModelHttp.Usage(root, cloud: true);
        if (ModelHttp.Text(root, "status") != "completed")
            return new(new(ModelReplyKind.ContentFailure, Code: "MODEL_INCOMPLETE"), usage, MayHaveCharged: true);
        var content = new StringBuilder();
        foreach (var item in ModelHttp.Array(root, "output"))
        {
            if (ModelHttp.Text(item, "type") != "message") continue;
            foreach (var part in ModelHttp.Array(item, "content"))
            {
                switch (ModelHttp.Text(part, "type"))
                {
                    case "refusal": return new(new(ModelReplyKind.ContentFailure, Code: "MODEL_REFUSAL"), usage, MayHaveCharged: true);
                    case "output_text": content.Append(ModelHttp.Text(part, "text")); break;
                }
            }
        }
        return content.Length == 0
            ? new(new(ModelReplyKind.ContentFailure, Code: "MODEL_FORMAT"), usage, MayHaveCharged: true)
            : new(new(ModelReplyKind.Completed, content.ToString()), usage, MayHaveCharged: true);
    }
}

internal sealed class LocalChatAdapter(HttpClient client, Uri endpoint, string model, int outputLimit)
{
    private bool _jsonObjectOnly;
    private static readonly Regex Think = new(@"<think\b[^>]*>.*?</think\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex Fence = new(@"\A`{3}(?:json)?[ \t]*\r?\n(?<body>[\s\S]*?)\r?\n`{3}\z", RegexOptions.IgnoreCase);

    public async Task<ModelExchange> SendAsync(ModelPrompt prompt, CancellationToken cancellationToken)
    {
        var result = await SendAsync(prompt, _jsonObjectOnly, cancellationToken).ConfigureAwait(false);
        if (!_jsonObjectOnly && result.Reply.Code == "MODEL_SCHEMA_UNSUPPORTED")
        {
            _jsonObjectOnly = true;
            result = await SendAsync(prompt, true, cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    private Task<ModelExchange> SendAsync(ModelPrompt prompt, bool jsonObjectOnly, CancellationToken cancellationToken)
    {
        object responseFormat = jsonObjectOnly ? new { type = "json_object" }
            : new { type = "json_schema", json_schema = new { name = prompt.Format, strict = true, schema = ModelHttp.SchemaFor(prompt.Format) } };
        return ModelHttp.SendAsync(client, endpoint, new
        {
            model,
            messages = new[] { new { role = "system", content = prompt.Instructions }, new { role = "user", content = prompt.Input } },
            response_format = responseFormat,
            max_tokens = outputLimit
        }, null, Decode, cancellationToken);
    }

    private static ModelExchange Decode(JsonElement root)
    {
        var choice = ModelHttp.Array(root, "choices").FirstOrDefault();
        var message = ModelHttp.Property(choice, "message");
        var usage = ModelHttp.Usage(root, cloud: false);
        if (ModelHttp.Text(message, "refusal") is { Length: > 0 })
            return new(new(ModelReplyKind.ContentFailure, Code: "MODEL_REFUSAL"), usage);
        if (ModelHttp.Text(choice, "finish_reason") is "length" or "content_filter")
            return new(new(ModelReplyKind.ContentFailure, Code: "MODEL_INCOMPLETE"), usage);
        var content = Think.Replace(ModelHttp.Text(message, "content") ?? "", "").Trim();
        var fence = Fence.Match(content);
        if (fence.Success) content = fence.Groups["body"].Value.Trim();
        return content.Length == 0 ? new(new(ModelReplyKind.ContentFailure, Code: "MODEL_FORMAT"), usage)
            : new(new(ModelReplyKind.Completed, content), usage);
    }
}

internal static class ModelHttp
{
    public static JsonElement SchemaFor(string format) => format == ModelCandidateMerge.Format ? MergeSchema : Schema;

    public static readonly JsonElement MergeSchema = JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","additionalProperties":false,"required":["merged","drop"],"properties":{
          "merged":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["kind","stmt","from","conf"],"properties":{
            "kind":{"type":"string","enum":["fact","preference","decision","event","project_state"]},"stmt":{"type":"string"},
            "from":{"type":"array","items":{"type":"integer"}},"conf":{"type":"number"}}}},
          "drop":{"type":"array","items":{"type":"integer"}}}}
        """);

    public static readonly JsonElement Schema = JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","additionalProperties":false,"required":["new","old"],"properties":{
          "new":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["kind","stmt","ev","conf"],"properties":{
            "kind":{"type":"string","enum":["fact","preference","decision","event","project_state"]},"stmt":{"type":"string"},
            "ev":{"type":"array","items":{"anyOf":[{"type":"integer"},{"type":"string"}]}},"conf":{"type":"number"}}}},
          "old":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["target","replacement"],"properties":{
            "target":{"type":"integer"},"replacement":{"type":"integer"}}}}}}
        """);

    public static async Task<ModelExchange> SendAsync(HttpClient client, Uri endpoint, object payload, string? credential,
        Func<JsonElement, ModelExchange> decode, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            if (credential is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var json = await ReadJsonAsync(stream, timeout.Token).ConfigureAwait(false);
            var root = json?.RootElement ?? default;
            if (response.IsSuccessStatusCode) return decode(root);
            var usage = Usage(root, cloud: credential is not null);
            var error = Property(root, "error");
            var code = Text(error, "code");
            var message = (error.ValueKind == JsonValueKind.String ? error.GetString() : Text(error, "message")) ?? "";
            if (code is "insufficient_quota" or "billing_hard_limit_reached")
                return new(new(ModelReplyKind.Paused, Code: "MODEL_QUOTA"), usage);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new(new(ModelReplyKind.Paused, Code: "MODEL_KEY_REJECTED"), usage);
            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            {
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? retry?.Date?.Subtract(DateTimeOffset.UtcNow);
                return new(new(ModelReplyKind.RetryLater, Code: "MODEL_TEMPORARY"), usage, delay);
            }
            if (credential is null && (int)response.StatusCode is 400 or 422
                && (code == "unsupported_response_format" || message.Contains("response_format", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("json_schema", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("json schema", StringComparison.OrdinalIgnoreCase)))
                return new(new(ModelReplyKind.Paused, Code: "MODEL_SCHEMA_UNSUPPORTED"), usage);
            return new(new(ModelReplyKind.Paused, Code: "MODEL_REQUEST_REJECTED"), usage);
        }
        catch (HttpRequestException exception)
        {
            var refused = exception.InnerException is System.Net.Sockets.SocketException
                { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused };
            return new(new(ModelReplyKind.RetryLater, Code: "MODEL_NETWORK"), MayHaveCharged: !refused);
        }
        catch (IOException)
        {
            return new(new(ModelReplyKind.RetryLater, Code: "MODEL_NETWORK"), MayHaveCharged: true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(new(ModelReplyKind.RetryLater, Code: "MODEL_TIMEOUT"), MayHaveCharged: true);
        }
    }

    private static async Task<JsonDocument?> ReadJsonAsync(Stream stream, CancellationToken cancellationToken)
    {
        try { return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false); }
        catch (JsonException) { return null; }
    }

    public static ModelUsage? Usage(JsonElement root, bool cloud)
    {
        var usage = Property(root, "usage");
        var input = Integer(usage, cloud ? "input_tokens" : "prompt_tokens");
        var output = Integer(usage, cloud ? "output_tokens" : "completion_tokens");
        var details = Property(usage, "input_tokens_details");
        var cached = Integer(details, "cached_tokens") ?? 0;
        var written = cloud ? Integer(details, "cache_write_tokens") ?? 0 : 0;
        var reasoning = Integer(Property(usage, cloud ? "output_tokens_details" : "completion_tokens_details"), "reasoning_tokens") ?? 0;
        return input is >= 0 && output is >= 0 && cached >= 0 && written >= 0 && (long)cached + written <= input
            && reasoning >= 0 && reasoning <= output
            ? new(input.Value, cached, output.Value, written, reasoning) : null;
    }

    public static JsonElement Property(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    public static string? Text(JsonElement item, string key)
    {
        var value = Property(item, key);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public static IEnumerable<JsonElement> Array(JsonElement item, string key)
    {
        var value = Property(item, key);
        return value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    }

    private static int? Integer(JsonElement item, string key)
    {
        var value = Property(item, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    }
}
