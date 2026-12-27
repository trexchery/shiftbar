// The HTTP seam (Python's urllib.request.urlopen): one handler, set on the World.
using System.Net.Http.Headers;

namespace Cswap;

internal sealed class HttpCall(string url)
{
    public string Url { get; } = url;
    /// <summary>Null: GET, or POST when there is a body (as urllib).</summary>
    public string? Method { get; set; }
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[]? Body { get; set; }
    public double TimeoutS { get; set; } = 10;
}

internal sealed class HttpReply(int status, Dictionary<string, string> headers, byte[] body)
{
    public int Status { get; } = status;
    public IReadOnlyDictionary<string, string> Headers { get; } = headers;
    public byte[] Body { get; } = body;
    public string Text => System.Text.Encoding.UTF8.GetString(Body);
    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
}

/// <summary>No answer at all (urllib's URLError or TimeoutError); the text carries no request data.</summary>
internal sealed class HttpFailure(string reason, bool isTimeout) : IOException(reason)
{
    public bool IsTimeout { get; } = isTimeout;
}

internal static class Http
{
    /// <summary>What urllib sends when the caller names no agent.</summary>
    public const string DefaultUserAgent = "Python-urllib/3.14";

    /// <summary>
    /// Any status comes back as a reply: urllib raises HTTPError for 400 and above, so the caller checks
    /// <see cref="HttpReply.Status"/> where Python caught it.
    /// </summary>
    public static HttpReply Send(HttpCall call)
    {
        var method = call.Method ?? (call.Body is null ? "GET" : "POST");
        using var request = new HttpRequestMessage(new HttpMethod(method), call.Url);
        if (call.Body is not null)
        {
            request.Content = new ByteArrayContent(call.Body);
            request.Content.Headers.ContentType = null;
        }
        foreach (var (name, value) in call.Headers)
        {
            if (name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                request.Content?.Headers.TryAddWithoutValidation(name, value);
            else request.Headers.TryAddWithoutValidation(name, value);
        }
        if (!call.Headers.ContainsKey("User-Agent")) request.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
        if (call.Body is not null && !call.Headers.ContainsKey("Content-Type"))
            request.Content!.Headers.TryAddWithoutValidation("Content-Type", "application/x-www-form-urlencoded");

        var interrupt = Sys.World.Interrupt.Token;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(interrupt);
        timeout.CancelAfter(TimeSpan.FromSeconds(call.TimeoutS));
        try
        {
            using var response = Sys.World.Client.Send(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Add(headers, response.Headers);
            Add(headers, response.Content.Headers);
            using var body = new MemoryStream();
            using (var stream = response.Content.ReadAsStream(timeout.Token))
                stream.CopyToAsync(body, timeout.Token).GetAwaiter().GetResult();
            return new HttpReply((int)response.StatusCode, headers, body.ToArray());
        }
        catch (OperationCanceledException)
        {
            if (interrupt.IsCancellationRequested) throw new KeyboardInterrupt();
            throw new HttpFailure("timed out", isTimeout: true);
        }
        catch (HttpRequestException e) { throw new HttpFailure(e.Message, isTimeout: false); }
        catch (UriFormatException) { throw new HttpFailure("unusable URL", isTimeout: false); }
    }

    private static void Add(Dictionary<string, string> into, HttpHeaders from)
    {
        foreach (var h in from) into[h.Key] = string.Join(", ", h.Value);
    }
}
