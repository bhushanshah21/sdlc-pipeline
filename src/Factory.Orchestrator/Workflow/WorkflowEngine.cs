using System.Collections.Concurrent;
using System.Text;
using Factory.Contracts.Artifacts;
using Factory.Contracts.Intake;
using Factory.Contracts.Validation;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Factory.Orchestrator.Workflow;

public interface IWorkflowEngine
{
    /// <summary>Creates a run for a backlog item, marks the item in progress and queues it.</summary>
    Task<Guid> StartRunAsync(string itemId, string actor, CancellationToken cancellationToken = default);

    /// <summary>Executes agent stages until the run reaches an approval gate, completes or fails. Each stage is a checkpoint.</summary>
    Task ExecuteAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Approves the plan or the PR, depending on which gate the run is waiting at.</summary>
    Task ApproveAsync(Guid runId, string actor, string? comment = null, CancellationToken cancellationToken = default);

    /// <summary>Rejects the plan (back to Planning) or the PR (back to Developing) with feedback for the agent.</summary>
    Task RejectAsync(Guid runId, string actor, string feedback, CancellationToken cancellationToken = default);

    /// <summary>Restarts a run at <paramref name="stage"/> from its last saved artifacts.</summary>
    Task<WorkflowRun> ResumeFromStepAsync(Guid runId, WorkflowStage stage, string actor = "system", CancellationToken cancellationToken = default);

    /// <summary>Re-queues runs that were mid-stage when the process stopped. Returns how many were found.</summary>
    Task<int> RecoverInterruptedRunsAsync(CancellationToken cancellationToken = default);
}

public sealed partial class WorkflowEngine : IWorkflowEngine
{
    private readonly IDbContextFactory<FactoryDbContext> _dbFactory;
    private readonly IIntakeProvider _intake;
    private readonly IAgentRunner _agents;
    private readonly IArtifactSchemaValidator _validator;
    private readonly IArtifactStore _artifacts;
    private readonly IRunQueue _queue;
    private readonly IRunNotifier _notifier;
    private readonly FactoryPaths _paths;
    private readonly TimeProvider _time;
    private readonly ILogger<WorkflowEngine> _logger;
    private readonly ConcurrentDictionary<Guid, byte> _executing = new();

