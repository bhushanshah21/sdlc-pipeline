using Factory.Contracts.Artifacts;
using Factory.Contracts.Workflow;

namespace Factory.Orchestrator.Agents;

/// <summary>One request to one agent. <paramref name="ReviewCycle"/> is the number of review rework cycles used so far.</summary>
public sealed record AgentInvocation(
    Guid RunId,
    string ItemId,
    WorkflowStage Stage,
    string AgentName,
    ArtifactKind OutputKind,
    string Prompt,
    int Attempt = 1,
    int ReviewCycle = 0)
{
    /// <summary>The repository the agent works in (a registered project). Null uses the runner's default (factory root).</summary>
    public Configuration.FactoryPaths? Paths { get; init; }
}

public sealed record AgentUsage(long InputTokens, long OutputTokens, long CacheReadTokens, long CacheCreationTokens, decimal? CostUsd)
{
    public static AgentUsage None { get; } = new(0, 0, 0, 0, null);

    public AgentUsage Add(AgentUsage other) => new(
        InputTokens + other.InputTokens,
        OutputTokens + other.OutputTokens,
        CacheReadTokens + other.CacheReadTokens,
        CacheCreationTokens + other.CacheCreationTokens,
        CostUsd is null && other.CostUsd is null ? null : (CostUsd ?? 0) + (other.CostUsd ?? 0));
}

public enum AgentFailureKind
{
    None,
    AgentNotDefined,
    ProcessFailed,
    TimedOut,
    UnreadableOutput,
    SchemaViolation,
}

/// <summary>Outcome of an agent call, with everything the step log needs.</summary>
public sealed record AgentRunResult
{
    public required bool Succeeded { get; init; }
    public string? OutputJson { get; init; }
    public AgentFailureKind FailureKind { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<string> ValidationErrors { get; init; } = [];
    public TimeSpan Duration { get; init; }
    public AgentUsage Usage { get; init; } = AgentUsage.None;
    public int Attempts { get; init; } = 1;
    public int? ExitCode { get; init; }
    public string? RawOutput { get; init; }
    public string? SessionId { get; init; }
}

/// <summary>Runs a named agent and returns schema-validated JSON.</summary>
public interface IAgentRunner
{
    Task<AgentRunResult> RunAsync(AgentInvocation invocation, CancellationToken cancellationToken);
}
