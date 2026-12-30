using Factory.Contracts.Workflow;

namespace Factory.Orchestrator.Persistence;

/// <summary>
/// Durable state of one backlog item moving through the factory.
/// The latest artifact of each kind is kept on the run so any stage can be resumed
/// without replaying earlier agents; every attempt is also kept in <see cref="Steps"/>.
/// </summary>
public sealed class WorkflowRun
{
    public Guid Id { get; set; }

    /// <summary>The registered project the item belongs to. Null for runs from before projects existed (factory root).</summary>
    public Guid? ProjectId { get; set; }
    public Projects.FactoryProject? Project { get; set; }

    public required string ItemId { get; set; }
    public required string ItemTitle { get; set; }
    public string? ItemType { get; set; }
    public string? ItemPriority { get; set; }

    /// <summary>Intake provider that supplied the item (markdown, jira, freshdesk...).</summary>
    public required string Source { get; set; }
    public string? SourceReference { get; set; }

    public WorkflowStage Stage { get; set; } = WorkflowStage.Intake;

    /// <summary>The stage that failed, so the dashboard can offer "resume from here".</summary>
    public WorkflowStage? FailedAtStage { get; set; }

    /// <summary>True while a worker is executing an agent stage. Left true if the process dies, which is how recovery finds it.</summary>
    public bool IsExecuting { get; set; }

    /// <summary>
    /// True when a person stopped the run, or the factory restarted while it was in an agent stage. A paused run stays in its
    /// stage and is not queued again until someone resumes it. The stopped attempt is not counted.
    /// </summary>
    public bool IsPaused { get; set; }

    public DateTime? PausedUtc { get; set; }

    /// <summary>Who paused the run: the person who pressed Stop, or "system" after a restart.</summary>
    public string? PausedBy { get; set; }

    public string? PauseReason { get; set; }

    /// <summary>Developer attempts in the current review cycle (max <see cref="WorkflowLimits.MaxDevAttempts"/>).</summary>
    public int DevAttempts { get; set; }

    /// <summary>Times review or PR rejection sent work back to development (max <see cref="WorkflowLimits.MaxReviewCycles"/>).</summary>
    public int ReviewCycles { get; set; }

    /// <summary>Times a human rejected the plan and asked for a new one.</summary>
    public int PlanRevisions { get; set; }

    /// <summary>Times a human rejected the mockups and asked for a new design revision.</summary>
    public int DesignRevisions { get; set; }

    /// <summary>Designer attempts in the current revision (max <see cref="WorkflowLimits.MaxDesignAttempts"/>).</summary>
    public int DesignAttempts { get; set; }

    /// <summary>Feedback from the last rejection, QA failure or review, passed to the next agent.</summary>
    public string? PendingFeedback { get; set; }

    public string? LastError { get; set; }
    public string? LastErrorStackTrace { get; set; }

    public string? IntakeJson { get; set; }
    public string? PlanJson { get; set; }

    /// <summary>Latest 02_design.json (UI work only).</summary>
    public string? DesignJson { get; set; }

    /// <summary>Latest 02_design_check.json: tokens used, contrast, mockup rule check and screenshots (written by the orchestrator).</summary>
    public string? DesignCheckJson { get; set; }
    public string? DevResultJson { get; set; }
    public string? QaReportJson { get; set; }
    public string? ReviewJson { get; set; }

    /// <summary>Latest rework_instructions.json, including the cumulative history of every rework.</summary>
    public string? ReworkJson { get; set; }

    /// <summary>Latest 00_memory_context.json: what pre-flight recall found before Intake / Planning.</summary>
    public string? MemoryContextJson { get; set; }

    /// <summary>Factory version (with build metadata) that ran this run.</summary>
    public string? FactoryVersion { get; set; }

    /// <summary>
    /// <see cref="Projects.RunVersionSnapshot"/> as JSON: each agent's name, version and SHA-256 when the run started,
    /// and whether it was changed locally. Also written to .sdlc/runs/&lt;runId&gt;/run_versions.json and the PR description.
    /// </summary>
    public string? AgentVersionsJson { get; set; }

    /// <summary>The pull request the factory opened in the project's repository.</summary>
    public string? PullRequestUrl { get; set; }
    public int? PullRequestNumber { get; set; }

    /// <summary>Why the last attempt to push the branch or open the pull request failed (cleared on success).</summary>
    public string? PullRequestError { get; set; }
    public DateTime? PullRequestUpdatedUtc { get; set; }

    public long TotalInputTokens { get; set; }
    public long TotalOutputTokens { get; set; }
    public decimal TotalCostUsd { get; set; }

    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public required string CreatedBy { get; set; }

    /// <summary>Optimistic concurrency token; refreshed on every save.</summary>
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();

    public List<WorkflowStepLog> Steps { get; set; } = [];

    public List<MemoryCuration> Curations { get; set; } = [];
}
