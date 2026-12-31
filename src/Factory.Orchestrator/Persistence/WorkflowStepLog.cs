using Factory.Contracts.Workflow;

namespace Factory.Orchestrator.Persistence;

public enum StepOutcome
{
    Started,
    Succeeded,
    Failed,
    Approved,
    Rejected,
    Resumed,
    Recovered,

    /// <summary>The run was stopped by a person or held after a restart; it waits for Resume. Stored as text, so the order is free.</summary>
    Paused,
}

/// <summary>One immutable entry in a run's trace: an agent call, a human decision or a resume.</summary>
public sealed class WorkflowStepLog
{
    public long Id { get; set; }
    public Guid RunId { get; set; }
    public WorkflowRun? Run { get; set; }

    /// <summary>1-based order of the entry within its run.</summary>
    public int Sequence { get; set; }

    public WorkflowStage Stage { get; set; }
    public StepOutcome Outcome { get; set; }

    /// <summary>Agent name (intake, planner, developer...), or null for human/system entries.</summary>
    public string? AgentName { get; set; }

    /// <summary>The agent file's declared version when it ran (frontmatter "version:").</summary>
    public string? AgentVersion { get; set; }

    /// <summary>SHA-256 of the agent file when it ran (LF-normalised), so edited copies are traceable.</summary>
    public string? AgentSha256 { get; set; }

    /// <summary>Who or what produced the entry: "system", "agent" or the dashboard user.</summary>
    public required string Actor { get; set; }

    /// <summary>Attempt number within the stage (dev attempt, review cycle, plan revision).</summary>
    public int Attempt { get; set; }

    public string? Message { get; set; }

    /// <summary>The prompt sent to the agent.</summary>
    public string? InputText { get; set; }

    /// <summary>Validated JSON artifact returned by the agent.</summary>
    public string? OutputJson { get; set; }

    /// <summary>Raw CLI output, kept for failed calls (truncated).</summary>
    public string? RawOutput { get; set; }

    public string? ValidationErrors { get; set; }
    public string? ErrorMessage { get; set; }
    public string? StackTrace { get; set; }

    public int? ExitCode { get; set; }
    public long DurationMs { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CacheReadTokens { get; set; }
    public long CacheCreationTokens { get; set; }
    public decimal? CostUsd { get; set; }
    public string? AgentSessionId { get; set; }

    public DateTime StartedUtc { get; set; }
    public DateTime CompletedUtc { get; set; }
}
