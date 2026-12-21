namespace Factory.Contracts.Artifacts;

/// <summary>
/// 00_memory_context.json: written by the orchestrator before Intake (and refreshed before Planning).
/// The top similar completed runs and the most relevant lessons learned from episodic memory, so the
/// intake and planner agents can spot duplicates and avoid mistakes earlier runs already made.
/// </summary>
public sealed record MemoryContextArtifact
{
    public string SchemaVersion { get; init; } = ArtifactFiles.SchemaVersion;
    public required string RunId { get; init; }
    public required string ItemId { get; init; }
    public required MemoryRecallStage RecalledAtStage { get; init; }
    public required DateTime GeneratedUtc { get; init; }

    /// <summary>The text that was embedded and searched for.</summary>
    public required string QueryText { get; init; }

    /// <summary>False when the memory store or the embedder could not be reached; the run carries on without memory.</summary>
    public required bool MemoryAvailable { get; init; }

    /// <summary>Embedding model that produced the query vector, e.g. "local-hash-384" or "voyage-3.5".</summary>
    public required string EmbeddingModel { get; init; }

    /// <summary>A similar run scoring strictly above this cosine similarity is flagged as a potential duplicate.</summary>
    public required double DuplicateThreshold { get; init; }

    /// <summary>True when any similar run is above <see cref="DuplicateThreshold"/>.</summary>
    public required bool PotentialDuplicate { get; init; }

    public IReadOnlyList<RecalledRun> SimilarRuns { get; init; } = [];
    public IReadOnlyList<RecalledLesson> Lessons { get; init; } = [];
    public string Notes { get; init; } = "";
}

/// <summary>One approved, completed run found by similarity search in factory_completed_runs.</summary>
public sealed record RecalledRun
{
    public required string RunId { get; init; }
    public required string ItemId { get; init; }
    public required string Title { get; init; }
    public required string Summary { get; init; }
    public required double Score { get; init; }
    public required bool IsPotentialDuplicate { get; init; }
    public IReadOnlyList<string> ModifiedFiles { get; init; } = [];
    public IReadOnlyList<string> ArchitecturePatterns { get; init; } = [];
    public IReadOnlyList<StackLayer> StackTags { get; init; } = [];
    public required DateTime CompletedUtc { get; init; }
}

/// <summary>One lesson found by similarity search in factory_lessons_learned.</summary>
public sealed record RecalledLesson
{
    public required string LessonId { get; init; }
    public required string RunId { get; init; }
    public required string ItemId { get; init; }
    public required LessonCategory Category { get; init; }
    public required string Title { get; init; }
    public required string Problem { get; init; }
    public required string Resolution { get; init; }
    public required double Score { get; init; }
    public IReadOnlyList<StackLayer> StackTags { get; init; } = [];
}
