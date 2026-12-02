using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

internal sealed record ModelFakeRequest(string Path, string? Authorization, string Body);
internal sealed record ModelFakeResponse(int Status, string Body, int? RetryAfterSeconds = null);

internal sealed class ModelFakeServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<ModelFakeRequest> _requests = new();
    private readonly Task _loop;

    public ModelFakeServer(Func<ModelFakeRequest, ModelFakeResponse> respond)
    {
        _listener.Start();
        Address = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        _loop = RunAsync(respond);
    }

    public Uri Address { get; }
    public ModelFakeRequest[] Requests => _requests.ToArray();

    private async Task RunAsync(Func<ModelFakeRequest, ModelFakeResponse> respond)
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                await using var stream = client.GetStream();
                var start = await LineAsync(stream, _stop.Token).ConfigureAwait(false);
                if (start is null) continue;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (await LineAsync(stream, _stop.Token).ConfigureAwait(false) is { Length: > 0 } line)
                {
                    var split = line.IndexOf(':');
                    headers[line[..split]] = line[(split + 1)..].Trim();
                }

                var body = new byte[int.Parse(headers["Content-Length"], CultureInfo.InvariantCulture)];
                await stream.ReadExactlyAsync(body, _stop.Token).ConfigureAwait(false);
                var request = new ModelFakeRequest(start.Split(' ')[1], headers.GetValueOrDefault("Authorization"),
                    Encoding.UTF8.GetString(body));
                _requests.Enqueue(request);
                var response = respond(request);
                var bytes = Encoding.UTF8.GetBytes(response.Body);
                var retry = response.RetryAfterSeconds is int seconds ? $"Retry-After: {seconds}\r\n" : "";
                var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {response.Status} Test\r\nContent-Type: application/json\r\n"
                    + $"Content-Length: {bytes.Length}\r\nConnection: close\r\n{retry}\r\n");
                await stream.WriteAsync(head, _stop.Token).ConfigureAwait(false);
                await stream.WriteAsync(bytes, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private static async ValueTask<string?> LineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one, cancellationToken).ConfigureAwait(false) != 0)
        {
            if (one[0] == '\n') return Encoding.ASCII.GetString(line.ToArray()).TrimEnd('\r');
            line.Add(one[0]);
        }
        return null;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _loop.GetAwaiter().GetResult();
        _listener.Stop();
        _stop.Dispose();
    }

    public static string CloudReply(string content, int input = 50, int cached = 17, int output = 23) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            status = "completed",
            output = new[] { new { type = "message", content = new[] { new { type = "output_text", text = content } } } },
            usage = new { input_tokens = input, input_tokens_details = new { cached_tokens = cached }, output_tokens = output }
        });
}
