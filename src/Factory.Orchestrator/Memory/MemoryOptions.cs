namespace Factory.Orchestrator.Memory;

/// <summary>Bound from "Factory:Memory".</summary>
public sealed class MemoryOptions
{
    /// <summary>Turns pre-flight recall and post-approval curation on or off.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Qdrant (docker compose up -d qdrant) or InMemory (tests and offline demos).</summary>
    public MemoryStoreKind Store { get; set; } = MemoryStoreKind.Qdrant;

    public QdrantOptions Qdrant { get; set; } = new();

    public EmbeddingOptions Embedding { get; set; } = new();

    /// <summary>Optional JSON file the InMemory store loads and saves, so offline demos keep their memory. Empty = memory only.</summary>
    public string InMemoryFilePath { get; set; } = "";

    /// <summary>How many similar completed runs pre-flight recall returns.</summary>
    public int RecallTopRuns { get; set; } = 3;

    /// <summary>How many lessons learned pre-flight recall returns.</summary>
    public int RecallTopLessons { get; set; } = 3;

    /// <summary>A similar run scoring strictly above this cosine similarity is flagged as a potential duplicate.</summary>
    public double DuplicateThreshold { get; set; } = 0.85;

    /// <summary>Hits below this score are dropped from the memory context (0 keeps the top N whatever the score).</summary>
    public double MinRelevanceScore { get; set; }

    /// <summary>
    /// Lesson categories that count as general lessons: recalled by every project whose IncludeSharedLessons is on, not only the
    /// project that learned them. Completed runs are never shared across projects.
    /// </summary>
    public List<string> SharedLessonCategories { get; set; } = ["Owasp", "Accessibility", "Sql"];

    /// <summary>Run the curator when a human approves a PR (indexes the run and its lessons).</summary>
    public bool CurateOnApproval { get; set; } = true;

    /// <summary>Run the curator when a human rejects a PR with feedback (indexes lessons only).</summary>
    public bool CurateOnRejection { get; set; } = true;
}

public enum MemoryStoreKind
{
    Qdrant,
    InMemory,
}

public sealed class QdrantOptions
{
    /// <summary>REST endpoint of Qdrant (port 6333 in docker-compose.yml).</summary>
    public string Url { get; set; } = "http://localhost:6333";

    /// <summary>Only when Qdrant runs with QDRANT__SERVICE__API_KEY. Set it with user-secrets or an environment variable, never in git.</summary>
    public string? ApiKey { get; set; }

    public string CompletedRunsCollection { get; set; } = "factory_completed_runs";

    public string LessonsCollection { get; set; } = "factory_lessons_learned";

    public int TimeoutSeconds { get; set; } = 10;
}

public enum EmbeddingProvider
{
    /// <summary>Deterministic feature-hashing embedder: no network, no API key. The default.</summary>
    Local,
    OpenAI,
    Voyage,
    Ollama,
}

public sealed class EmbeddingOptions
{
    public EmbeddingProvider Provider { get; set; } = EmbeddingProvider.Local;

    /// <summary>Model name. Defaults: text-embedding-3-small (OpenAI), voyage-3.5 (Voyage), nomic-embed-text (Ollama).</summary>
    public string? Model { get; set; }

    /// <summary>Override the provider's base URL (e.g. an Azure/OpenAI-compatible gateway or a remote Ollama).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>OpenAI or Voyage key. Only from user-secrets or environment variables (Factory__Memory__Embedding__ApiKey).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Vector size. Local: defaults to 384. OpenAI/Voyage: sent as the requested output size when set.</summary>
    public int? Dimensions { get; set; }

    public int TimeoutSeconds { get; set; } = 30;
}
