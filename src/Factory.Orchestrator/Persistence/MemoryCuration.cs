using Factory.Contracts.Artifacts;

namespace Factory.Orchestrator.Persistence;

public enum CurationStatus
{
    /// <summary>Queued in the same save as the human's PR decision; survives restarts.</summary>
    Pending,
    Running,
    Succeeded,
    Failed,
}

/// <summary>
/// One run of the Memory Curator Agent, created when a human approves or rejects a PR. Kept apart from
/// <see cref="WorkflowRun"/> so curating never races the engine (which may already be reworking a rejected PR).
/// </summary>
public sealed class MemoryCuration
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public WorkflowRun? Run { get; set; }
    public required string ItemId { get; set; }

    public CurationOutcome Outcome { get; set; }
    public CurationStatus Status { get; set; } = CurationStatus.Pending;

    /// <summary>1-based curation number within the run (a run can be rejected, reworked and approved).</summary>
    public int Sequence { get; set; }

    public required string RequestedBy { get; set; }

    /// <summary>The approval comment or the rejection feedback the human typed.</summary>
    public string? HumanComment { get; set; }

    public int Attempts { get; set; }

    /// <summary>Validated 06_curated_memory.json.</summary>
    public string? CuratedJson { get; set; }

    public string? PromptText { get; set; }
    public string? RawOutput { get; set; }
    public string? Error { get; set; }

    public int IndexedRuns { get; set; }
    public int IndexedLessons { get; set; }
    public string? EmbeddingModel { get; set; }

    public long DurationMs { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public decimal? CostUsd { get; set; }

    public DateTime CreatedUtc { get; set; }
    public DateTime? StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }

    public List<RuleSuggestionRecord> RuleSuggestions { get; set; } = [];
}

public enum RuleSuggestionStatus
{
    Pending,
    Accepted,
    Dismissed,
}

/// <summary>
/// A curator's proposed bullet for CLAUDE.md or .claude/rules/*.md. Accepting records the decision only;
/// nothing ever edits those files automatically. An engineer adds accepted bullets in a normal reviewed PR.
/// </summary>
public sealed class RuleSuggestionRecord
{
    public Guid Id { get; set; }
    public Guid CurationId { get; set; }
    public MemoryCuration? Curation { get; set; }
    public Guid RunId { get; set; }
    public required string ItemId { get; set; }
    public required string TargetFile { get; set; }
    public required string Bullet { get; set; }
    public required string Rationale { get; set; }
    public RuleSuggestionStatus Status { get; set; } = RuleSuggestionStatus.Pending;
    public DateTime CreatedUtc { get; set; }
    public string? DecidedBy { get; set; }
    public DateTime? DecidedUtc { get; set; }
    public string? DecisionNote { get; set; }
}
