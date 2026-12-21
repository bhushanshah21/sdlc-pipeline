using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Factory.Tests.Infrastructure;

/// <summary>Records every request (with its body) and answers from a script. No sockets.</summary>
public sealed class FakeHttpHandler : HttpMessageHandler
{
    public sealed record Recorded(HttpMethod Method, string PathAndQuery, string? Body, IReadOnlyDictionary<string, string> Headers)
    {
        public JsonNode? Json => Body is null ? null : JsonNode.Parse(Body);
    }

    public ConcurrentQueue<Recorded> Requests { get; } = new();

    /// <summary>Return (status, json body). Defaults to 200 {"status":"ok","result":true}.</summary>
    public Func<HttpMethod, string, JsonNode?, (HttpStatusCode Status, string Body)>? Respond { get; set; }

    public HttpClient CreateClient(string baseAddress) => new(this) { BaseAddress = new Uri(baseAddress) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var path = request.RequestUri!.PathAndQuery;
        Requests.Enqueue(new Recorded(request.Method, path, body, headers));
        var (status, text) = Respond?.Invoke(request.Method, path, body is null ? null : JsonNode.Parse(body))
                             ?? (HttpStatusCode.OK, """{"status":"ok","result":true}""");
        return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    }
}
