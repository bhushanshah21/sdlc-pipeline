namespace Factory.Contracts.Workflow;

/// <summary>Rework limits enforced by the orchestrator state machine.</summary>
public static class WorkflowLimits
{
    /// <summary>Maximum number of developer attempts (first try plus QA-driven rework).</summary>
    public const int MaxDevAttempts = 3;

    /// <summary>Maximum number of review cycles that may send work back to development.</summary>
    public const int MaxReviewCycles = 2;

    /// <summary>
    /// Designer attempts per design revision: a mockup that uses a literal color, an unknown token or an external file is
    /// sent back once with the violations, then the run fails at Designing.
    /// </summary>
    public const int MaxDesignAttempts = 2;
}
