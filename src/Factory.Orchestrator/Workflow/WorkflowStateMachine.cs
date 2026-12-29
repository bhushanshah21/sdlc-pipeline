using Factory.Contracts.Artifacts;
using Factory.Contracts.Workflow;

namespace Factory.Orchestrator.Workflow;

public sealed class InvalidWorkflowTransitionException(string message) : InvalidOperationException(message);

/// <summary>
/// Pure transition rules for the factory. No I/O, so every rule is unit-testable.
/// <para>DevAttempts counts developer runs within the current review cycle (max 3).
/// ReviewCycles counts how often review or PR rejection sent work back (max 2).</para>
/// </summary>
public static class WorkflowStateMachine
{
    private static readonly Dictionary<WorkflowStage, WorkflowStage[]> Allowed = new()
    {
        [WorkflowStage.Intake] = [WorkflowStage.Planning, WorkflowStage.Failed],
        [WorkflowStage.Planning] = [WorkflowStage.AwaitingPlanApproval, WorkflowStage.Failed],
        [WorkflowStage.AwaitingPlanApproval] = [WorkflowStage.Developing, WorkflowStage.Designing, WorkflowStage.Planning, WorkflowStage.Failed],
        [WorkflowStage.Designing] = [WorkflowStage.AwaitingDesignApproval, WorkflowStage.Designing, WorkflowStage.Failed],
        [WorkflowStage.AwaitingDesignApproval] = [WorkflowStage.Developing, WorkflowStage.Designing, WorkflowStage.Failed],
        [WorkflowStage.Developing] = [WorkflowStage.QaTesting, WorkflowStage.Developing, WorkflowStage.Failed],
        [WorkflowStage.QaTesting] = [WorkflowStage.ParallelReview, WorkflowStage.Developing, WorkflowStage.Failed],
        [WorkflowStage.ParallelReview] = [WorkflowStage.AwaitingPrApproval, WorkflowStage.Developing, WorkflowStage.Failed],
        [WorkflowStage.AwaitingPrApproval] = [WorkflowStage.Completed, WorkflowStage.Developing, WorkflowStage.Failed],
        [WorkflowStage.Completed] = [],
        [WorkflowStage.Failed] = [],
    };

    public static IReadOnlyList<WorkflowStage> AllowedFrom(WorkflowStage stage) => Allowed[stage];

    public static bool CanTransition(WorkflowStage from, WorkflowStage to) => Allowed[from].Contains(to);

