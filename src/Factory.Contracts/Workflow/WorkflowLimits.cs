namespace Factory.Contracts.Workflow;

/// <summary>Rework limits enforced by the orchestrator state machine.</summary>
public static class WorkflowLimits
{
    /// <summary>Maximum number of developer attempts (first try plus QA-driven rework).</summary>
    public const int MaxDevAttempts = 3;

    /// <summary>Maximum number of review cycles that may send work back to development.</summary>
    public const int MaxReviewCycles = 2;
}
