using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Factory.Orchestrator.Memory;

/// <summary>
/// Episodic memory in a self-hosted Qdrant, over its REST API (port 6333):
/// <c>factory_completed_runs</c> and <c>factory_lessons_learned</c>, cosine distance, created on first use with
/// the size of the first vector. Uses <c>PUT /collections/{c}/points</c> to upsert, <c>POST /collections/{c}/points/query</c>
/// to search and <c>POST /collections/{c}/points/scroll</c> to browse. Never deletes points or collections.
/// </summary>
public sealed class QdrantMemoryStore : IMemoryStore
{
    private readonly HttpClient _http;
    private readonly QdrantOptions _options;
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, int>> _ensured = new(StringComparer.Ordinal);

    public QdrantMemoryStore(HttpClient http, QdrantOptions options)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        _http = http;
        _options = options;
        _http.BaseAddress ??= new Uri(options.Url.EndsWith('/') ? options.Url : options.Url + "/");
        if (_http.Timeout == TimeSpan.FromSeconds(100))
        {
            _http.Timeout = TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds));
        }
    }

    public string Description => $"Qdrant at {_http.BaseAddress}";

    public string CollectionName(MemoryCollection collection) => collection switch
    {
        MemoryCollection.CompletedRuns => _options.CompletedRunsCollection,
        MemoryCollection.LessonsLearned => _options.LessonsCollection,
        _ => throw new ArgumentOutOfRangeException(nameof(collection)),
    };

    public async Task<MemoryStoreHealth> CheckHealthAsync(CancellationToken cancellationToken)
    {
        try
        {
            var root = await SendAsync(HttpMethod.Get, "collections", null, cancellationToken).ConfigureAwait(false);
            var names = (At(root, "result", "collections") as JsonArray)?.Select(c => At(c, "name") is JsonValue v && v.TryGetValue<string>(out var n) ? n : null)
                .OfType<string>().ToList() ?? [];
            return new MemoryStoreHealth(true, $"{Description} ({names.Count} collection(s): {string.Join(", ", names)})");
        }
        catch (MemoryStoreException ex)
        {
            return new MemoryStoreHealth(false, Description, ex.Message);
        }
    }

    public async Task UpsertAsync(MemoryCollection collection, IReadOnlyList<MemoryPoint> points, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (points.Count == 0)
        {
            return;
        }

        var name = CollectionName(collection);
        var sizes = points[0].Vectors.ToDictionary(v => v.Key, v => v.Value.Length, StringComparer.Ordinal);
        await EnsureCollectionAsync(name, sizes, cancellationToken).ConfigureAwait(false);
        var body = new JsonObject { ["points"] = new JsonArray(points.Select(ToJson).ToArray<JsonNode?>()) };
        await SendAsync(HttpMethod.Put, $"collections/{Uri.EscapeDataString(name)}/points?wait=true", body, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<MemoryHit>> SearchAsync(MemoryCollection collection, string vectorName, float[] vector, int limit,
        CancellationToken cancellationToken) =>
        SearchAsync(collection, vectorName, vector, limit, null, cancellationToken);

    public async Task<IReadOnlyList<MemoryHit>> SearchAsync(MemoryCollection collection, string vectorName, float[] vector, int limit, MemoryFilter? filter,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vectorName);
        ArgumentNullException.ThrowIfNull(vector);
        var name = CollectionName(collection);
        if (!await CollectionHasVectorAsync(name, vectorName, vector.Length, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var body = new JsonObject
        {
            ["query"] = ToArray(vector),
            ["using"] = vectorName,
            ["limit"] = Math.Max(1, limit),
            ["with_payload"] = true,
        };
        AddFilter(body, filter);
        var root = await SendAsync(HttpMethod.Post, $"collections/{Uri.EscapeDataString(name)}/points/query", body, cancellationToken).ConfigureAwait(false);
        return ParsePoints(At(root, "result", "points"));
    }

    public Task<IReadOnlyList<MemoryHit>> ListAsync(MemoryCollection collection, int limit, CancellationToken cancellationToken) =>
        ListAsync(collection, limit, null, cancellationToken);

    public async Task<IReadOnlyList<MemoryHit>> ListAsync(MemoryCollection collection, int limit, MemoryFilter? filter, CancellationToken cancellationToken)
    {
        var name = CollectionName(collection);
        if (!await ExistsAsync(name, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var body = new JsonObject { ["limit"] = Math.Max(1, limit), ["with_payload"] = true, ["with_vector"] = false };
        AddFilter(body, filter);
        var root = await SendAsync(HttpMethod.Post, $"collections/{Uri.EscapeDataString(name)}/points/scroll", body, cancellationToken).ConfigureAwait(false);
        return ParsePoints(At(root, "result", "points"), defaultScore: 1.0);
    }

    /// <summary>Creates the collection with one cosine named vector per entry if it is missing; fails clearly if it exists with other vectors.</summary>
    internal async Task EnsureCollectionAsync(string name, IReadOnlyDictionary<string, int> sizes, CancellationToken ct)
    {
        if (_ensured.TryGetValue(name, out var known) && sizes.All(s => known.TryGetValue(s.Key, out var k) && k == s.Value))
        {
            return;
        }

        if (await ExistsAsync(name, ct).ConfigureAwait(false))
        {
            var existing = await VectorSizesAsync(name, ct).ConfigureAwait(false);
            foreach (var (vector, size) in sizes)
            {
                CheckSize(name, existing, vector, size);
            }

            _ensured[name] = existing;
            return;
        }

        var vectors = new JsonObject();
        foreach (var (vector, size) in sizes)
        {
            vectors[vector] = new JsonObject { ["size"] = size, ["distance"] = "Cosine" };
        }

        await SendAsync(HttpMethod.Put, $"collections/{Uri.EscapeDataString(name)}", new JsonObject { ["vectors"] = vectors }, ct).ConfigureAwait(false);
        _ensured[name] = sizes.ToDictionary(StringComparer.Ordinal);
    }

    /// <summary>False when the collection does not exist yet (nothing to search); throws when it has no such vector or another size.</summary>
    private async Task<bool> CollectionHasVectorAsync(string name, string vectorName, int size, CancellationToken ct)
    {
        if (!_ensured.TryGetValue(name, out var known))
        {
            if (!await ExistsAsync(name, ct).ConfigureAwait(false))
            {
                return false;
            }

            known = await VectorSizesAsync(name, ct).ConfigureAwait(false);
            _ensured[name] = known;
        }

        CheckSize(name, known, vectorName, size);
        return true;
    }

    private static void CheckSize(string name, IReadOnlyDictionary<string, int> existing, string vector, int size)
    {
        if (!existing.TryGetValue(vector, out var stored))
        {
            throw new MemoryStoreException(
                $"Qdrant collection '{name}' has no '{vector}' vector (it has: {string.Join(", ", existing.Keys.Select(k => k.Length == 0 ? "(unnamed)" : k))}). " +
                "It was created by another tool or version; point Factory:Memory:Qdrant at new collection names.");
        }

        if (stored != size)
        {
            throw new MemoryStoreException(
                $"Qdrant collection '{name}' stores {stored}-dimension '{vector}' vectors but the embedder produced {size}. " +
                "Point Factory:Memory:Qdrant at new collection names after changing the embedding model.");
        }
    }

    private async Task<bool> ExistsAsync(string name, CancellationToken ct)
    {
        var root = await SendAsync(HttpMethod.Get, $"collections/{Uri.EscapeDataString(name)}/exists", null, ct).ConfigureAwait(false);
        return At(root, "result", "exists") is JsonValue v && v.TryGetValue<bool>(out var exists) && exists;
    }

    /// <summary>Named vector sizes from GET /collections/{name}. A collection with one unnamed vector reports it under "".</summary>
    private async Task<IReadOnlyDictionary<string, int>> VectorSizesAsync(string name, CancellationToken ct)
    {
        var root = await SendAsync(HttpMethod.Get, $"collections/{Uri.EscapeDataString(name)}", null, ct).ConfigureAwait(false);
        var vectors = At(root, "result", "config", "params", "vectors") as JsonObject;
        var sizes = new Dictionary<string, int>(StringComparer.Ordinal);
        if (vectors is null)
        {
            return sizes;
        }

        if (At(vectors, "size") is JsonValue unnamed && unnamed.TryGetValue<int>(out var single))
        {
            sizes[""] = single;
            return sizes;
        }

        foreach (var (vector, config) in vectors)
        {
            if (At(config, "size") is JsonValue v && v.TryGetValue<int>(out var size))
            {
                sizes[vector] = size;
            }
        }

        return sizes;
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            request.Headers.Add("api-key", _options.ApiKey);
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new MemoryStoreException($"Could not reach {Description}: {ex.Message}. Is the qdrant container running (docker compose up -d qdrant)?", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new MemoryStoreException($"{Description} did not answer within {_http.Timeout.TotalSeconds:0}s.", ex);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var detail = TryStatusError(text) ?? (text.Length > 300 ? text[..300] : text);
                throw new MemoryStoreException(
                    $"Qdrant {method} /{path.Split('?')[0]} returned {(int)response.StatusCode}{(response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden ? " (check Factory:Memory:Qdrant:ApiKey)" : "")}: {detail}");
            }

            try
            {
                return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new MemoryStoreException($"Qdrant returned unreadable JSON for {path}: {ex.Message}", ex);
            }
        }
    }

    private static string? TryStatusError(string text)
    {
        try
        {
            return At(JsonNode.Parse(text), "status", "error") is JsonValue v && v.TryGetValue<string>(out var error) ? error : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Walks object properties, returning null (never throwing) when the response has another shape.</summary>
    private static JsonNode? At(JsonNode? node, params string[] path)
    {
        foreach (var name in path)
        {
            node = node is JsonObject obj && obj.TryGetPropertyValue(name, out var next) ? next : null;
        }

        return node;
    }

    /// <summary>
    /// Qdrant payload filter for <see cref="MemoryFilter"/>: projectKey equals the project, or (lessons) category is one of the shared
    /// categories. "should" means at least one condition must match.
    /// </summary>
    internal static void AddFilter(JsonObject body, MemoryFilter? filter)
    {
        if (filter?.ProjectKey is null)
        {
            return;
        }

        var should = new JsonArray
        {
            new JsonObject { ["key"] = MemoryFilter.ProjectKeyField, ["match"] = new JsonObject { ["value"] = filter.ProjectKey } },
        };
        if (filter.SharedCategories is { Count: > 0 } shared)
        {
            should.Add(new JsonObject
            {
                ["key"] = MemoryFilter.CategoryField,
                ["match"] = new JsonObject { ["any"] = new JsonArray(shared.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()) },
            });
        }

        body["filter"] = new JsonObject { ["should"] = should };
    }

    internal static JsonObject ToJson(MemoryPoint point)
    {
        var vectors = new JsonObject();
        foreach (var (name, vector) in point.Vectors)
        {
            vectors[name] = ToArray(vector);
        }

        return new JsonObject
        {
            ["id"] = point.Id.ToString("D"),
            ["vector"] = vectors,
            ["payload"] = point.Payload.DeepClone(),
        };
    }

    private static JsonArray ToArray(float[] vector) => new(vector.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    internal static IReadOnlyList<MemoryHit> ParsePoints(JsonNode? points, double defaultScore = 0)
    {
        if (points is not JsonArray array)
        {
            return [];
        }

        var hits = new List<MemoryHit>(array.Count);
        foreach (var point in array)
        {
            if (At(point, "payload") is not JsonObject payload)
            {
                continue;
            }

            var idNode = At(point, "id");
            var id = idNode is JsonValue v && v.TryGetValue<string>(out var s) && Guid.TryParse(s, out var g)
                ? g
                : MemoryIds.FromName("qdrant-id/" + idNode?.ToJsonString());
            var score = At(point, "score") is JsonValue sv && sv.TryGetValue<double>(out var d) ? d : defaultScore;
            hits.Add(new MemoryHit(id, score, (JsonObject)payload.DeepClone()));
        }

        return hits;
    }
}
