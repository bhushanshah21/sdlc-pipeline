namespace Factory.Orchestrator.Memory;

/// <summary>Documents are what gets stored; queries are what recall searches with (Voyage embeds them differently).</summary>
public enum EmbeddingPurpose
{
    Document,
    Query,
}

/// <summary>Turns text into a vector for the memory store.</summary>
public interface IEmbeddingService
{
    /// <summary>Stored with every memory, e.g. "local-hash-384" or "voyage:voyage-3.5".</summary>
    string ModelId { get; }

    Task<float[]> EmbedAsync(string text, EmbeddingPurpose purpose, CancellationToken cancellationToken);
}

public sealed class EmbeddingException(string message, Exception? inner = null) : Exception(message, inner);
