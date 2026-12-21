namespace Factory.Contracts.Artifacts;

/// <summary>
/// 06_curated_memory.json: the Memory Curator Agent's distillation of a run after a human PR decision.
/// <see cref="CurationOutcome.Approved"/> records are indexed into factory_completed_runs and
/// factory_lessons_learned; <see cref="CurationOutcome.Rejected"/> records only add lessons, so unverified
/// code never becomes a "how we built it" memory. <see cref="RuleSuggestions"/> wait for a human in the dashboard
/// and are never written to CLAUDE.md or .claude/rules/ automatically.
/// </summary>
public sealed record CuratedMemoryRecord
{
    public string SchemaVersion { get; init; } = ArtifactFiles.SchemaVersion;
    public required string RunId { get; init; }
    public required string ItemId { get; init; }
    public required CurationOutcome Outcome { get; init; }
    public required string Title { get; init; }

    /// <summary>Concise, searchable summary of what was built (or attempted).</summary>
    public required string Summary { get; init; }

    /// <summary>Why it was built this way: the business reason and the key design decisions.</summary>
    public required string Rationale { get; init; }

    /// <summary>Paths relative to workspace/ that the approved change touched.</summary>
    public IReadOnlyList<string> ModifiedFiles { get; init; } = [];

    /// <summary>Reusable patterns, e.g. "IDbContextFactory per operation", "idempotent CREATE OR ALTER procedure".</summary>
    public IReadOnlyList<string> ArchitecturePatterns { get; init; } = [];

    public required IReadOnlyList<StackLayer> StackTags { get; init; }
    public IReadOnlyList<LessonLearned> LessonsLearned { get; init; } = [];
    public IReadOnlyList<RuleSuggestion> RuleSuggestions { get; init; } = [];
}

/// <summary>A mistake that cost a rework cycle or a human rejection, and what fixed it.</summary>
public sealed record LessonLearned
{
    public required LessonCategory Category { get; init; }
    public required string Title { get; init; }

    /// <summary>What went wrong, in terms another run can recognise.</summary>
    public required string Problem { get; init; }

    /// <summary>What fixed it (or what the human asked for).</summary>
    public required string Resolution { get; init; }

    /// <summary>True when the same cause came back in more than one rework cycle or run.</summary>
    public required bool Recurring { get; init; }

    /// <summary>Rule references such as OWASP-A03, WCAG-4.1.2 or EFCORE-N+1.</summary>
    public IReadOnlyList<string> RuleIds { get; init; } = [];
}

/// <summary>A proposed bullet for CLAUDE.md or a .claude/rules/*.md file. Flagged for human review only.</summary>
public sealed record RuleSuggestion
{
    /// <summary>"CLAUDE.md" or ".claude/rules/&lt;name&gt;.md".</summary>
    public required string TargetFile { get; init; }

    /// <summary>The bullet text to add, without the leading "- ".</summary>
    public required string Bullet { get; init; }

    public required string Rationale { get; init; }
}