    public WorkflowEngine(
        IDbContextFactory<FactoryDbContext> dbFactory,
        IIntakeProvider intake,
        IAgentRunner agents,
        IArtifactSchemaValidator validator,
        IArtifactStore artifacts,
        IRunQueue queue,
        IRunNotifier notifier,
        FactoryPaths paths,
        TimeProvider? time = null,
        ILogger<WorkflowEngine>? logger = null)
    {
        _dbFactory = dbFactory;
        _intake = intake;
        _agents = agents;
        _validator = validator;
        _artifacts = artifacts;
        _queue = queue;
        _notifier = notifier;
        _paths = paths;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger<WorkflowEngine>.Instance;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    public async Task<Guid> StartRunAsync(string itemId, string actor, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        var item = await _intake.GetItemAsync(itemId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Backlog item '{itemId}' was not found by the {_intake.Name} intake provider.");

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var active = await db.Runs.AsNoTracking()
            .Where(r => r.ItemId == item.Id && r.Stage != WorkflowStage.Completed && r.Stage != WorkflowStage.Failed)
            .Select(r => (Guid?)r.Id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (active is not null)
        {
            throw new InvalidOperationException($"Item '{item.Id}' already has an active run ({active:D}).");
        }

        var now = UtcNow;
        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(),
            ItemId = item.Id,
            ItemTitle = Clip(item.Title, 256),
            ItemType = Clip(item.Type, 32),
            ItemPriority = Clip(item.Priority, 32),
            Source = _intake.Name,
            SourceReference = Clip(item.SourceReference, 512),
            Stage = WorkflowStage.Intake,
            CreatedUtc = now,
            UpdatedUtc = now,
            CreatedBy = Clip(actor, 128),
        };
        db.Runs.Add(run);
        db.StepLogs.Add(NewLog(run, 1, StepOutcome.Started, actor, $"Run started for {item.Id} from {item.SourceReference}."));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await _intake.MarkInProgressAsync(item.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KeyNotFoundException or FormatException)
        {
            LogIntakeUpdateFailed(_logger, item.Id, ex);
        }

        _notifier.Notify(run.Id);
        _queue.Enqueue(run.Id);
        return run.Id;
    }

    public async Task ExecuteAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        if (!_executing.TryAdd(runId, 0))
        {
            return; // Already executing in this process.
        }

        try
        {
            var keepGoing = true;
            while (keepGoing)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                var run = await db.Runs.FirstOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
                if (run is null || !run.Stage.IsAgentStage())
                {
                    if (run is { IsExecuting: true })
                    {
                        run.IsExecuting = false;
                        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    }

                    return;
                }

                // Checkpoint: the run is marked as executing before the agent starts, so a crash is detectable.
                run.IsExecuting = true;
                run.UpdatedUtc = UtcNow;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                _notifier.Notify(run.Id);

                var stage = run.Stage;
                var crashed = false;
                try
                {
                    await ExecuteStageAsync(db, run, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw; // Leave IsExecuting = true; RecoverInterruptedRunsAsync resumes it on next start.
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogStageCrashed(_logger, run.Id, stage, ex);
                    db.ChangeTracker.Clear();
                    var fresh = await db.Runs.FirstAsync(r => r.Id == runId, CancellationToken.None).ConfigureAwait(false);
                    await FailAsync(db, fresh, stage, $"Unexpected error in {stage}: {ex.Message}", ex.ToString(), CancellationToken.None).ConfigureAwait(false);
                    crashed = true;
                }

                _notifier.Notify(runId);
                keepGoing = !crashed && run.Stage.IsAgentStage();
            }
        }
        finally
        {
            _executing.TryRemove(runId, out _);
        }
    }

    public async Task ApproveAsync(Guid runId, string actor, string? comment = null, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var run = await LoadAsync(db, runId, cancellationToken).ConfigureAwait(false);
        var gate = run.Stage;
        var next = gate switch
        {
            WorkflowStage.AwaitingPlanApproval => WorkflowStateMachine.OnPlanDecision(approved: true),
            WorkflowStage.AwaitingPrApproval => WorkflowStateMachine.OnPrDecision(approved: true, run.ReviewCycles),
            _ => throw new InvalidWorkflowTransitionException($"Run is at {gate}; only runs awaiting approval can be approved."),
        };

        await AddLogAsync(db, run, StepOutcome.Approved, actor,
            string.IsNullOrWhiteSpace(comment) ? $"{gate.ToDisplayName()} approved." : $"{gate.ToDisplayName()} approved: {comment}",
            cancellationToken).ConfigureAwait(false);
        Transition(run, next);
        run.PendingFeedback = null;
        if (next == WorkflowStage.Developing)
        {
            run.DevAttempts = 0;
        }

        if (next == WorkflowStage.Completed)
        {
            run.CompletedUtc = UtcNow;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (next == WorkflowStage.Completed)
        {
            try
            {
                await _intake.MarkCompletedAsync(run.ItemId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KeyNotFoundException or FormatException)
            {
                LogIntakeUpdateFailed(_logger, run.ItemId, ex);
            }
        }

        AfterHumanAction(run);
    }

    public async Task RejectAsync(Guid runId, string actor, string feedback, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(feedback))
        {
            throw new ArgumentException("Feedback is required when rejecting, so the agent knows what to change.", nameof(feedback));
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var run = await LoadAsync(db, runId, cancellationToken).ConfigureAwait(false);
        var gate = run.Stage;
        await AddLogAsync(db, run, StepOutcome.Rejected, actor, Clip($"{gate.ToDisplayName()} rejected: {feedback}", 2000), cancellationToken)
            .ConfigureAwait(false);

        switch (gate)
        {
            case WorkflowStage.AwaitingPlanApproval:
                Transition(run, WorkflowStateMachine.OnPlanDecision(approved: false));
                run.PlanRevisions++;
                run.PendingFeedback = feedback;
                break;

            case WorkflowStage.AwaitingPrApproval:
                var next = WorkflowStateMachine.OnPrDecision(approved: false, run.ReviewCycles);
                if (next == WorkflowStage.Developing)
                {
                    run.ReviewCycles++;
                    run.DevAttempts = 0;
                    run.PendingFeedback = feedback;
                    Transition(run, next);
                }
                else
                {
                    MarkFailed(run, gate, $"PR rejected after {WorkflowLimits.MaxReviewCycles} review cycles: {feedback}", null);
                }

                break;

            default:
                throw new InvalidWorkflowTransitionException($"Run is at {gate}; only runs awaiting approval can be rejected.");
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        AfterHumanAction(run);
    }

    public async Task<WorkflowRun> ResumeFromStepAsync(Guid runId, WorkflowStage stage, string actor = "system", CancellationToken cancellationToken = default)
    {
        if (!WorkflowStateMachine.IsResumableStage(stage))
        {
            throw new InvalidWorkflowTransitionException($"A run cannot be resumed at {stage}.");
        }

        if (_executing.ContainsKey(runId))
        {
            throw new InvalidOperationException("The run is executing right now; wait for the current stage to finish.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var run = await LoadAsync(db, runId, cancellationToken).ConfigureAwait(false);
        if (run.Stage == WorkflowStage.Completed)
        {
            throw new InvalidWorkflowTransitionException("Completed runs cannot be resumed. Start a new run instead.");
        }

        var missing = WorkflowStateMachine.PrerequisitesFor(stage).Where(kind => ArtifactJson(run, kind) is null).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidWorkflowTransitionException(
                $"Cannot resume at {stage.ToDisplayName()}: missing {string.Join(", ", missing.Select(k => k.FileName()))}.");
        }

        var previous = run.Stage;
        run.Stage = stage;
        run.FailedAtStage = null;
        run.LastError = null;
        run.LastErrorStackTrace = null;
        run.IsExecuting = false;
        run.CompletedUtc = null;
        if (stage == WorkflowStage.Developing && run.DevAttempts >= WorkflowLimits.MaxDevAttempts)
        {
            run.DevAttempts = 0; // A human override grants a fresh set of attempts.
        }

        await AddLogAsync(db, run, StepOutcome.Resumed, actor, $"Resumed at {stage.ToDisplayName()} (was {previous.ToDisplayName()}).", cancellationToken)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        AfterHumanAction(run);
        return run;
    }

    public async Task<int> RecoverInterruptedRunsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var runs = await db.Runs
            .Where(r => r.IsExecuting
                || r.Stage == WorkflowStage.Intake
                || r.Stage == WorkflowStage.Planning
                || r.Stage == WorkflowStage.Developing
                || r.Stage == WorkflowStage.QaTesting
                || r.Stage == WorkflowStage.ParallelReview)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var count = 0;
        foreach (var run in runs.Where(r => !_executing.ContainsKey(r.Id)))
        {
            run.IsExecuting = false;
            await AddLogAsync(db, run, StepOutcome.Recovered, "system",
                $"Recovered after restart; resuming {run.Stage.ToDisplayName()} from the last checkpoint.", cancellationToken).ConfigureAwait(false);
            count++;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var run in runs.Where(r => r.Stage.IsAgentStage()))
        {
            _queue.Enqueue(run.Id);
        }

        return count;
    }

    private async Task ExecuteStageAsync(FactoryDbContext db, WorkflowRun run, CancellationToken ct)
    {
        switch (run.Stage)
        {
            case WorkflowStage.Intake:
                await RunIntakeAsync(db, run, ct).ConfigureAwait(false);
                break;
            case WorkflowStage.Planning:
                await RunPlanningAsync(db, run, ct).ConfigureAwait(false);
                break;
            case WorkflowStage.Developing:
                await RunDevelopmentAsync(db, run, ct).ConfigureAwait(false);
                break;
            case WorkflowStage.QaTesting:
                await RunQaAsync(db, run, ct).ConfigureAwait(false);
                break;
            case WorkflowStage.ParallelReview:
                await RunReviewAsync(db, run, ct).ConfigureAwait(false);
                break;
            default:
                throw new InvalidWorkflowTransitionException($"{run.Stage} is not an agent stage.");
        }
    }

    private async Task RunIntakeAsync(FactoryDbContext db, WorkflowRun run, CancellationToken ct)
    {
        var item = await _intake.GetItemAsync(run.ItemId, ct).ConfigureAwait(false);
        if (item is null)
        {
            await FailAsync(db, run, WorkflowStage.Intake, $"Backlog item '{run.ItemId}' no longer exists at the source.", null, ct).ConfigureAwait(false);
            return;
        }

        var json = await RunAgentAsync(db, run, AgentCatalog.Intake, ArtifactKind.Intake, PromptBuilder.Intake(run, item, _paths), 1, ct)
            .ConfigureAwait(false);
        if (json is null)
        {
            return;
        }

        var intake = FactoryJson.Deserialize<IntakeArtifact>(json) with { RunId = run.Id.ToString("D"), ItemId = run.ItemId };
        run.IntakeJson = FactoryJson.Serialize(intake);
        run.ItemTitle = Clip(intake.Title, 256);
        run.ItemType = intake.ItemType.ToString();
        run.ItemPriority = intake.Priority.ToString();
        await CompleteStageAsync(db, run, ArtifactKind.Intake, run.IntakeJson, WorkflowStateMachine.AfterIntake(), ct).ConfigureAwait(false);
    }

    private async Task RunPlanningAsync(FactoryDbContext db, WorkflowRun run, CancellationToken ct)
    {
        var json = await RunAgentAsync(db, run, AgentCatalog.Planner, ArtifactKind.Plan, PromptBuilder.Planning(run, _paths), run.PlanRevisions + 1, ct)
            .ConfigureAwait(false);
        if (json is null)
        {
            return;
        }

        var plan = FactoryJson.Deserialize<PlanArtifact>(json) with { RunId = run.Id.ToString("D"), ItemId = run.ItemId };
        run.PlanJson = FactoryJson.Serialize(plan);
        run.PendingFeedback = null;
        await CompleteStageAsync(db, run, ArtifactKind.Plan, run.PlanJson, WorkflowStateMachine.AfterPlanning(), ct).ConfigureAwait(false);
    }

    private async Task RunDevelopmentAsync(FactoryDbContext db, WorkflowRun run, CancellationToken ct)
    {
        if (run.DevAttempts >= WorkflowLimits.MaxDevAttempts)
        {
            await FailAsync(db, run, WorkflowStage.Developing, $"Maximum of {WorkflowLimits.MaxDevAttempts} development attempts reached.", null, ct)
                .ConfigureAwait(false);
            return;
        }

        run.DevAttempts++;
        var json = await RunAgentAsync(db, run, AgentCatalog.Developer, ArtifactKind.DevResult, PromptBuilder.Development(run), run.DevAttempts, ct)
            .ConfigureAwait(false);
        if (json is null)
        {
            return;
        }

        var dev = FactoryJson.Deserialize<DevResultArtifact>(json) with { RunId = run.Id.ToString("D"), Attempt = run.DevAttempts };
        run.DevResultJson = FactoryJson.Serialize(dev);
        var next = WorkflowStateMachine.AfterDevelopment(dev.Status, run.DevAttempts);
        if (next == WorkflowStage.Failed)
        {
            await _artifacts.WriteAsync(run.Id, ArtifactKind.DevResult, run.DevResultJson, ct).ConfigureAwait(false);
            await FailAsync(db, run, WorkflowStage.Developing,
                $"Developer reported failure on attempt {run.DevAttempts} of {WorkflowLimits.MaxDevAttempts}: {dev.Summary}", null, ct).ConfigureAwait(false);
            return;
        }

        run.PendingFeedback = next == WorkflowStage.Developing
            ? $"Your previous attempt ({run.DevAttempts}) reported {dev.Status}: {dev.Summary}"
            : null;
        await CompleteStageAsync(db, run, ArtifactKind.DevResult, run.DevResultJson, next, ct).ConfigureAwait(false);
    }

    private async Task RunQaAsync(FactoryDbContext db, WorkflowRun run, CancellationToken ct)
    {
        var json = await RunAgentAsync(db, run, AgentCatalog.Qa, ArtifactKind.QaReport, PromptBuilder.Qa(run), run.DevAttempts, ct)
            .ConfigureAwait(false);
        if (json is null)
        {
            return;
        }

        var qa = FactoryJson.Deserialize<QaReportArtifact>(json) with { RunId = run.Id.ToString("D"), Attempt = Math.Max(1, run.DevAttempts) };
        run.QaReportJson = FactoryJson.Serialize(qa);
        var next = WorkflowStateMachine.AfterQa(qa.Verdict, run.DevAttempts);
        if (next == WorkflowStage.Failed)
        {
            await _artifacts.WriteAsync(run.Id, ArtifactKind.QaReport, run.QaReportJson, ct).ConfigureAwait(false);
            await FailAsync(db, run, WorkflowStage.QaTesting,
                $"QA failed on attempt {run.DevAttempts} of {WorkflowLimits.MaxDevAttempts}. {qa.ReworkInstructions}".Trim(), null, ct).ConfigureAwait(false);
            return;
        }

        run.PendingFeedback = next == WorkflowStage.Developing ? DescribeQaFailure(qa) : null;
        await CompleteStageAsync(db, run, ArtifactKind.QaReport, run.QaReportJson, next, ct).ConfigureAwait(false);
    }

    private async Task RunReviewAsync(FactoryDbContext db, WorkflowRun run, CancellationToken ct)
    {
        var cycle = run.ReviewCycles + 1;

        // Reviewers are independent, so they run in parallel; the DbContext is only touched afterwards.
        var calls = AgentCatalog.Reviewers.Select(async reviewer =>
        {
            var prompt = PromptBuilder.Review(run, reviewer.Category);
            var started = UtcNow;
            var invocation = new AgentInvocation(run.Id, run.ItemId, WorkflowStage.ParallelReview, reviewer.Agent, ArtifactKind.Review, prompt, cycle);
            var result = await _agents.RunAsync(invocation, ct).ConfigureAwait(false);
            return (reviewer.Agent, reviewer.Category, Prompt: prompt, Started: started, Result: result);
        }).ToList();
        var results = await Task.WhenAll(calls).ConfigureAwait(false);

        var categories = new List<ReviewCategoryReport>();
        string? failure = null;
        foreach (var (agent, category, prompt, started, result) in results)
        {
            await LogAgentResultAsync(db, run, agent, cycle, prompt, started, result, ct).ConfigureAwait(false);
            if (!result.Succeeded || result.OutputJson is null)
            {
                failure ??= $"{agent}: {result.Error}";
                continue;
            }

            var report = FactoryJson.Deserialize<ReviewReportArtifact>(result.OutputJson);
            var entry = report.Categories.FirstOrDefault(c => c.Category == category) ?? report.Categories[0];
            categories.Add(entry with { Category = category });
        }

        if (failure is not null)
        {
            await FailAsync(db, run, WorkflowStage.ParallelReview, $"Parallel review failed. {failure}", null, ct).ConfigureAwait(false);
            return;
        }

        var verdict = categories.All(c => c.Verdict == ReviewVerdict.Approved) ? ReviewVerdict.Approved : ReviewVerdict.ChangesRequested;
        var merged = new ReviewReportArtifact
        {
            RunId = run.Id.ToString("D"),
            Cycle = cycle,
            OverallVerdict = verdict,
            Categories = categories.OrderBy(c => c.Category).ToList(),
        };
        run.ReviewJson = FactoryJson.Serialize(merged);

        var check = _validator.Validate(ArtifactKind.Review, run.ReviewJson);
        if (!check.IsValid)
        {
            await FailAsync(db, run, WorkflowStage.ParallelReview, "Merged review does not match the schema: " + check, null, ct).ConfigureAwait(false);
            return;
        }

        var next = WorkflowStateMachine.AfterReview(verdict, run.ReviewCycles);
        if (next == WorkflowStage.Failed)
        {
            await _artifacts.WriteAsync(run.Id, ArtifactKind.Review, run.ReviewJson, ct).ConfigureAwait(false);
            await FailAsync(db, run, WorkflowStage.ParallelReview,
                $"Review still requests changes after {WorkflowLimits.MaxReviewCycles} rework cycles.", null, ct).ConfigureAwait(false);
            return;
        }

        if (next == WorkflowStage.Developing)
        {
            run.ReviewCycles++;
            run.DevAttempts = 0;
            run.PendingFeedback = DescribeReview(merged);
        }
        else
        {
            run.PendingFeedback = null;
        }

        await CompleteStageAsync(db, run, ArtifactKind.Review, run.ReviewJson, next, ct).ConfigureAwait(false);
    }

    /// <summary>Runs one agent, logs the call and returns the validated JSON, or fails the run and returns null.</summary>
    private async Task<string?> RunAgentAsync(FactoryDbContext db, WorkflowRun run, string agent, ArtifactKind kind, string prompt, int attempt, CancellationToken ct)
    {
        var started = UtcNow;
        var result = await _agents.RunAsync(new AgentInvocation(run.Id, run.ItemId, run.Stage, agent, kind, prompt, attempt), ct).ConfigureAwait(false);
        await LogAgentResultAsync(db, run, agent, attempt, prompt, started, result, ct).ConfigureAwait(false);
        if (result.Succeeded && result.OutputJson is not null)
        {
            return result.OutputJson;
        }

        var detail = result.ValidationErrors.Count > 0 ? $" {string.Join("; ", result.ValidationErrors.Take(5))}" : "";
        await FailAsync(db, run, run.Stage, $"{result.Error}{detail}", null, ct).ConfigureAwait(false);
        return null;
    }

    private async Task LogAgentResultAsync(FactoryDbContext db, WorkflowRun run, string agent, int attempt, string prompt, DateTime started, AgentRunResult result, CancellationToken ct)
    {
        var log = NewLog(run, await NextSequenceAsync(db, run, ct).ConfigureAwait(false),
            result.Succeeded ? StepOutcome.Succeeded : StepOutcome.Failed, "agent",
            result.Succeeded ? $"{agent} returned a valid {Describe(result)}" : result.Error);
        log.AgentName = agent;
        log.Attempt = attempt;
        log.InputText = prompt;
        log.OutputJson = result.OutputJson;
        log.RawOutput = result.Succeeded ? null : result.RawOutput;
        log.ValidationErrors = result.ValidationErrors.Count > 0 ? string.Join(Environment.NewLine, result.ValidationErrors) : null;
        log.ErrorMessage = result.Succeeded ? null : result.Error;
        log.ExitCode = result.ExitCode;
        log.DurationMs = (long)result.Duration.TotalMilliseconds;
        log.InputTokens = result.Usage.InputTokens;
        log.OutputTokens = result.Usage.OutputTokens;
        log.CacheReadTokens = result.Usage.CacheReadTokens;
        log.CacheCreationTokens = result.Usage.CacheCreationTokens;
        log.CostUsd = result.Usage.CostUsd;
        log.AgentSessionId = result.SessionId;
        log.StartedUtc = started;
        log.CompletedUtc = UtcNow;
        db.StepLogs.Add(log);

        run.TotalInputTokens += result.Usage.InputTokens;
        run.TotalOutputTokens += result.Usage.OutputTokens;
        run.TotalCostUsd += result.Usage.CostUsd ?? 0;
    }

    private async Task CompleteStageAsync(FactoryDbContext db, WorkflowRun run, ArtifactKind kind, string json, WorkflowStage next, CancellationToken ct)
    {
        await _artifacts.WriteAsync(run.Id, kind, json, ct).ConfigureAwait(false);
        Transition(run, next);
        run.IsExecuting = false;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task FailAsync(FactoryDbContext db, WorkflowRun run, WorkflowStage stage, string error, string? stackTrace, CancellationToken ct)
    {
        MarkFailed(run, stage, error, stackTrace);
        var log = NewLog(run, await NextSequenceAsync(db, run, ct).ConfigureAwait(false), StepOutcome.Failed, "system", Clip(error, 2000));
        log.Stage = stage;
        log.ErrorMessage = error;
        log.StackTrace = stackTrace;
        db.StepLogs.Add(log);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private void MarkFailed(WorkflowRun run, WorkflowStage stage, string error, string? stackTrace)
    {
        run.Stage = WorkflowStage.Failed;
        run.FailedAtStage = stage;
        run.LastError = error;
        run.LastErrorStackTrace = stackTrace;
        run.IsExecuting = false;
        run.UpdatedUtc = UtcNow;
    }

    private void Transition(WorkflowRun run, WorkflowStage next)
    {
        WorkflowStateMachine.EnsureTransition(run.Stage, next);
        run.Stage = next;
        run.UpdatedUtc = UtcNow;
    }

    private void AfterHumanAction(WorkflowRun run)
    {
        _notifier.Notify(run.Id);
        if (run.Stage.IsAgentStage())
        {
            _queue.Enqueue(run.Id);
        }
    }

    private async Task AddLogAsync(FactoryDbContext db, WorkflowRun run, StepOutcome outcome, string actor, string message, CancellationToken ct)
    {
        db.StepLogs.Add(NewLog(run, await NextSequenceAsync(db, run, ct).ConfigureAwait(false), outcome, actor, message));
        run.UpdatedUtc = UtcNow;
    }

    private static async Task<int> NextSequenceAsync(FactoryDbContext db, WorkflowRun run, CancellationToken ct)
    {
        var saved = await db.StepLogs.Where(s => s.RunId == run.Id).MaxAsync(s => (int?)s.Sequence, ct).ConfigureAwait(false) ?? 0;
        var pending = db.ChangeTracker.Entries<WorkflowStepLog>()
            .Where(e => e.State == EntityState.Added && e.Entity.RunId == run.Id)
            .Select(e => e.Entity.Sequence)
            .DefaultIfEmpty(0)
            .Max();
        return Math.Max(saved, pending) + 1;
    }

    private WorkflowStepLog NewLog(WorkflowRun run, int sequence, StepOutcome outcome, string actor, string? message)
    {
        var now = UtcNow;
        return new WorkflowStepLog
        {
            RunId = run.Id,
            Sequence = sequence,
            Stage = run.Stage,
            Outcome = outcome,
            Actor = Clip(actor, 128),
            Message = message is null ? null : Clip(message, 2000),
            StartedUtc = now,
            CompletedUtc = now,
        };
    }

    private static async Task<WorkflowRun> LoadAsync(FactoryDbContext db, Guid runId, CancellationToken ct) =>
        await db.Runs.FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false)
        ?? throw new KeyNotFoundException($"Run {runId:D} was not found.");

    internal static string? ArtifactJson(WorkflowRun run, ArtifactKind kind) => kind switch
    {
        ArtifactKind.Intake => run.IntakeJson,
        ArtifactKind.Plan => run.PlanJson,
        ArtifactKind.DevResult => run.DevResultJson,
        ArtifactKind.QaReport => run.QaReportJson,
        ArtifactKind.Review => run.ReviewJson,
        _ => null,
    };

    private static string DescribeQaFailure(QaReportArtifact qa)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"QA failed: {qa.TestsFailed} of {qa.TestsRun} tests failed.");
        foreach (var failure in qa.Failures)
        {
            sb.AppendLine($"- [{failure.Severity}] {failure.Test}: {failure.Message}");
        }

        if (!string.IsNullOrWhiteSpace(qa.ReworkInstructions))
        {
            sb.AppendLine(qa.ReworkInstructions);
        }

        return sb.ToString().Trim();
    }

    private static string DescribeReview(ReviewReportArtifact review)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Review cycle {review.Cycle} requested changes:");
        foreach (var category in review.Categories.Where(c => c.Verdict == ReviewVerdict.ChangesRequested))
        {
            foreach (var finding in category.Findings)
            {
                var where = finding.File is null ? "" : $" ({finding.File}{(finding.Line is null ? "" : $":{finding.Line}")})";
                sb.AppendLine($"- [{category.Category}/{finding.Severity}] {finding.Title}{where}: {finding.Description} {finding.Recommendation}".TrimEnd());
            }
        }

        return sb.ToString().Trim();
    }

    private static string Describe(AgentRunResult result) =>
        $"artifact in {result.Duration.TotalSeconds:0.0}s ({result.Usage.InputTokens} in / {result.Usage.OutputTokens} out tokens).";

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not update backlog item {ItemId} at its source")]
    private static partial void LogIntakeUpdateFailed(ILogger logger, string itemId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {RunId} crashed during {Stage}")]
    private static partial void LogStageCrashed(ILogger logger, Guid runId, WorkflowStage stage, Exception exception);
}