    public static void EnsureTransition(WorkflowStage from, WorkflowStage to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidWorkflowTransitionException($"A run cannot move from {from} to {to}.");
        }
    }

    public static WorkflowStage AfterIntake() => WorkflowStage.Planning;

    public static WorkflowStage AfterPlanning() => WorkflowStage.AwaitingPlanApproval;

    /// <param name="designRequired">True for UI work (see <see cref="Design.DesignDecision"/>): an approved plan goes to Designing first.</param>
    public static WorkflowStage OnPlanDecision(bool approved, bool designRequired = false) =>
        !approved ? WorkflowStage.Planning
        : designRequired ? WorkflowStage.Designing
        : WorkflowStage.Developing;

    /// <summary>
    /// Design retry loop: mockups that break the token rules go back to the designer until
    /// <see cref="WorkflowLimits.MaxDesignAttempts"/> attempts, then the run fails at Designing.
    /// </summary>
    /// <param name="designAttempts">Designer attempts in this revision, including the one that just finished.</param>
    public static WorkflowStage AfterDesign(bool mockupsFollowTheRules, int designAttempts) =>
        mockupsFollowTheRules ? WorkflowStage.AwaitingDesignApproval
        : designAttempts < WorkflowLimits.MaxDesignAttempts ? WorkflowStage.Designing
        : WorkflowStage.Failed;

    /// <summary>Approved mockups go to development; rejected ones go back to the designer with the feedback (a new revision).</summary>
    public static WorkflowStage OnDesignDecision(bool approved) =>
        approved ? WorkflowStage.Developing : WorkflowStage.Designing;

    /// <param name="devAttempts">Developer attempts so far, including the one that just finished.</param>
    public static WorkflowStage AfterDevelopment(DevStatus status, int devAttempts) => status switch
    {
        DevStatus.Failed when devAttempts < WorkflowLimits.MaxDevAttempts => WorkflowStage.Developing,
        DevStatus.Failed => WorkflowStage.Failed,
        _ => WorkflowStage.QaTesting,
    };

    /// <summary>
    /// Inner dev retry loop: a failed attempt (build/test failure, schema violation, failed verification)
    /// retries until <see cref="WorkflowLimits.MaxDevAttempts"/> attempts, then fails the run.
    /// </summary>
    /// <param name="devAttempts">Developer attempts so far, including the one that just finished.</param>
    public static WorkflowStage AfterDevelopmentAttempt(bool succeeded, int devAttempts) =>
        succeeded ? WorkflowStage.QaTesting
        : devAttempts < WorkflowLimits.MaxDevAttempts ? WorkflowStage.Developing
        : WorkflowStage.Failed;

    /// <param name="devAttempts">Developer attempts so far in this review cycle.</param>
    public static WorkflowStage AfterQa(QaVerdict verdict, int devAttempts) => verdict switch
    {
        QaVerdict.Pass => WorkflowStage.ParallelReview,
        _ when devAttempts < WorkflowLimits.MaxDevAttempts => WorkflowStage.Developing,
        _ => WorkflowStage.Failed,
    };

    /// <param name="reviewCycles">Rework cycles already used before this review.</param>
    public static WorkflowStage AfterReview(ReviewVerdict verdict, int reviewCycles) =>
        SendBackOrFinish(verdict == ReviewVerdict.Approved, WorkflowStage.AwaitingPrApproval, reviewCycles);

    /// <summary>Review rework loop: any Critical finding sends work back, at most <see cref="WorkflowLimits.MaxReviewCycles"/> times.</summary>
    /// <param name="criticalFindings">Critical findings in 05_combined_review.json.</param>
    /// <param name="reviewCycles">Rework cycles already used before this review.</param>
    public static WorkflowStage AfterReview(int criticalFindings, int reviewCycles) =>
        SendBackOrFinish(criticalFindings == 0, WorkflowStage.AwaitingPrApproval, reviewCycles);

    /// <param name="reviewCycles">Rework cycles already used before this decision.</param>
    public static WorkflowStage OnPrDecision(bool approved, int reviewCycles) =>
        SendBackOrFinish(approved, WorkflowStage.Completed, reviewCycles);

    private static WorkflowStage SendBackOrFinish(bool passed, WorkflowStage onPass, int reviewCycles) =>
        passed ? onPass
        : reviewCycles < WorkflowLimits.MaxReviewCycles ? WorkflowStage.Developing
        : WorkflowStage.Failed;

    /// <summary>Which saved artifacts a stage needs before a run can be resumed there.</summary>
    public static IReadOnlyList<ArtifactKind> PrerequisitesFor(WorkflowStage stage) => stage switch
    {
        WorkflowStage.Intake => [],
        WorkflowStage.Planning => [ArtifactKind.Intake],
        WorkflowStage.AwaitingPlanApproval => [ArtifactKind.Intake, ArtifactKind.Plan],
        WorkflowStage.Designing => [ArtifactKind.Intake, ArtifactKind.Plan],
        WorkflowStage.AwaitingDesignApproval => [ArtifactKind.Intake, ArtifactKind.Plan, ArtifactKind.Design],
        WorkflowStage.Developing => [ArtifactKind.Intake, ArtifactKind.Plan],
        WorkflowStage.QaTesting => [ArtifactKind.Intake, ArtifactKind.Plan, ArtifactKind.DevResult],
        WorkflowStage.ParallelReview => [ArtifactKind.Intake, ArtifactKind.Plan, ArtifactKind.DevResult, ArtifactKind.QaReport],
        WorkflowStage.AwaitingPrApproval => [ArtifactKind.Intake, ArtifactKind.Plan, ArtifactKind.DevResult, ArtifactKind.QaReport, ArtifactKind.Review],
        _ => throw new InvalidWorkflowTransitionException($"A run cannot be resumed at {stage}."),
    };

    /// <summary>True when a run can be resumed at <paramref name="stage"/>.</summary>
    public static bool IsResumableStage(WorkflowStage stage) => !stage.IsTerminal();
}
