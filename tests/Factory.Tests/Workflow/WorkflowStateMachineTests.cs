using Factory.Contracts.Artifacts;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Workflow;

namespace Factory.Tests.Workflow;

public sealed class WorkflowStateMachineTests
{
    [Theory]
    [InlineData(WorkflowStage.Intake, WorkflowStage.Planning)]
    [InlineData(WorkflowStage.Planning, WorkflowStage.AwaitingPlanApproval)]
    [InlineData(WorkflowStage.AwaitingPlanApproval, WorkflowStage.Developing)]
    [InlineData(WorkflowStage.AwaitingPlanApproval, WorkflowStage.Planning)]
    [InlineData(WorkflowStage.Developing, WorkflowStage.QaTesting)]
    [InlineData(WorkflowStage.QaTesting, WorkflowStage.ParallelReview)]
    [InlineData(WorkflowStage.QaTesting, WorkflowStage.Developing)]
    [InlineData(WorkflowStage.ParallelReview, WorkflowStage.AwaitingPrApproval)]
    [InlineData(WorkflowStage.ParallelReview, WorkflowStage.Developing)]
    [InlineData(WorkflowStage.AwaitingPrApproval, WorkflowStage.Completed)]
    [InlineData(WorkflowStage.AwaitingPrApproval, WorkflowStage.Developing)]
    public void AllowedTransitions(WorkflowStage from, WorkflowStage to) =>
        Assert.True(WorkflowStateMachine.CanTransition(from, to));

    [Theory]
    [InlineData(WorkflowStage.Intake, WorkflowStage.Developing)]
    [InlineData(WorkflowStage.Planning, WorkflowStage.Developing)]
    [InlineData(WorkflowStage.Developing, WorkflowStage.AwaitingPrApproval)]
    [InlineData(WorkflowStage.QaTesting, WorkflowStage.Completed)]
    [InlineData(WorkflowStage.Completed, WorkflowStage.Developing)]
    [InlineData(WorkflowStage.Failed, WorkflowStage.Planning)]
    public void ForbiddenTransitions_Throw(WorkflowStage from, WorkflowStage to)
    {
        Assert.False(WorkflowStateMachine.CanTransition(from, to));
        Assert.Throws<InvalidWorkflowTransitionException>(() => WorkflowStateMachine.EnsureTransition(from, to));
    }

    [Fact]
    public void EveryNonTerminalStage_CanFail()
    {
        foreach (var stage in Enum.GetValues<WorkflowStage>().Where(s => !s.IsTerminal()))
        {
            Assert.True(WorkflowStateMachine.CanTransition(stage, WorkflowStage.Failed), stage.ToString());
        }
    }

    [Theory]
    [InlineData(1, WorkflowStage.Developing)]
    [InlineData(2, WorkflowStage.Developing)]
    [InlineData(3, WorkflowStage.Failed)]
    public void QaFailure_ReturnsToDevelopment_UntilThreeAttempts(int devAttempts, WorkflowStage expected) =>
        Assert.Equal(expected, WorkflowStateMachine.AfterQa(QaVerdict.Fail, devAttempts));

    [Fact]
    public void QaPass_GoesToParallelReview() =>
        Assert.Equal(WorkflowStage.ParallelReview, WorkflowStateMachine.AfterQa(QaVerdict.Pass, 3));

    [Theory]
    [InlineData(DevStatus.Succeeded, 1, WorkflowStage.QaTesting)]
    [InlineData(DevStatus.Partial, 3, WorkflowStage.QaTesting)]
    [InlineData(DevStatus.Failed, 2, WorkflowStage.Developing)]
    [InlineData(DevStatus.Failed, 3, WorkflowStage.Failed)]
    public void AfterDevelopment(DevStatus status, int attempts, WorkflowStage expected) =>
        Assert.Equal(expected, WorkflowStateMachine.AfterDevelopment(status, attempts));

