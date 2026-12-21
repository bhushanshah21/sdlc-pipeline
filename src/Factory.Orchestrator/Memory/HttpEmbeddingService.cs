using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Factory.Orchestrator.Memory;

/// <summary>
/// Embeddings over HTTP from OpenAI (/v1/embeddings), Voyage AI (/v1/embeddings) or Ollama (/api/embed).
/// The API key comes only from configuration (user-secrets or environment variables) and is sent as a
/// bearer token; it is never logged or included in error messages.
/// </summary>
public sealed class HttpEmbeddingService : IEmbeddingService
{
    private const int MaxInputChars = 8000;

    private readonly HttpClient _http;
    private readonly EmbeddingOptions _options;
    private readonly string _model;

    public HttpEmbeddingService(HttpClient http, EmbeddingOptions options)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        if (options.Provider == EmbeddingProvider.Local)
        {
            throw new ArgumentException("Use LocalHashingEmbeddingService for the Local provider.", nameof(options));
        }

        _http = http;
        _options = options;
        _model = string.IsNullOrWhiteSpace(options.Model) ? DefaultModel(options.Provider) : options.Model;
        _http.BaseAddress ??= new Uri(EnsureSlash(string.IsNullOrWhiteSpace(options.BaseUrl) ? DefaultBaseUrl(options.Provider) : options.BaseUrl));
        if (_http.Timeout == TimeSpan.FromSeconds(100))
        {
            _http.Timeout = TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds));
        }
    }

    public string ModelId => $"{_options.Provider.ToString().ToLowerInvariant()}:{_model}";

    public static string DefaultModel(EmbeddingProvider provider) => provider switch
    {
        EmbeddingProvider.OpenAI => "text-embedding-3-small",
        EmbeddingProvider.Voyage => "voyage-3.5",
        EmbeddingProvider.Ollama => "nomic-embed-text",
        _ => "local",
    };

    public static string DefaultBaseUrl(EmbeddingProvider provider) => provider switch
    {
        EmbeddingProvider.OpenAI => "https://api.openai.com/v1/",
        EmbeddingProvider.Voyage => "https://api.voyageai.com/v1/",
        EmbeddingProvider.Ollama => "http://localhost:11434/",
        _ => throw new ArgumentOutOfRangeException(nameof(provider)),
    };

    public async Task<float[]> EmbedAsync(string text, EmbeddingPurpose purpose, CancellationToken cancellationToken)
    {
        var input = string.IsNullOrWhiteSpace(text) ? "(empty)" : text.Length > MaxInputChars ? text[..MaxInputChars] : text;
        using var request = BuildRequest(input, purpose);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new EmbeddingException($"Could not reach the {_options.Provider} embedding endpoint at {_http.BaseAddress}: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new EmbeddingException($"The {_options.Provider} embedding request timed out.", ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new EmbeddingException(
                    $"{_options.Provider} embeddings returned {(int)response.StatusCode} {response.ReasonPhrase}: {Redact(Clip(body, 300))}");
            }

            return Parse(body);
        }
    }

    private HttpRequestMessage BuildRequest(string input, EmbeddingPurpose purpose)
    {
        JsonObject payload;
        string path;
        switch (_options.Provider)
        {
            case EmbeddingProvider.OpenAI:
                RequireKey();
                path = "embeddings";
                payload = new JsonObject { ["model"] = _model, ["input"] = new JsonArray(input) };
                if (_options.Dimensions is > 0)
                {
                    payload["dimensions"] = _options.Dimensions.Value;
                }

                break;

            case EmbeddingProvider.Voyage:
                RequireKey();
                path = "embeddings";
                payload = new JsonObject
                {
                    ["model"] = _model,
                    ["input"] = new JsonArray(input),
                    ["input_type"] = purpose == EmbeddingPurpose.Query ? "query" : "document",
                };
                if (_options.Dimensions is > 0)
                {
                    payload["output_dimension"] = _options.Dimensions.Value;
                }

                break;

            case EmbeddingProvider.Ollama:
                path = "api/embed";
                payload = new JsonObject { ["model"] = _model, ["input"] = new JsonArray(input) };
                break;

            default:
                throw new InvalidOperationException($"Unsupported embedding provider {_options.Provider}.");
        }

        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload) };
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
        }

        return request;
    }

    private float[] Parse(string body)
    {
        try
        {
            var root = JsonNode.Parse(body);
            var vector = _options.Provider == EmbeddingProvider.Ollama
                ? root?["embeddings"]?[0]?.AsArray()
                : root?["data"]?[0]?["embedding"]?.AsArray();
            if (vector is null || vector.Count == 0)
            {
                throw new EmbeddingException($"{_options.Provider} returned no embedding.");
            }

            return vector.Select(v => v!.GetValue<float>()).ToArray();
        }
        catch (JsonException ex)
        {
            throw new EmbeddingException($"{_options.Provider} returned an unreadable embedding response: {ex.Message}", ex);
        }
    }

    private void RequireKey()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new EmbeddingException(
                $"Factory:Memory:Embedding:ApiKey is not set for {_options.Provider}. Set it with " +
                "'dotnet user-secrets set \"Factory:Memory:Embedding:ApiKey\" \"...\" --project src/Factory.Dashboard' " +
                "or the Factory__Memory__Embedding__ApiKey environment variable, or use Provider=Local.");
        }
    }

    /// <summary>Some providers echo part of a bad key in their error body; never pass it on.</summary>
    private string Redact(string text) =>
        string.IsNullOrEmpty(_options.ApiKey) ? text : text.Replace(_options.ApiKey, "[redacted]", StringComparison.Ordinal);

    private static string EnsureSlash(string url) => url.EndsWith('/') ? url : url + "/";

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}
