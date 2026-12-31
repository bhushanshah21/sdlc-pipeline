using Factory.Contracts.Artifacts;
using Factory.Contracts.Intake;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Workflow;
using Factory.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Factory.Tests.Workflow;

public sealed class WorkflowEngineTests : IDisposable
{
    private readonly EngineHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task StartRun_RunsIntakeAndPlanning_ThenPausesForPlanApproval()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();

        var run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.AwaitingPlanApproval, run.Stage);
        Assert.False(run.IsExecuting);
        Assert.NotNull(run.IntakeJson);
        Assert.NotNull(run.PlanJson);
        Assert.Null(run.DevResultJson);
        Assert.Equal(["intake", "planner"], _h.Agents.Calls.Select(c => c.AgentName));

        // Every agent input and output is persisted with metrics.
        var agentSteps = run.Steps.Where(s => s.AgentName is not null).ToList();
        Assert.Equal(2, agentSteps.Count);
        Assert.All(agentSteps, s =>
        {
            Assert.Equal(StepOutcome.Succeeded, s.Outcome);
            Assert.NotNull(s.InputText);
            Assert.NotNull(s.OutputJson);
            Assert.Equal(100, s.InputTokens);
            Assert.Equal(250, s.DurationMs);
        });
        Assert.Equal(200, run.TotalInputTokens);
        Assert.Equal([1, 2, 3], run.Steps.Select(s => s.Sequence));

        // Artifacts land in .sdlc/runs/<runId>/ and the backlog item is marked in progress.
        Assert.True(File.Exists(Path.Combine(_h.Paths.RunDirectory(id), "01_intake.json")));
        Assert.True(File.Exists(Path.Combine(_h.Paths.RunDirectory(id), "02_plan.json")));
        Assert.Equal(BacklogStatus.InProgress, (await _h.Intake.GetItemAsync("FEAT-001"))!.Status);
    }

    [Fact]
    public async Task ApprovedRun_FlowsThroughDevQaAndParallelReview_ToPrApproval_ThenCompletes()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();

        await _h.Engine.ApproveAsync(id, "lead", "Looks good");
        await _h.Engine.ExecuteAsync(id);
        var atGate = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.AwaitingPrApproval, atGate.Stage);
        Assert.Equal(1, atGate.DevAttempts);
        Assert.Equal(0, atGate.ReviewCycles);
        var review = FactoryJson.Deserialize<ReviewReportArtifact>(atGate.ReviewJson!);
        Assert.Equal(ReviewVerdict.Approved, review.OverallVerdict);
        Assert.Equal([ReviewCategory.Codebase, ReviewCategory.Security, ReviewCategory.UiUx], review.Categories.Select(c => c.Category));
        Assert.Equal(1, _h.Agents.CallsTo(AgentCatalog.SecurityReviewer));

        await _h.Engine.ApproveAsync(id, "lead");
        var done = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.Completed, done.Stage);
        Assert.NotNull(done.CompletedUtc);
        Assert.Equal(BacklogStatus.Completed, (await _h.Intake.GetItemAsync("FEAT-001"))!.Status);
        Assert.Contains(done.Steps, s => s.Outcome == StepOutcome.Approved && s.Message!.Contains("Looks good", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(_h.Paths.RunDirectory(id), "05_combined_review.json")));
        Assert.All(["05_review_codebase.json", "05_review_security.json", "05_review_uiux.json"],
            f => Assert.True(File.Exists(Path.Combine(_h.Paths.RunDirectory(id), f)), f));
    }

    [Fact]
    public async Task RejectPlan_ReturnsToPlanning_AndPassesFeedbackToThePlanner()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();

        await _h.Engine.RejectAsync(id, "lead", "Also update the SSRS report parameters.");
        var rejected = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.Planning, rejected.Stage);
        Assert.Equal(1, rejected.PlanRevisions);
        Assert.Equal([id], _h.Queue.Enqueued.Where(q => q == id).Skip(1));

        await _h.Engine.ExecuteAsync(id);
        var replanned = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.AwaitingPlanApproval, replanned.Stage);
        Assert.Null(replanned.PendingFeedback);
        var secondPlannerCall = _h.Agents.Calls.Last(c => c.AgentName == AgentCatalog.Planner);
        Assert.Contains("Also update the SSRS report parameters.", secondPlannerCall.Prompt, StringComparison.Ordinal);
        Assert.Equal(2, secondPlannerCall.Attempt);
    }

    [Fact]
    public async Task Reject_RequiresFeedback()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => _h.Engine.RejectAsync(id, "lead", "  "));
    }

    [Fact]
    public async Task Approve_OutsideAGate_IsRefused()
    {
        var id = await _h.Engine.StartRunAsync("FEAT-001", "tester");

        await Assert.ThrowsAsync<InvalidWorkflowTransitionException>(() => _h.Engine.ApproveAsync(id, "lead"));
    }

    [Fact]
    public async Task QaFailsOnce_DeveloperReworks_ThenRunReachesPrApproval()
    {
        var qaCalls = 0;
        _h.Agents.Override = (inv, _) =>
        {
            if (inv.AgentName == AgentCatalog.Qa && ++qaCalls == 1)
            {
                return Task.FromResult<AgentRunResult?>(FakeAgentRunner.Success(
                    FactoryJson.Serialize(SampleArtifacts.QaReport(inv.RunId, inv.Attempt, QaVerdict.Fail))));
            }

            return Task.FromResult<AgentRunResult?>(null);
        };
        var id = await _h.StartAndRunToPlanApprovalAsync();

        await _h.Engine.ApproveAsync(id, "lead");
        await _h.Engine.ExecuteAsync(id);
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Equal(2, run.DevAttempts);
        var secondDev = _h.Agents.Calls.Where(c => c.AgentName == AgentCatalog.Developer).Last();
        Assert.Equal(2, secondDev.Attempt);
        Assert.Contains("Fix the region filter predicate.", secondDev.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QaKeepsFailing_RunFailsAfterThreeDevAttempts()
    {
        _h.Agents.QaVerdict = QaVerdict.Fail;
        var id = await _h.StartAndRunToPlanApprovalAsync();

        await _h.Engine.ApproveAsync(id, "lead");
        await _h.Engine.ExecuteAsync(id);
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.Failed, run.Stage);
        Assert.Equal(WorkflowStage.QaTesting, run.FailedAtStage);
        Assert.Equal(WorkflowLimits.MaxDevAttempts, run.DevAttempts);
        Assert.Equal(3, _h.Agents.CallsTo(AgentCatalog.Developer));
        Assert.Contains("attempt 3 of 3", run.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReviewKeepsRequestingChanges_RunFailsAfterTwoReviewCycles()
    {
        _h.Agents.ReviewVerdict = ReviewVerdict.ChangesRequested;
        var id = await _h.StartAndRunToPlanApprovalAsync();

        await _h.Engine.ApproveAsync(id, "lead");
        await _h.Engine.ExecuteAsync(id);
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.Failed, run.Stage);
        Assert.Equal(WorkflowStage.ParallelReview, run.FailedAtStage);
        Assert.Equal(WorkflowLimits.MaxReviewCycles, run.ReviewCycles);
        Assert.Equal(3, _h.Agents.CallsTo(AgentCatalog.Developer)); // initial + 2 rework cycles
        Assert.Equal(9, _h.Agents.Calls.Count(c => c.Stage == WorkflowStage.ParallelReview)); // 3 reviewers x 3 reviews
        Assert.Contains("Simulated finding", _h.Agents.Calls.Last(c => c.AgentName == AgentCatalog.Developer).Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectPr_SendsWorkBackToDevelopment_AndCountsAReviewCycle()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();
        await _h.Engine.ApproveAsync(id, "lead");
        await _h.Engine.ExecuteAsync(id);

        await _h.Engine.RejectAsync(id, "lead", "Rename the drop-down label to 'Sales region'.");
        var rejected = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.Developing, rejected.Stage);
        Assert.Equal(1, rejected.ReviewCycles);
        Assert.Equal(0, rejected.DevAttempts);

        await _h.Engine.ExecuteAsync(id);
        Assert.Equal(WorkflowStage.AwaitingPrApproval, (await _h.GetRunAsync(id)).Stage);
        Assert.Contains("Sales region", _h.Agents.Calls.Last(c => c.AgentName == AgentCatalog.Developer).Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentFailure_FailsTheRun_AndResumeContinuesFromTheCheckpoint()
    {
        var plannerCalls = 0;
        _h.Agents.Override = (inv, _) => Task.FromResult(
            inv.AgentName == AgentCatalog.Planner && ++plannerCalls == 1 ? FakeAgentRunner.Failure("CLI exited with code 1") : null);

        var id = await _h.StartAndRunToPlanApprovalAsync();
        var failed = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.Failed, failed.Stage);
        Assert.Equal(WorkflowStage.Planning, failed.FailedAtStage);
        Assert.Contains("CLI exited with code 1", failed.LastError, StringComparison.Ordinal);
        Assert.Contains(failed.Steps, s => s.Outcome == StepOutcome.Failed && s.AgentName == AgentCatalog.Planner);

        var resumed = await _h.Engine.ResumeFromStepAsync(id, WorkflowStage.Planning, "lead");
        Assert.Equal(WorkflowStage.Planning, resumed.Stage);
        Assert.Null(resumed.LastError);
        Assert.Contains(id, _h.Queue.Enqueued);

        await _h.Engine.ExecuteAsync(id);
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.AwaitingPlanApproval, run.Stage);
        Assert.Equal(1, _h.Agents.CallsTo(AgentCatalog.Intake)); // intake was not repeated
        Assert.Equal(2, plannerCalls);
        Assert.Contains(run.Steps, s => s.Outcome == StepOutcome.Resumed && s.Actor == "lead");
    }

    [Fact]
    public async Task Resume_AfterExhaustedDevAttempts_GrantsFreshAttempts()
    {
        _h.Agents.QaVerdict = QaVerdict.Fail;
        var id = await _h.StartAndRunToPlanApprovalAsync();
        await _h.Engine.ApproveAsync(id, "lead");
        await _h.Engine.ExecuteAsync(id);
        Assert.Equal(WorkflowStage.Failed, (await _h.GetRunAsync(id)).Stage);

        _h.Agents.QaVerdict = QaVerdict.Pass;
        await _h.Engine.ResumeFromStepAsync(id, WorkflowStage.Developing, "lead");
        await _h.Engine.ExecuteAsync(id);
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Equal(1, run.DevAttempts);
    }

    [Fact]
    public async Task Resume_WithoutTheArtifactsAStageNeeds_IsRefused()
    {
        _h.Agents.Override = (inv, _) => Task.FromResult(inv.AgentName == AgentCatalog.Intake ? FakeAgentRunner.Failure("boom") : null);
        var id = await _h.StartAndRunToPlanApprovalAsync();

        var ex = await Assert.ThrowsAsync<InvalidWorkflowTransitionException>(
            () => _h.Engine.ResumeFromStepAsync(id, WorkflowStage.QaTesting));

        Assert.Contains("01_intake.json", ex.Message, StringComparison.Ordinal);
        Assert.Equal(WorkflowStage.Failed, (await _h.GetRunAsync(id)).Stage);
    }

    [Theory]
    [InlineData(WorkflowStage.Completed)]
    [InlineData(WorkflowStage.Failed)]
    public async Task Resume_IntoATerminalStage_IsRefused(WorkflowStage target)
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();

        await Assert.ThrowsAsync<InvalidWorkflowTransitionException>(() => _h.Engine.ResumeFromStepAsync(id, target));
    }

    [Fact]
    public async Task Resume_OfACompletedRun_IsRefused()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();
        await _h.Engine.ApproveAsync(id, "lead");
        await _h.Engine.ExecuteAsync(id);
        await _h.Engine.ApproveAsync(id, "lead");

        await Assert.ThrowsAsync<InvalidWorkflowTransitionException>(() => _h.Engine.ResumeFromStepAsync(id, WorkflowStage.Planning));
    }

    [Fact]
    public async Task Resume_AtAnApprovalGate_WaitsForAHuman()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();
        await _h.Engine.RejectAsync(id, "lead", "Redo");
        _h.Agents.Override = (_, _) => Task.FromResult<AgentRunResult?>(FakeAgentRunner.Failure("planner down"));
        await _h.Engine.ExecuteAsync(id);

        var run = await _h.Engine.ResumeFromStepAsync(id, WorkflowStage.AwaitingPlanApproval, "lead");

        Assert.Equal(WorkflowStage.AwaitingPlanApproval, run.Stage);
        await _h.Engine.ExecuteAsync(id); // nothing to execute at a gate
        Assert.Equal(WorkflowStage.AwaitingPlanApproval, (await _h.GetRunAsync(id)).Stage);
    }

    [Fact]
    public async Task Cancellation_MidStage_LeavesACheckpoint_ThatRecoveryResumes_WhenAutoResumeIsOn()
    {
        using var h = new EngineHarness(options: new Orchestrator.Configuration.FactoryOptions { AutoResumeInterruptedRuns = true });
        using var cts = new CancellationTokenSource();
        h.Agents.Override = async (inv, ct) =>
        {
            if (inv.AgentName == AgentCatalog.Planner && h.Agents.CallsTo(AgentCatalog.Planner) == 1)
            {
                await cts.CancelAsync();
                await Task.Delay(Timeout.Infinite, ct);
            }

            return null;
        };
        var id = await h.Engine.StartRunAsync("FEAT-001", "tester");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Engine.ExecuteAsync(id, cts.Token));
        var interrupted = await h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.Planning, interrupted.Stage);
        Assert.True(interrupted.IsExecuting);
        Assert.NotNull(interrupted.IntakeJson);

        // Simulates a process restart: the worker calls RecoverInterruptedRunsAsync on start-up.
        var recovered = await h.Engine.RecoverInterruptedRunsAsync();
        Assert.Equal(1, recovered);
        Assert.Equal(2, h.Queue.Enqueued.Count(q => q == id));

        await h.Engine.ExecuteAsync(id);
        var run = await h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.AwaitingPlanApproval, run.Stage);
        Assert.Equal(1, h.Agents.CallsTo(AgentCatalog.Intake));
        Assert.Contains(run.Steps, s => s.Outcome == StepOutcome.Recovered);
    }

    [Fact]
    public async Task Recovery_WithAutoResume_RequeuesRunsWaitingInAgentStages_ButNotGatesOrFinishedRuns()
    {
        using var h = new EngineHarness(options: new Orchestrator.Configuration.FactoryOptions { AutoResumeInterruptedRuns = true });
        var atGate = await h.StartAndRunToPlanApprovalAsync("FEAT-001");
        var queued = await h.Engine.StartRunAsync("BUG-001", "tester"); // never executed
        h.Queue.Enqueued.Clear();

        var recovered = await h.Engine.RecoverInterruptedRunsAsync();

        Assert.Equal(1, recovered);
        Assert.Equal([queued], h.Queue.Enqueued);
        Assert.DoesNotContain(atGate, h.Queue.Enqueued);
    }

    [Fact]
    public async Task StartRun_RefusesASecondActiveRunForTheSameItem()
    {
        await _h.Engine.StartRunAsync("FEAT-001", "tester");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _h.Engine.StartRunAsync("FEAT-001", "tester"));
        Assert.Contains("already has an active run", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartRun_ForUnknownItem_Throws() =>
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _h.Engine.StartRunAsync("NOPE-404", "tester"));

    [Fact]
    public async Task UnexpectedException_IsRecordedWithStackTrace()
    {
        _h.Agents.Override = (inv, _) => inv.AgentName == AgentCatalog.Intake
            ? throw new InvalidOperationException("disk on fire")
            : Task.FromResult<AgentRunResult?>(null);

        var id = await _h.StartAndRunToPlanApprovalAsync();
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.Failed, run.Stage);
        Assert.Equal(WorkflowStage.Intake, run.FailedAtStage);
        Assert.Contains("disk on fire", run.LastError, StringComparison.Ordinal);
        Assert.Contains("FakeAgentRunner", run.LastErrorStackTrace, StringComparison.Ordinal);
        Assert.Contains(run.Steps, s => s.StackTrace is not null);
    }

    [Fact]
    public async Task ArtifactRunIds_AreForcedToTheRunsOwnId()
    {
        _h.Agents.Override = (inv, _) => Task.FromResult(inv.AgentName == AgentCatalog.Intake
            ? FakeAgentRunner.Success(FactoryJson.Serialize(SampleArtifacts.Intake(Guid.NewGuid(), "WRONG-ID")))
            : null);

        var id = await _h.StartAndRunToPlanApprovalAsync();
        var intake = FactoryJson.Deserialize<IntakeArtifact>((await _h.GetRunAsync(id)).IntakeJson!);

        Assert.Equal(id.ToString("D"), intake.RunId);
        Assert.Equal("FEAT-001", intake.ItemId);
    }

    [Fact]
    public async Task ConcurrentEdits_AreDetectedByTheConcurrencyToken()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();
        await using var first = _h.Db.CreateDbContext();
        await using var second = _h.Db.CreateDbContext();
        var a = await first.Runs.SingleAsync(r => r.Id == id);
        var b = await second.Runs.SingleAsync(r => r.Id == id);

        a.PendingFeedback = "first";
        await first.SaveChangesAsync();
        b.PendingFeedback = "second";

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
    }
}