    [Theory]
    [InlineData(ReviewVerdict.Approved, 0, WorkflowStage.AwaitingPrApproval)]
    [InlineData(ReviewVerdict.Approved, 2, WorkflowStage.AwaitingPrApproval)]
    [InlineData(ReviewVerdict.ChangesRequested, 0, WorkflowStage.Developing)]
    [InlineData(ReviewVerdict.ChangesRequested, 1, WorkflowStage.Developing)]
    [InlineData(ReviewVerdict.ChangesRequested, 2, WorkflowStage.Failed)]
    public void AfterReview_AllowsTwoReworkCycles(ReviewVerdict verdict, int cyclesUsed, WorkflowStage expected) =>
        Assert.Equal(expected, WorkflowStateMachine.AfterReview(verdict, cyclesUsed));

    [Theory]
    [InlineData(true, 2, WorkflowStage.Completed)]
    [InlineData(false, 1, WorkflowStage.Developing)]
    [InlineData(false, 2, WorkflowStage.Failed)]
    public void PrDecision(bool approved, int cyclesUsed, WorkflowStage expected) =>
        Assert.Equal(expected, WorkflowStateMachine.OnPrDecision(approved, cyclesUsed));

    [Fact]
    public void PlanDecision_ApproveDevelops_RejectReplans()
    {
        Assert.Equal(WorkflowStage.Developing, WorkflowStateMachine.OnPlanDecision(approved: true));
        Assert.Equal(WorkflowStage.Planning, WorkflowStateMachine.OnPlanDecision(approved: false));
    }

    [Fact]
    public void ResumePrerequisites_GrowAlongThePipeline()
    {
        Assert.Empty(WorkflowStateMachine.PrerequisitesFor(WorkflowStage.Intake));
        Assert.Equal([ArtifactKind.Intake], WorkflowStateMachine.PrerequisitesFor(WorkflowStage.Planning));
        Assert.Contains(ArtifactKind.DevResult, WorkflowStateMachine.PrerequisitesFor(WorkflowStage.QaTesting));
        Assert.Contains(ArtifactKind.Review, WorkflowStateMachine.PrerequisitesFor(WorkflowStage.AwaitingPrApproval));
        Assert.Throws<InvalidWorkflowTransitionException>(() => WorkflowStateMachine.PrerequisitesFor(WorkflowStage.Completed));
    }

    [Fact]
    public void ApprovalGates_AreTheTwoAwaitingStages()
    {
        var gates = Enum.GetValues<WorkflowStage>().Where(s => s.IsApprovalGate()).ToList();

        Assert.Equal([WorkflowStage.AwaitingPlanApproval, WorkflowStage.AwaitingPrApproval], gates);
    }

    [Theory]
    [InlineData(true, 1, WorkflowStage.QaTesting)]
    [InlineData(true, 3, WorkflowStage.QaTesting)]
    [InlineData(false, 1, WorkflowStage.Developing)]
    [InlineData(false, 2, WorkflowStage.Developing)]
    [InlineData(false, 3, WorkflowStage.Failed)]
    public void DevRetryLoop_RetriesUntilThreeAttempts(bool succeeded, int attempts, WorkflowStage expected) =>
        Assert.Equal(expected, WorkflowStateMachine.AfterDevelopmentAttempt(succeeded, attempts));

    [Theory]
    [InlineData(0, 0, WorkflowStage.AwaitingPrApproval)]
    [InlineData(0, 2, WorkflowStage.AwaitingPrApproval)]
    [InlineData(1, 0, WorkflowStage.Developing)]
    [InlineData(3, 1, WorkflowStage.Developing)]
    [InlineData(1, 2, WorkflowStage.Failed)]
    public void ReviewReworkLoop_AnyCriticalSendsWorkBack_AtMostTwice(int critical, int cyclesUsed, WorkflowStage expected) =>
        Assert.Equal(expected, WorkflowStateMachine.AfterReview(critical, cyclesUsed));

    [Fact]
    public void ResumingReviewOrPrGate_NeedsTheQaReport() =>
        Assert.Contains(ArtifactKind.QaReport, WorkflowStateMachine.PrerequisitesFor(WorkflowStage.ParallelReview));
}
