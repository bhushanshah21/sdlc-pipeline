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

    /// <summary>Points without a query (for browsing). Empty when the collection does not exist yet.</summary>
    Task<IReadOnlyList<MemoryHit>> ListAsync(MemoryCollection collection, int limit, CancellationToken cancellationToken);
}
