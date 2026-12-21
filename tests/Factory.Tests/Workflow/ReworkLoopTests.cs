using Factory.Contracts.Artifacts;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Workflow;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Workflow;

/// <summary>Inner dev retry loop (max 3 attempts), parallel review fan-out/fan-in and the review rework loop (max 2 cycles).</summary>
public sealed class ReworkLoopTests : IDisposable
{
    private readonly ScriptedVerifier _verifier = new();
    private readonly EngineHarness _h;

    public ReworkLoopTests() => _h = new EngineHarness(_verifier);

    public void Dispose() => _h.Dispose();

    private static Task<AgentRunResult?> Json(object artifact) =>
        Task.FromResult<AgentRunResult?>(FakeAgentRunner.Success(FactoryJson.Serialize(artifact)));

    private static ReworkInstructionsArtifact Rework(WorkflowRun run) => FactoryJson.Deserialize<ReworkInstructionsArtifact>(run.ReworkJson!);

    private IReadOnlyList<AgentInvocation> DevCalls => _h.Agents.Calls.Where(c => c.AgentName == AgentCatalog.Developer).ToList();

    [Fact]
    public async Task BuildFailure_IsRetried_WithTheCompilerErrorInjectedIntoTheNextAttempt()
    {
        _h.Agents.Override = (inv, _) => inv.AgentName == AgentCatalog.Developer && inv.Attempt == 1
            ? Json(SampleArtifacts.FailedBuild(inv.RunId, inv.ItemId, 1))
            : Task.FromResult<AgentRunResult?>(null);

        var id = await _h.RunPastPlanApprovalAsync();
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Equal(2, run.DevAttempts);
        Assert.Equal(1, _h.Agents.CallsTo(AgentCatalog.Qa)); // the failed attempt never reached QA
        var retry = DevCalls[1];
        Assert.Equal(2, retry.Attempt);
        Assert.Contains("error CS0103", retry.Prompt, StringComparison.Ordinal);
        Assert.Contains("rework_instructions.json", retry.Prompt, StringComparison.Ordinal);
        Assert.Equal(ReworkTrigger.DevFailure, Rework(run).Current.Trigger);
        Assert.True(File.Exists(Path.Combine(_h.Paths.RunDirectory(id), "rework_instructions.json")));
        Assert.Contains(run.Steps, s => s.Message?.Contains("Dev attempt 1 of 3 failed", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task DevKeepsFailing_StopsAfterThreeAttempts_WithoutRunningQa()
    {
        _h.Agents.Override = (inv, _) => inv.AgentName == AgentCatalog.Developer
            ? Json(SampleArtifacts.FailedBuild(inv.RunId, inv.ItemId, inv.Attempt))
            : Task.FromResult<AgentRunResult?>(null);

        var id = await _h.RunPastPlanApprovalAsync();
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.Failed, run.Stage);
        Assert.Equal(WorkflowStage.Developing, run.FailedAtStage);
        Assert.Equal(WorkflowLimits.MaxDevAttempts, run.DevAttempts);
        Assert.Equal(3, DevCalls.Count);
        Assert.Equal(0, _h.Agents.CallsTo(AgentCatalog.Qa));
        Assert.Contains("attempt 3 of 3", run.LastError, StringComparison.Ordinal);
        Assert.Contains("error CS0103", run.LastError, StringComparison.Ordinal);

        // Every failed attempt is kept: two in the history, the third as the current entry.
        var rework = Rework(run);
        Assert.Equal(2, rework.History.Count);
        Assert.Equal(3, rework.Current.Sequence);
        Assert.Contains("\"history\"", DevCalls[2].Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SchemaViolation_CountsAsAFailedAttempt_AndTheErrorsAreSentBack()
    {
        _h.Agents.Override = (inv, _) => Task.FromResult(inv.AgentName == AgentCatalog.Developer && inv.Attempt == 1
            ? new AgentRunResult
            {
                Succeeded = false,
                FailureKind = AgentFailureKind.SchemaViolation,
                Error = "Output of 'developer' does not match DevResult schema.",
                ValidationErrors = ["/commitSha: value does not match pattern"],
            }
            : null);

        var id = await _h.RunPastPlanApprovalAsync();
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Equal(2, run.DevAttempts);
        Assert.Contains("/commitSha: value does not match pattern", DevCalls[1].Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingDeveloperAgent_FailsAtOnce_BecauseRetryingCannotHelp()
    {
        _h.Agents.Override = (inv, _) => Task.FromResult(inv.AgentName == AgentCatalog.Developer
            ? new AgentRunResult { Succeeded = false, FailureKind = AgentFailureKind.AgentNotDefined, Error = "Agent 'developer' is not defined." }
            : null);

        var id = await _h.RunPastPlanApprovalAsync();
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.Failed, run.Stage);
        Assert.Single(DevCalls);
        Assert.Contains("not defined", run.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OrchestratorVerificationFailure_SendsTheDeveloperBack_EvenWhenItReportedSuccess()
    {
        _verifier.Results.Enqueue(new WorkspaceVerification(false, "dotnet test --nologo --no-build", "Failed SalesTests.Totals [12 ms]"));

        var id = await _h.RunPastPlanApprovalAsync();
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Equal(2, DevCalls.Count);
        Assert.Equal(2, _verifier.Calls);
        Assert.Contains("Failed SalesTests.Totals", DevCalls[1].Prompt, StringComparison.Ordinal);
        Assert.Equal(ReworkTrigger.BuildVerification, Rework(run).Current.Trigger);
    }

    [Fact]
    public async Task DestructiveDdl_CannotPassQa_EvenIfTheAgentSaysPass()
    {
        var qaCalls = 0;
        _h.Agents.Override = (inv, _) => inv.AgentName == AgentCatalog.Qa && ++qaCalls == 1
            ? Json(SampleArtifacts.QaReport(inv.RunId, inv.Attempt, QaVerdict.Pass) with
            {
                MigrationChecks = [new MigrationCheck { File = "Database/004_Cleanup.sql", Destructive = true, Statements = ["TRUNCATE TABLE sales.SalesOrder"] }],
            })
            : Task.FromResult<AgentRunResult?>(null);

        var id = await _h.RunPastPlanApprovalAsync();
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Equal(2, DevCalls.Count);
        Assert.Contains("TRUNCATE TABLE sales.SalesOrder", DevCalls[1].Prompt, StringComparison.Ordinal);
        Assert.Contains(Rework(run).History.Append(Rework(run).Current), e => e.Trigger == ReworkTrigger.QaFailure);
    }

    [Fact]
    public async Task Reviewers_RunConcurrently_AgainstTheSameCommitAndScreenshots()
    {
        var active = 0;
        var maxActive = 0;
        _h.Agents.Override = async (inv, ct) =>
        {
            if (inv.Stage == WorkflowStage.ParallelReview)
            {
                var now = Interlocked.Increment(ref active);
                InterlockedMax(ref maxActive, now);
                await Task.Delay(150, ct);
                Interlocked.Decrement(ref active);
            }

            return null;
        };

        var id = await _h.RunPastPlanApprovalAsync();
        var run = await _h.GetRunAsync(id);
        var dev = FactoryJson.Deserialize<DevResultArtifact>(run.DevResultJson!);
        var reviewCalls = _h.Agents.Calls.Where(c => c.Stage == WorkflowStage.ParallelReview).ToList();

        Assert.Equal(3, maxActive);
        Assert.Equal(3, reviewCalls.Count);
        Assert.All(reviewCalls, c => Assert.Contains(dev.CommitSha, c.Prompt, StringComparison.Ordinal));
        Assert.All(reviewCalls, c => Assert.Contains("QA audit directory", c.Prompt, StringComparison.Ordinal));
        Assert.Contains(".png", reviewCalls.Single(c => c.AgentName == AgentCatalog.UiUxReviewer).Prompt, StringComparison.Ordinal);
        var combined = FactoryJson.Deserialize<ReviewReportArtifact>(run.ReviewJson!);
        Assert.Equal(dev.CommitSha, combined.CommitSha);
    }

    [Fact]
    public async Task OneCriticalFinding_SendsWorkBackOnce_WithCumulativeInstructions_ThenReachesPrApproval()
    {
        _h.Agents.Override = (inv, _) => inv.AgentName == AgentCatalog.SecurityReviewer && inv.ReviewCycle == 0
            ? Json(SampleArtifacts.ScenarioReview(inv.RunId, inv.Attempt, ReviewCategory.Security, withCritical: true))
            : Task.FromResult<AgentRunResult?>(null);

        var id = await _h.RunPastPlanApprovalAsync();
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Equal(1, run.ReviewCycles);
        Assert.Equal(1, run.DevAttempts);
        Assert.Equal(6, _h.Agents.Calls.Count(c => c.Stage == WorkflowStage.ParallelReview));
        var reworkCall = DevCalls[1];
        Assert.Equal(1, reworkCall.ReviewCycle);
        Assert.Contains("OWASP-A03", reworkCall.Prompt, StringComparison.Ordinal);
        Assert.Contains("FromSql", reworkCall.Prompt, StringComparison.Ordinal);
        Assert.Equal(ReworkTrigger.ReviewCritical, Rework(run).Current.Trigger);

        // The second review sees what was asked for last time.
        var secondSecurityReview = _h.Agents.Calls.Last(c => c.AgentName == AgentCatalog.SecurityReviewer);
        Assert.Contains("rework_instructions.json", secondSecurityReview.Prompt, StringComparison.Ordinal);
        Assert.Equal(2, secondSecurityReview.Attempt);
    }

    [Fact]
    public async Task WarningsAndSuggestions_DoNotTriggerRework()
    {
        _h.Agents.Override = (inv, _) => inv.Stage == WorkflowStage.ParallelReview
            ? Json(SampleArtifacts.ScenarioReview(inv.RunId, inv.Attempt,
                inv.AgentName switch
                {
                    AgentCatalog.SecurityReviewer => ReviewCategory.Security,
                    AgentCatalog.UiUxReviewer => ReviewCategory.UiUx,
                    _ => ReviewCategory.Codebase,
                }, withCritical: false))
            : Task.FromResult<AgentRunResult?>(null);

        var id = await _h.RunPastPlanApprovalAsync();
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Equal(0, run.ReviewCycles);
        Assert.Null(run.ReworkJson);
        var tally = ReviewAggregator.Tally(FactoryJson.Deserialize<ReviewReportArtifact>(run.ReviewJson!));
        Assert.Equal(new ReviewTally(0, 1, 2), tally);
    }

    [Fact]
    public async Task CriticalFindingsAfterTwoReworkCycles_FailTheRunForHumanEscalation()
    {
        _h.Agents.ReviewVerdict = ReviewVerdict.ChangesRequested; // every reviewer reports one Critical finding

        var id = await _h.RunPastPlanApprovalAsync();
        var run = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.Failed, run.Stage);
        Assert.Equal(WorkflowStage.ParallelReview, run.FailedAtStage);
        Assert.Equal(WorkflowLimits.MaxReviewCycles, run.ReviewCycles);
        Assert.Contains("3 Critical finding(s) remain after 2 review rework cycles", run.LastError, StringComparison.Ordinal);
        var rework = Rework(run);
        Assert.Single(rework.History);
        Assert.All(rework.History.Append(rework.Current), e => Assert.Equal(ReworkTrigger.ReviewCritical, e.Trigger));
        Assert.True(File.Exists(Path.Combine(_h.Paths.RunDirectory(id), "05_combined_review.json")));
    }

    [Fact]
    public async Task PrRejection_IsAddedToTheReworkHistory()
    {
        var id = await _h.RunPastPlanApprovalAsync();

        await _h.Engine.RejectAsync(id, "lead", "Rename the drop-down label to 'Sales region'.");
        var run = await _h.GetRunAsync(id);

        var rework = Rework(run);
        Assert.Equal(ReworkTrigger.PrRejected, rework.Current.Trigger);
        Assert.Equal(ReworkSource.Human, Assert.Single(rework.Current.Items).Source);
        Assert.Equal(1, rework.ReviewCycle);
    }

    [Fact]
    public async Task FinalPrApproval_MarksTheBacklogItemCompleted()
    {
        var id = await _h.RunPastPlanApprovalAsync();

        await _h.Engine.ApproveAsync(id, "lead", "Ship it");

        Assert.Equal(WorkflowStage.Completed, (await _h.GetRunAsync(id)).Stage);
        var markdown = await File.ReadAllTextAsync(Path.Combine(_h.Paths.BacklogDirectory, "FEAT-001.md"));
        Assert.Contains("status: completed", markdown, StringComparison.OrdinalIgnoreCase);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    /// <summary>Returns queued results first, then success.</summary>
    private sealed class ScriptedVerifier : IWorkspaceVerifier
    {
        private int _calls;

        public Queue<WorkspaceVerification> Results { get; } = new();

        public int Calls => _calls;

        public Task<WorkspaceVerification> VerifyAsync(Guid runId, WorkspaceTarget target, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(Results.TryDequeue(out var next) ? next : WorkspaceVerification.Skipped);
        }
    }
}
