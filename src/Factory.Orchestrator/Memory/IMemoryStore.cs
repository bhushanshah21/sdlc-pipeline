namespace Factory.Orchestrator.Memory;

/// <summary>Vector store for episodic memory. <see cref="QdrantMemoryStore"/> in production, <see cref="InMemoryMemoryStore"/> offline.</summary>
public interface IMemoryStore
{
    /// <summary>Human-readable target, e.g. "Qdrant at http://localhost:6333".</summary>
    string Description { get; }

    Task<MemoryStoreHealth> CheckHealthAsync(CancellationToken cancellationToken);

    /// <summary>Creates the collection on first use (one cosine named vector per name in the first point, sized from it) and upserts the points.</summary>
    Task UpsertAsync(MemoryCollection collection, IReadOnlyList<MemoryPoint> points, CancellationToken cancellationToken);

    /// <summary>Nearest neighbours on the named vector by cosine similarity, best first. Empty when the collection does not exist yet.</summary>
    Task<IReadOnlyList<MemoryHit>> SearchAsync(MemoryCollection collection, string vectorName, float[] vector, int limit, CancellationToken cancellationToken);

    /// <summary>Like <see cref="SearchAsync(MemoryCollection, string, float[], int, CancellationToken)"/>, only over points the filter keeps.</summary>
    Task<IReadOnlyList<MemoryHit>> SearchAsync(MemoryCollection collection, string vectorName, float[] vector, int limit, MemoryFilter? filter,
        CancellationToken cancellationToken) =>
        filter is null or { ProjectKey: null }
            ? SearchAsync(collection, vectorName, vector, limit, cancellationToken)
            : throw new NotSupportedException($"{GetType().Name} cannot filter memory by project.");

    /// <summary>Points without a query (for browsing). Empty when the collection does not exist yet.</summary>
    Task<IReadOnlyList<MemoryHit>> ListAsync(MemoryCollection collection, int limit, CancellationToken cancellationToken);

    /// <summary>Like <see cref="ListAsync(MemoryCollection, int, CancellationToken)"/>, only over points the filter keeps.</summary>
    Task<IReadOnlyList<MemoryHit>> ListAsync(MemoryCollection collection, int limit, MemoryFilter? filter, CancellationToken cancellationToken) =>
        filter is null or { ProjectKey: null }
            ? ListAsync(collection, limit, cancellationToken)
            : throw new NotSupportedException($"{GetType().Name} cannot filter memory by project.");
}

/// <summary>
/// Which points a project may see: its own (payload <c>projectKey</c>), plus lessons in <see cref="SharedCategories"/> from
/// any project. A null <see cref="ProjectKey"/> means no filter (runs from before projects existed see everything).
/// </summary>
public sealed record MemoryFilter(string? ProjectKey, IReadOnlyList<string>? SharedCategories = null)
{
    public const string ProjectKeyField = "projectKey";
    public const string CategoryField = "category";

    /// <summary>The same rule <see cref="QdrantMemoryStore"/> sends to Qdrant, for stores that filter in memory.</summary>
    public bool Matches(System.Text.Json.Nodes.JsonObject payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (ProjectKey is null)
        {
            return true;
        }

        if (payload.TryGetPropertyValue(ProjectKeyField, out var key) && key?.GetValueKind() == System.Text.Json.JsonValueKind.String
            && string.Equals(key.GetValue<string>(), ProjectKey, StringComparison.Ordinal))
        {
            return true;
        }

        return SharedCategories is { Count: > 0 }
               && payload.TryGetPropertyValue(CategoryField, out var category) && category?.GetValueKind() == System.Text.Json.JsonValueKind.String
               && SharedCategories.Contains(category.GetValue<string>(), StringComparer.Ordinal);
    }
}

/// <summary>The memory a run may recall: its project's (by key), plus shared lessons when the project allows them.</summary>
public sealed record MemoryScope(string? ProjectKey, bool IncludeSharedLessons = true)
{
    public static MemoryScope Unscoped { get; } = new(ProjectKey: null);
}
