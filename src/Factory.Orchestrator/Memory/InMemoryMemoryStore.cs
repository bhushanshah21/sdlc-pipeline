using System.Text.Json;
using System.Text.Json.Nodes;

namespace Factory.Orchestrator.Memory;

/// <summary>
/// Process-local vector store with the same behaviour as <see cref="QdrantMemoryStore"/> (cosine, upsert by id).
/// For tests and offline demos. When a file path is given, points are loaded from and saved to that JSON file.
/// </summary>
public sealed class InMemoryMemoryStore : IMemoryStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<MemoryCollection, Dictionary<Guid, MemoryPoint>> _points = new()
    {
        [MemoryCollection.CompletedRuns] = [],
        [MemoryCollection.LessonsLearned] = [],
    };

    private readonly string? _filePath;

    public InMemoryMemoryStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath);
        Load();
    }

    public string Description => _filePath is null ? "In-memory store (not persisted)" : $"In-memory store saved to {_filePath}";

    public int Count(MemoryCollection collection)
    {
        lock (_gate)
        {
            return _points[collection].Count;
        }
    }

    public Task<MemoryStoreHealth> CheckHealthAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new MemoryStoreHealth(true,
            $"{Description} ({Count(MemoryCollection.CompletedRuns)} run(s), {Count(MemoryCollection.LessonsLearned)} lesson(s))"));

    public Task UpsertAsync(MemoryCollection collection, IReadOnlyList<MemoryPoint> points, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(points);
        lock (_gate)
        {
            var target = _points[collection];
            foreach (var point in points)
            {
                foreach (var (name, vector) in point.Vectors)
                {
                    var size = target.Values.Select(p => p.Vectors.TryGetValue(name, out var v) ? v.Length : (int?)null).FirstOrDefault(v => v is not null);
                    if (size is not null && vector.Length != size)
                    {
                        throw new MemoryStoreException($"Collection {collection} stores {size}-dimension '{name}' vectors but got {vector.Length}.");
                    }
                }

                target[point.Id] = point with { Payload = (JsonObject)point.Payload.DeepClone() };
            }

            Save();
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<MemoryHit>> SearchAsync(MemoryCollection collection, string vectorName, float[] vector, int limit, CancellationToken cancellationToken) =>
        SearchAsync(collection, vectorName, vector, limit, null, cancellationToken);

    public Task<IReadOnlyList<MemoryHit>> SearchAsync(MemoryCollection collection, string vectorName, float[] vector, int limit, MemoryFilter? filter,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(vector);
        lock (_gate)
        {
            IReadOnlyList<MemoryHit> hits = _points[collection].Values
                .Where(p => p.Vectors.TryGetValue(vectorName, out var v) && v.Length == vector.Length)
                .Where(p => filter is null || filter.Matches(p.Payload))
                .Select(p => new MemoryHit(p.Id, Cosine(vector, p.Vectors[vectorName]), (JsonObject)p.Payload.DeepClone()))
                .OrderByDescending(h => h.Score)
                .ThenBy(h => h.Id)
                .Take(Math.Max(1, limit))
                .ToList();
            return Task.FromResult(hits);
        }
    }

    public Task<IReadOnlyList<MemoryHit>> ListAsync(MemoryCollection collection, int limit, CancellationToken cancellationToken) =>
        ListAsync(collection, limit, null, cancellationToken);

    public Task<IReadOnlyList<MemoryHit>> ListAsync(MemoryCollection collection, int limit, MemoryFilter? filter, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            IReadOnlyList<MemoryHit> hits = _points[collection].Values
                .Where(p => filter is null || filter.Matches(p.Payload))
                .Select(p => new MemoryHit(p.Id, 1.0, (JsonObject)p.Payload.DeepClone()))
                .Take(Math.Max(1, limit))
                .ToList();
            return Task.FromResult(hits);
        }
    }

    public static double Cosine(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na == 0 || nb == 0 ? 0 : dot / Math.Sqrt(na * nb);
    }

    private sealed record StoredPoint(Guid Id, Dictionary<string, float[]> Vectors, JsonObject Payload);

    private void Load()
    {
        if (_filePath is null || !File.Exists(_filePath))
        {
            return;
        }

        var data = JsonSerializer.Deserialize<Dictionary<MemoryCollection, List<StoredPoint>>>(File.ReadAllText(_filePath));
        foreach (var (collection, points) in data ?? [])
        {
            foreach (var p in points)
            {
                _points[collection][p.Id] = new MemoryPoint(p.Id, p.Vectors, p.Payload);
            }
        }
    }

    private void Save()
    {
        if (_filePath is null)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var data = _points.ToDictionary(kv => kv.Key, kv => kv.Value.Values.Select(p => new StoredPoint(p.Id, p.Vectors.ToDictionary(), p.Payload)).ToList());
        var temp = _filePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(data));
        File.Move(temp, _filePath, overwrite: true);
    }
}
