using System.Collections.Concurrent;
using System.Text;
using Factory.Contracts.Artifacts;
using Factory.Contracts.Intake;
using Factory.Contracts.Validation;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Design;
using Factory.Orchestrator.Memory;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Projects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Workflow;

public interface IWorkflowEngine
{
    /// <summary>Creates a run for a backlog item of the default project (the factory root in tests), marks it in progress and queues it.</summary>
    Task<Guid> StartRunAsync(string itemId, string actor, CancellationToken cancellationToken = default);

    /// <summary>Creates a run for a backlog item of a registered project, records the agent versions, marks the item in progress and queues it.</summary>
    Task<Guid> StartRunAsync(Guid? projectId, string itemId, string actor, CancellationToken cancellationToken = default);

    /// <summary>Pushes the run's feature branch and opens or updates its pull request in the project's repository (also retried from the dashboard).</summary>
    Task<PullRequestResult> PublishPullRequestAsync(Guid runId, string actor, CancellationToken cancellationToken = default);

    /// <summary>Executes agent stages until the run reaches an approval gate, completes or fails. Each stage is a checkpoint.</summary>
    Task ExecuteAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Approves the plan or the PR, depending on which gate the run is waiting at.</summary>
    Task ApproveAsync(Guid runId, string actor, string? comment = null, CancellationToken cancellationToken = default);

    /// <summary>Rejects the plan (back to Planning) or the PR (back to Developing) with feedback for the agent.</summary>
    Task RejectAsync(Guid runId, string actor, string feedback, CancellationToken cancellationToken = default);

    /// <summary>Restarts a run at <paramref name="stage"/> from its last saved artifacts.</summary>
    Task<WorkflowRun> ResumeFromStepAsync(Guid runId, WorkflowStage stage, string actor = "system", CancellationToken cancellationToken = default);

    /// <summary>
    /// Called on start-up for runs that were in an agent stage (running or queued) when the process stopped. By default they are
    /// paused and wait for Resume; with <see cref="FactoryOptions.AutoResumeInterruptedRuns"/> they are queued again from their
    /// last checkpoint. Runs a person stopped stay paused. Returns how many runs were paused or queued.
    /// </summary>
    Task<int> RecoverInterruptedRunsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops a run in an agent stage: the running agent and its child processes are ended, the attempt is not counted as a failure,
    /// and the run stays in its stage, paused, until someone resumes it. A run that is only queued is paused before it starts.
    /// </summary>
    Task<StopRunResult> StopAsync(Guid runId, string actor, string? reason = null, CancellationToken cancellationToken = default);

    /// <summary>The kill switch: stops every run that is in an agent stage and not paused yet. Returns how many were stopped.</summary>
    Task<int> StopAllAsync(string actor, string? reason = null, CancellationToken cancellationToken = default);

    /// <summary>Resumes a paused run in the stage it was stopped in, from its last checkpoint.</summary>
    Task ResumeAsync(Guid runId, string actor, CancellationToken cancellationToken = default);

    /// <summary>Resumes every paused run. Returns how many were queued.</summary>
    Task<int> ResumeAllPausedAsync(string actor, CancellationToken cancellationToken = default);

    /// <summary>True while this process is executing a stage of the run (including while a stop is ending its agent).</summary>
    bool IsRunning(Guid runId);
}

/// <summary>What <see cref="IWorkflowEngine.StopAsync"/> did.</summary>
public enum StopRunResult
{
    /// <summary>The run was queued or between stages; it is paused now.</summary>
    Paused,

    /// <summary>An agent was running; it is being ended and the run is paused as soon as it has stopped (usually within seconds).</summary>
    Stopping,

    /// <summary>The run was already paused; nothing changed.</summary>
    AlreadyPaused,
}

public sealed partial class WorkflowEngine : IWorkflowEngine
{
    private readonly IDbContextFactory<FactoryDbContext> _dbFactory;
    private readonly IAgentRunner _agents;
    private readonly IArtifactSchemaValidator _validator;
    private readonly IArtifactStore _artifacts;
    private readonly IRunQueue _queue;
    private readonly IRunNotifier _notifier;
    private readonly TimeProvider _time;
    private readonly ILogger<WorkflowEngine> _logger;
    private readonly IWorkspaceVerifier _verifier;
    private readonly FactoryOptions _options;
    private readonly IMemoryRecall _recall;
    private readonly IMemoryCurationQueue? _curations;
    private readonly IProjectContextProvider _projects;
    private readonly IPullRequestPublisher? _pullRequests;
    private readonly IMockupCapture _mockups;
    private readonly ConcurrentDictionary<Guid, RunControl> _executing = new();

    // Serialises "start executing a run" with "stop a run", so a stop is never lost between the two and the run row
    // is only written by one of them (the row has a concurrency token).
    private readonly SemaphoreSlim _control = new(1, 1);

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
        ILogger<WorkflowEngine>? logger = null,
        IWorkspaceVerifier? verifier = null,
        IOptions<FactoryOptions>? options = null,
        IMemoryRecall? memoryRecall = null,
        IMemoryCurationQueue? curationQueue = null,
        IProjectContextProvider? projects = null,
        IPullRequestPublisher? pullRequests = null,
        IMockupCapture? mockupCapture = null)
    {
        _dbFactory = dbFactory;
        _agents = agents;
        _validator = validator;
        _artifacts = artifacts;
        _queue = queue;
        _notifier = notifier;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger<WorkflowEngine>.Instance;
        _verifier = verifier ?? new NoopWorkspaceVerifier();
        _options = options?.Value ?? new FactoryOptions();
        _recall = memoryRecall ?? new NullMemoryRecall();
        _curations = curationQueue;
        _projects = projects ?? new FixedProjectContextProvider(paths, intake);
        _pullRequests = pullRequests;
        _mockups = mockupCapture ?? new NoopMockupCapture("Screenshots are not configured.");
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    public Task<Guid> StartRunAsync(string itemId, string actor, CancellationToken cancellationToken = default) =>
        StartRunAsync(null, itemId, actor, cancellationToken);

    public async Task<Guid> StartRunAsync(Guid? projectId, string itemId, string actor, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        if (projectId is null && !_projects.AllowsRunsWithoutProject)
        {
            throw new InvalidOperationException("Choose a project: every run belongs to a registered project repository.");
        }

        var ctx = await _projects.ForProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (ctx.Project is { IsArchived: true })
        {
            throw new InvalidOperationException($"Project '{ctx.Project.Name}' is archived.");
        }

        if (ctx.Project is not null && !File.Exists(ProjectPaths.ManifestPath(ctx.Paths.RepositoryRoot)))
        {
            throw new InvalidOperationException(
                $"The factory's agents are not installed in '{ctx.Project.Name}' yet ({ProjectPaths.ManifestRelativePath} is missing). Install them on the project's page first.");
        }

        var item = await ctx.Intake.GetItemAsync(itemId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Backlog item '{itemId}' was not found by the {ctx.Intake.Name} intake provider of {ctx.DisplayName}.");

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var active = await db.Runs.AsNoTracking()
            .Where(r => r.ProjectId == ctx.ProjectId && r.ItemId == item.Id && r.Stage != WorkflowStage.Completed && r.Stage != WorkflowStage.Failed)
            .Select(r => (Guid?)r.Id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (active is not null)
        {
            throw new InvalidOperationException($"Item '{item.Id}' already has an active run ({active:D}).");
        }

        var now = UtcNow;
        var versions = await SnapshotVersionsAsync(ctx, cancellationToken).ConfigureAwait(false);
        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(),
            ProjectId = ctx.ProjectId,
            FactoryVersion = versions.FactoryVersion,
            AgentVersionsJson = FactoryJson.Serialize(versions),
            ItemId = item.Id,
            ItemTitle = Clip(item.Title, 256),
            ItemType = Clip(item.Type, 32),
            ItemPriority = Clip(item.Priority, 32),
            Source = ctx.Intake.Name,
            SourceReference = Clip(item.SourceReference, 512),
            Stage = WorkflowStage.Intake,
            CreatedUtc = now,
            UpdatedUtc = now,
            CreatedBy = Clip(actor, 128),
        };
        db.Runs.Add(run);
        db.StepLogs.Add(NewLog(run, 1, StepOutcome.Started, actor,
            $"Run started for {item.Id} from {item.SourceReference} in {ctx.DisplayName}. {DescribeVersions(versions)}"));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await _artifacts.WriteFileAsync(run.Id, RunVersionsFileName, FactoryJson.Serialize(versions), cancellationToken).ConfigureAwait(false);

        try
        {
            await ctx.Intake.MarkInProgressAsync(item.Id, cancellationToken).ConfigureAwait(false);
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
        using var control = new RunControl(cancellationToken);
        await _control.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_executing.TryAdd(runId, control))
            {
                return; // Already executing in this process.
            }
        }
        finally
        {
            _control.Release();
        }

        var paused = false;
        try
        {
            paused = await ExecuteStagesAsync(runId, control, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await _control.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                _executing.TryRemove(runId, out _);

                // A stop that arrived after the last stage finished, but before the run left the table above.
                if (!paused && control.StopRequest is { } late && !cancellationToken.IsCancellationRequested)
                {
                    await PauseAsync(runId, late, stoppedAgent: false, CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                _control.Release();
            }
        }
    }

    /// <summary>Runs agent stages until a gate, the end, a failure or a stop. Returns true when the run was paused by a stop.</summary>
    private async Task<bool> ExecuteStagesAsync(Guid runId, RunControl control, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var run = await db.Runs.FirstOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
            if (run is null || !run.Stage.IsAgentStage() || run.IsPaused)
            {
                if (run is { IsExecuting: true })
                {
                    run.IsExecuting = false;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                return false;
            }

            if (control.StopRequest is { } early)
            {
                db.ChangeTracker.Clear();
                return await PauseAsync(runId, early, stoppedAgent: false, CancellationToken.None).ConfigureAwait(false);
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
                await ExecuteStageAsync(db, run, control.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // Shutting down: leave IsExecuting = true; RecoverInterruptedRunsAsync finds it on next start.
            }
            catch (OperationCanceledException) when (control.StopRequest is not null)
            {
                // Stopped by a person: the agent's process tree is gone. Nothing from the stopped attempt is saved
                // (the tracked changes, such as the attempt counter, are dropped), so the attempt does not count.
                db.ChangeTracker.Clear();
                return await PauseAsync(runId, control.StopRequest, stoppedAgent: true, CancellationToken.None).ConfigureAwait(false);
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
            if (crashed || !run.Stage.IsAgentStage())
            {
                return false;
            }
        }
    }

    public bool IsRunning(Guid runId) => _executing.ContainsKey(runId);

    public async Task<StopRunResult> StopAsync(Guid runId, string actor, string? reason = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        var request = new StopRequest(Clip(actor, 128), string.IsNullOrWhiteSpace(reason) ? null : Clip(reason.Trim(), 400));
        await _control.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_executing.TryGetValue(runId, out var control))
            {
                // The executing loop ends the agent (ProcessRunner kills its whole process tree) and saves the pause itself.
                control.Stop(request);
                LogStopRequested(_logger, runId, request.Actor);
                return StopRunResult.Stopping;
            }

            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var run = await LoadAsync(db, runId, cancellationToken).ConfigureAwait(false);
            if (run.IsPaused)
            {
                return StopRunResult.AlreadyPaused;
            }

            if (!run.Stage.IsAgentStage())
            {
                throw new InvalidWorkflowTransitionException(
                    $"Run is at {run.Stage.ToDisplayName()}; only runs in an agent stage can be stopped. Approve or reject it instead.");
            }
        }
        finally
        {
            _control.Release();
        }

        // Not executing here: pause it so the worker skips it when it comes off the queue.
        await _control.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_executing.TryGetValue(runId, out var started))
            {
                started.Stop(request);
                return StopRunResult.Stopping;
            }

            await PauseAsync(runId, request, stoppedAgent: false, cancellationToken).ConfigureAwait(false);
            return StopRunResult.Paused;
        }
        finally
        {
            _control.Release();
        }
    }

    public async Task<int> StopAllAsync(string actor, string? reason = null, CancellationToken cancellationToken = default)
    {
        List<Guid> ids;
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            ids = await db.Runs.AsNoTracking()
                .Where(r => !r.IsPaused && (r.Stage == WorkflowStage.Intake
                    || r.Stage == WorkflowStage.Planning
                    || r.Stage == WorkflowStage.Designing
                    || r.Stage == WorkflowStage.Developing
                    || r.Stage == WorkflowStage.QaTesting
                    || r.Stage == WorkflowStage.ParallelReview))
                .Select(r => r.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        ids = ids.Union(_executing.Keys).ToList();
        var stopped = 0;
        foreach (var id in ids)
        {
            try
            {
                if (await StopAsync(id, actor, reason ?? "Stopped with Stop all.", cancellationToken).ConfigureAwait(false) != StopRunResult.AlreadyPaused)
                {
                    stopped++;
                }
            }
            catch (InvalidWorkflowTransitionException)
            {
                // Moved to a gate or finished in the meantime: nothing to stop.
            }
        }

        return stopped;
    }

    public async Task ResumeAsync(Guid runId, string actor, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (_executing.ContainsKey(runId))
        {
            throw new InvalidOperationException("The run is still stopping; its agent is being ended. Try again in a moment.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var run = await LoadAsync(db, runId, cancellationToken).ConfigureAwait(false);
        if (!run.IsPaused)
        {
            throw new InvalidWorkflowTransitionException("The run is not paused.");
        }

        ClearPause(run);
        run.IsExecuting = false;
        await AddLogAsync(db, run, StepOutcome.Resumed, actor, $"Resumed {run.Stage.ToDisplayName()} from the last checkpoint.", cancellationToken)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        AfterHumanAction(run);
    }

    public async Task<int> ResumeAllPausedAsync(string actor, CancellationToken cancellationToken = default)
    {
        List<Guid> ids;
        await using (var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            ids = await db.Runs.AsNoTracking().Where(r => r.IsPaused).OrderBy(r => r.PausedUtc).Select(r => r.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        var resumed = 0;
        foreach (var id in ids.Where(id => !_executing.ContainsKey(id)))
        {
            try
            {
                await ResumeAsync(id, actor, cancellationToken).ConfigureAwait(false);
                resumed++;
            }
            catch (InvalidWorkflowTransitionException)
            {
                // Resumed by someone else in the meantime.
            }
        }

        return resumed;
    }

    /// <summary>Saves the pause with a fresh context. Returns true when the run was paused (false when it had already left its agent stage).</summary>
    private async Task<bool> PauseAsync(Guid runId, StopRequest request, bool stoppedAgent, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var run = await db.Runs.FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
        if (run is null || !run.Stage.IsAgentStage())
        {
            if (run is { IsExecuting: true })
            {
                run.IsExecuting = false;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                _notifier.Notify(runId);
            }

            return false;
        }

        var what = stoppedAgent
            ? $"Stopped by {request.Actor} during {run.Stage.ToDisplayName()}: the agent and its child processes were ended and the attempt is not counted."
            : $"Paused by {request.Actor} before {run.Stage.ToDisplayName()} started.";
        MarkPaused(run, request.Actor, request.Reason ?? (stoppedAgent ? "Stopped from the dashboard." : "Paused before the stage started."));
        await AddLogAsync(db, run, StepOutcome.Paused, request.Actor,
            Clip(request.Reason is null ? $"{what} Press Resume to continue." : $"{what} Reason: {request.Reason}", 2000), ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        LogPaused(_logger, runId, run.Stage, request.Actor);
        _notifier.Notify(runId);
        return true;
    }

    private void MarkPaused(WorkflowRun run, string actor, string reason)
    {
        run.IsPaused = true;
        run.IsExecuting = false;
        run.PausedUtc = UtcNow;
        run.PausedBy = Clip(actor, 128);
        run.PauseReason = Clip(reason, 512);
        run.UpdatedUtc = UtcNow;
    }

    private static void ClearPause(WorkflowRun run)
    {
        run.IsPaused = false;
        run.PausedUtc = null;
        run.PausedBy = null;
        run.PauseReason = null;
    }

    public async Task ApproveAsync(Guid runId, string actor, string? comment = null, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var run = await LoadAsync(db, runId, cancellationToken).ConfigureAwait(false);
        var gate = run.Stage;
        var design = gate == WorkflowStage.AwaitingPlanApproval ? await DecideDesignAsync(run, cancellationToken).ConfigureAwait(false) : null;
        var next = gate switch
        {
            WorkflowStage.AwaitingPlanApproval => WorkflowStateMachine.OnPlanDecision(approved: true, design!.Required),
            WorkflowStage.AwaitingDesignApproval => WorkflowStateMachine.OnDesignDecision(approved: true),
            WorkflowStage.AwaitingPrApproval => WorkflowStateMachine.OnPrDecision(approved: true, run.ReviewCycles),
            _ => throw new InvalidWorkflowTransitionException($"Run is at {gate}; only runs awaiting approval can be approved."),
        };

        await AddLogAsync(db, run, StepOutcome.Approved, actor,
            Clip(string.IsNullOrWhiteSpace(comment) ? $"{gate.ToDisplayName()} approved." : $"{gate.ToDisplayName()} approved: {comment}", 2000),
            cancellationToken).ConfigureAwait(false);
        if (design is not null)
        {
            await AddLogAsync(db, run, StepOutcome.Succeeded, "system",
                Clip(design.Required ? $"Design first: {design.Reason}" : $"No design stage: {design.Reason}", 2000), cancellationToken).ConfigureAwait(false);
        }

        Transition(run, next);
        run.PendingFeedback = null;
        if (next == WorkflowStage.Developing)
        {
            run.DevAttempts = 0;
        }

        if (next == WorkflowStage.Designing)
        {
            run.DesignAttempts = 0;
        }

        var curationId = default(Guid?);
        if (next == WorkflowStage.Completed)
        {
            run.CompletedUtc = UtcNow;

            // Post-approval indexing: queued in the same save as the approval, so it survives a restart.
            curationId = await QueueCurationAsync(db, run, CurationOutcome.Approved, actor, comment, cancellationToken).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        EnqueueCuration(curationId);

        if (next == WorkflowStage.Completed)
        {
            try
            {
                var ctx = await _projects.ForProjectAsync(run.ProjectId, cancellationToken).ConfigureAwait(false);
                await ctx.Intake.MarkCompletedAsync(run.ItemId, cancellationToken).ConfigureAwait(false);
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
        var curationId = default(Guid?);
        await AddLogAsync(db, run, StepOutcome.Rejected, actor, Clip($"{gate.ToDisplayName()} rejected: {feedback}", 2000), cancellationToken)
            .ConfigureAwait(false);

        switch (gate)
        {
            case WorkflowStage.AwaitingPlanApproval:
                Transition(run, WorkflowStateMachine.OnPlanDecision(approved: false));
                run.PlanRevisions++;
                run.PendingFeedback = feedback;
                break;

            case WorkflowStage.AwaitingDesignApproval:
                Transition(run, WorkflowStateMachine.OnDesignDecision(approved: false));
                run.DesignRevisions++;
                run.DesignAttempts = 0;
                run.PendingFeedback = feedback;
                break;

            case WorkflowStage.AwaitingPrApproval:
                // The rejection note becomes a lesson learned; the unverified code never becomes a completed-run memory.
                curationId = await QueueCurationAsync(db, run, CurationOutcome.Rejected, actor, feedback, cancellationToken).ConfigureAwait(false);
                var next = WorkflowStateMachine.OnPrDecision(approved: false, run.ReviewCycles);
                if (next == WorkflowStage.Developing)
                {
                    var entry = ReworkInstructionsBuilder.ForPrRejection(feedback, run.ReviewCycles, run.DevAttempts, UtcNow);
                    run.ReviewCycles++;
                    run.DevAttempts = 0;
                    await SaveReworkAsync(run, entry, run.ReviewCycles, 1, cancellationToken).ConfigureAwait(false);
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
        EnqueueCuration(curationId);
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

        var missing = MissingArtifactsFor(run, stage);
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
        ClearPause(run);
        if (stage == WorkflowStage.Developing && run.DevAttempts >= WorkflowLimits.MaxDevAttempts)
        {
            run.DevAttempts = 0; // A human override grants a fresh set of attempts.
        }

        if (stage == WorkflowStage.Designing)
        {
            run.DesignAttempts = 0;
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
            .Where(r => r.IsExecuting || (!r.IsPaused && (r.Stage == WorkflowStage.Intake
                    || r.Stage == WorkflowStage.Planning
                    || r.Stage == WorkflowStage.Designing
                    || r.Stage == WorkflowStage.Developing
                    || r.Stage == WorkflowStage.QaTesting
                    || r.Stage == WorkflowStage.ParallelReview)))
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var autoResume = _options.AutoResumeInterruptedRuns;
        var count = 0;
        var queue = new List<Guid>();
        foreach (var run in runs.Where(r => !_executing.ContainsKey(r.Id)))
        {
            run.IsExecuting = false;
            if (run.IsPaused || !run.Stage.IsAgentStage())
            {
                continue; // Stopped by a person (or left at a gate): just clear the stale executing flag.
            }

            if (autoResume)
            {
                await AddLogAsync(db, run, StepOutcome.Recovered, "system",
                    $"Recovered after restart; resuming {run.Stage.ToDisplayName()} from the last checkpoint.", cancellationToken).ConfigureAwait(false);
                queue.Add(run.Id);
            }
            else
            {
                MarkPaused(run, "system", $"The factory restarted while this run was in {run.Stage.ToDisplayName()}.");
                await AddLogAsync(db, run, StepOutcome.Paused, "system",
                    $"The factory restarted while this run was in {run.Stage.ToDisplayName()}. It is paused at its last checkpoint; press Resume to continue.",
                    cancellationToken).ConfigureAwait(false);
            }

            count++;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var id in queue)
        {
            _queue.Enqueue(id);
        }

        return count;
    }

    private async Task ExecuteStageAsync(FactoryDbContext db, WorkflowRun run, CancellationToken ct)
    {
        var ctx = await _projects.ForProjectAsync(run.ProjectId, ct).ConfigureAwait(false);
        switch (run.Stage)
        {
            case WorkflowStage.Intake:
                await RunIntakeAsync(db, run, ctx, ct).ConfigureAwait(false);
                break;
            case WorkflowStage.Planning:
                await RunPlanningAsync(db, run, ctx, ct).ConfigureAwait(false);
                break;
            case WorkflowStage.Designing:
                await RunDesignAsync(db, run, ctx, ct).ConfigureAwait(false);
                break;
            case WorkflowStage.Developing:
                await RunDevelopmentAsync(db, run, ctx, ct).ConfigureAwait(false);
                break;
            case WorkflowStage.QaTesting:
                await RunQaAsync(db, run, ctx, ct).ConfigureAwait(false);
                break;
            case WorkflowStage.ParallelReview:
                await RunReviewAsync(db, run, ctx, ct).ConfigureAwait(false);
                break;
            default:
                throw new InvalidWorkflowTransitionException($"{run.Stage} is not an agent stage.");
        }
    }

    private async Task RunIntakeAsync(FactoryDbContext db, WorkflowRun run, ProjectContext ctx, CancellationToken ct)
    {
        var item = await ctx.Intake.GetItemAsync(run.ItemId, ct).ConfigureAwait(false);
        if (item is null)
        {
            await FailAsync(db, run, WorkflowStage.Intake, $"Backlog item '{run.ItemId}' no longer exists at the source.", null, ct).ConfigureAwait(false);
            return;
        }

        await RecallAsync(db, run, ctx, MemoryRecallStage.Intake, MemoryQueries.ForIntake(item), ct).ConfigureAwait(false);
        var json = await RunAgentAsync(db, run, ctx, AgentCatalog.Intake, ArtifactKind.Intake, PromptBuilder.Intake(run, item, ctx.Paths), 1, ct)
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

    private async Task RunPlanningAsync(FactoryDbContext db, WorkflowRun run, ProjectContext ctx, CancellationToken ct)
    {
        if (run.IntakeJson is not null)
        {
            // Refresh recall with the intake agent's normalised summary: a sharper query than the raw ticket.
            await RecallAsync(db, run, ctx, MemoryRecallStage.Planning, MemoryQueries.ForPlanning(FactoryJson.Deserialize<IntakeArtifact>(run.IntakeJson)), ct)
                .ConfigureAwait(false);
        }

        var json = await RunAgentAsync(db, run, ctx, AgentCatalog.Planner, ArtifactKind.Plan, PromptBuilder.Planning(run, ctx.Paths), run.PlanRevisions + 1, ct)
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

    /// <summary>Is this item UI work? Reads the backlog item's frontmatter (ui: true) and the approved plan.</summary>
    private async Task<DesignDecision> DecideDesignAsync(WorkflowRun run, CancellationToken ct)
    {
        Contracts.Intake.BacklogItem? item = null;
        try
        {
            var ctx = await _projects.ForProjectAsync(run.ProjectId, ct).ConfigureAwait(false);
            item = await ctx.Intake.GetItemAsync(run.ItemId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KeyNotFoundException or FormatException or DirectoryNotFoundException)
        {
            LogIntakeUpdateFailed(_logger, run.ItemId, ex);
        }

        PlanArtifact? plan = null;
        if (run.PlanJson is not null)
        {
            try
            {
                plan = FactoryJson.Deserialize<PlanArtifact>(run.PlanJson);
            }
            catch (System.Text.Json.JsonException)
            {
                // An older plan shape: decide from the backlog item alone.
            }
        }

        return DesignDecision.For(item, plan, _options.Design);
    }

    /// <summary>
    /// Designing: writes tokens.css and the color and style sheet into design/rev-&lt;n&gt;/, runs the Designer Agent,
    /// checks its mockups use only tokens (one retry with the violations), writes index.html, captures Desktop and
    /// Mobile screenshots, and stops at Awaiting Design Approval.
    /// </summary>
    private async Task RunDesignAsync(FactoryDbContext db, WorkflowRun run, ProjectContext ctx, CancellationToken ct)
    {
        if (run.DesignAttempts >= WorkflowLimits.MaxDesignAttempts)
        {
            await FailAsync(db, run, WorkflowStage.Designing, $"Maximum of {WorkflowLimits.MaxDesignAttempts} design attempts reached.", null, ct).ConfigureAwait(false);
            return;
        }

        var source = await DesignTokenStore.LoadAsync(ctx.Paths.RepositoryRoot, ctx.Paths.FactoryRoot, ct).ConfigureAwait(false);
        if (source.Tokens is not { } tokens)
        {
            await FailAsync(db, run, WorkflowStage.Designing,
                Clip($"The design tokens in {source.Label} cannot be used: {string.Join(" ", source.Result.Errors.Take(5))} Fix the file and resume at Designing.", 2000),
                null, ct).ConfigureAwait(false);
            return;
        }

        run.DesignAttempts++;
        var revision = run.DesignRevisions + 1;
        var relative = DesignWorkspace.RevisionRelative(revision);
        var directory = Path.Combine(ctx.Paths.RunDirectory(run.Id), "design", $"rev-{revision}");
        await DesignWorkspace.PrepareAsync(directory, tokens, run.ItemTitle, fresh: run.DesignAttempts == 1, ct).ConfigureAwait(false);
        var contrast = tokens.CheckContrast();

        var prompt = PromptBuilder.Design(run, ctx.Paths, new DesignPromptContext(revision, relative, directory, source.Label, tokens, contrast));
        var json = await RunAgentAsync(db, run, ctx, AgentCatalog.Designer, ArtifactKind.Design, prompt, run.DesignAttempts, ct).ConfigureAwait(false);
        if (json is null)
        {
            return;
        }

        var design = FactoryJson.Deserialize<DesignArtifact>(json) with
        {
            RunId = run.Id.ToString("D"),
            ItemId = run.ItemId,
            Revision = revision,
            Directory = relative,
            TokensSha256 = tokens.Sha256,
        };
        run.DesignJson = FactoryJson.Serialize(design);

        var violations = MockupLinter.Lint(directory, tokens, design.Screens.Select(s => s.File)).Select(v => v.ToString()).ToList();
        violations.AddRange(design.Screens.GroupBy(s => s.Id, StringComparer.Ordinal).Where(g => g.Count() > 1)
            .Select(g => $"02_design.json: screen id '{g.Key}' is used {g.Count()} times."));
        var check = new DesignCheck
        {
            Revision = revision,
            Attempt = run.DesignAttempts,
            Directory = relative,
            TokensSource = source.Label,
            TokensSha256 = tokens.Sha256,
            Contrast = contrast.Select(DesignContrastRecord.From).ToList(),
            TokenWarnings = source.Result.Warnings,
            Violations = violations,
        };

        if (violations.Count > 0)
        {
            run.DesignCheckJson = FactoryJson.Serialize(check);
            await _artifacts.WriteFileAsync(run.Id, DesignCheck.FileName, run.DesignCheckJson, ct).ConfigureAwait(false);
            var next = WorkflowStateMachine.AfterDesign(mockupsFollowTheRules: false, run.DesignAttempts);
            if (next == WorkflowStage.Failed)
            {
                await _artifacts.WriteAsync(run.Id, ArtifactKind.Design, run.DesignJson, ct).ConfigureAwait(false);
                await FailAsync(db, run, WorkflowStage.Designing,
                    Clip($"The mockups still break the design rules after {WorkflowLimits.MaxDesignAttempts} attempts ({violations.Count} problem(s)): " +
                         string.Join("; ", violations.Take(5)), 2000), null, ct).ConfigureAwait(false);
                return;
            }

            run.PendingFeedback = DesignWorkspace.DescribeViolations(violations);
            await AddLogAsync(db, run, StepOutcome.Failed, "system",
                Clip($"Design attempt {run.DesignAttempts} of {WorkflowLimits.MaxDesignAttempts}: {violations.Count} mockup problem(s), e.g. {violations[0]}. Sending them back to the designer.", 2000),
                ct).ConfigureAwait(false);
            Transition(run, next);
            run.IsExecuting = false;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return;
        }

        await File.WriteAllTextAsync(Path.Combine(directory, DesignIndexPage.FileName), DesignIndexPage.Build(design, $"{run.ItemId}: {run.ItemTitle}"), ct)
            .ConfigureAwait(false);
        MockupCaptureResult capture;
        try
        {
            capture = await _mockups.CaptureAsync(new MockupCaptureRequest(run.Id, directory, relative,
                design.Screens.Select(s => new MockupScreen(s.Id, s.File)).ToList(), ctx.Paths.AuditToolScript), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            capture = MockupCaptureResult.Failed(ex.Message);
        }

        check = check with
        {
            Capture = capture.Status,
            CaptureMessage = capture.Message,
            Screenshots = capture.Screenshots,
            Accessibility = capture.Accessibility,
        };
        run.DesignCheckJson = FactoryJson.Serialize(check);
        await _artifacts.WriteFileAsync(run.Id, DesignCheck.FileName, run.DesignCheckJson, ct).ConfigureAwait(false);
        await AddLogAsync(db, run, capture.Status == MockupCaptureStatus.Failed ? StepOutcome.Failed : StepOutcome.Succeeded, "system",
            Clip($"Design revision {revision}: {design.Screens.Count} screen(s) built from {source.Label}; " +
                 $"{check.Contrast.Count - check.ContrastFailures} of {check.Contrast.Count} contrast pairs meet WCAG AA. " +
                 $"Screenshots: {capture.Status}{(capture.Message is null ? "" : $" ({capture.Message})")}", 2000), ct).ConfigureAwait(false);
        run.PendingFeedback = null;
        await CompleteStageAsync(db, run, ArtifactKind.Design, run.DesignJson, WorkflowStateMachine.AfterDesign(mockupsFollowTheRules: true, run.DesignAttempts), ct)
            .ConfigureAwait(false);
    }

    private async Task RunDevelopmentAsync(FactoryDbContext db, WorkflowRun run, ProjectContext ctx, CancellationToken ct)
    {
        if (run.DevAttempts >= WorkflowLimits.MaxDevAttempts)
        {
            await FailAsync(db, run, WorkflowStage.Developing, $"Maximum of {WorkflowLimits.MaxDevAttempts} development attempts reached.", null, ct)
                .ConfigureAwait(false);
            return;
        }

        run.DevAttempts++;
        var prompt = PromptBuilder.Development(run, ctx.Paths, BaseBranch(ctx), BuildCommands(ctx));
        var started = UtcNow;
        var invocation = new AgentInvocation(run.Id, run.ItemId, WorkflowStage.Developing, AgentCatalog.Developer, ArtifactKind.DevResult,
            prompt, run.DevAttempts, run.ReviewCycles) { Paths = ctx.Paths };
        var result = await _agents.RunAsync(invocation, ct).ConfigureAwait(false);
        await LogAgentResultAsync(db, run, ctx, AgentCatalog.Developer, run.DevAttempts, prompt, started, result, ct).ConfigureAwait(false);

        if (!result.Succeeded || result.OutputJson is null)
        {
            if (result.FailureKind == AgentFailureKind.AgentNotDefined)
            {
                // A configuration problem, not a bad attempt: retrying cannot help.
                await FailAsync(db, run, WorkflowStage.Developing, result.Error ?? "The developer agent is not defined.", null, ct).ConfigureAwait(false);
                return;
            }

            var errors = result.ValidationErrors.Count > 0 ? Environment.NewLine + string.Join(Environment.NewLine, result.ValidationErrors.Take(25)) : "";
            await RetryOrFailDevelopmentAsync(db, run, null,
                $"The developer agent did not return a valid 03_dev_result.json ({result.FailureKind}).",
                $"{result.Error}{errors}", fromVerification: false, ct).ConfigureAwait(false);
            return;
        }

        var reported = FactoryJson.Deserialize<DevResultArtifact>(result.OutputJson);
        var dev = reported with
        {
            RunId = run.Id.ToString("D"),
            Attempt = run.DevAttempts,
            Branch = BranchFor(run, reported.Branch),
        };
        run.DevResultJson = FactoryJson.Serialize(dev);

        if (!dev.IsSuccessful())
        {
            var reason = !dev.BuildSucceeded ? "The build failed." : !dev.TestsSucceeded ? $"{dev.TestsFailed} test(s) failed." : $"The developer reported {dev.Status}.";
            await RetryOrFailDevelopmentAsync(db, run, dev, reason, dev.ErrorTrace, fromVerification: false, ct).ConfigureAwait(false);
            return;
        }

        // Trust, but verify: re-run the build and tests ourselves before spending QA and review time.
        var verification = await _verifier.VerifyAsync(run.Id, new WorkspaceTarget(ctx.Paths.WorkspaceDirectory, ctx.Project?.BuildCommandList()), ct)
            .ConfigureAwait(false);
        if (!verification.Succeeded)
        {
            await AddLogAsync(db, run, StepOutcome.Failed, "system", Clip($"Build verification failed: {verification.Command}", 2000), ct).ConfigureAwait(false);
            await RetryOrFailDevelopmentAsync(db, run, dev, $"Orchestrator verification '{verification.Command}' failed.", verification.Output,
                fromVerification: true, ct).ConfigureAwait(false);
            return;
        }

        run.PendingFeedback = null;
        await CompleteStageAsync(db, run, ArtifactKind.DevResult, run.DevResultJson,
            WorkflowStateMachine.AfterDevelopmentAttempt(succeeded: true, run.DevAttempts), ct).ConfigureAwait(false);
    }

    /// <summary>Inner dev retry loop: inject the error trace into the next attempt, or fail after the last one.</summary>
    private async Task RetryOrFailDevelopmentAsync(FactoryDbContext db, WorkflowRun run, DevResultArtifact? dev, string reason, string trace,
        bool fromVerification, CancellationToken ct)
    {
        var next = WorkflowStateMachine.AfterDevelopmentAttempt(succeeded: false, run.DevAttempts);
        var entry = ReworkInstructionsBuilder.ForDevFailure(dev, reason, trace, run.ReviewCycles, run.DevAttempts, UtcNow, fromVerification);
        await SaveReworkAsync(run, entry, run.ReviewCycles, Math.Min(run.DevAttempts + 1, WorkflowLimits.MaxDevAttempts), ct).ConfigureAwait(false);
        if (run.DevResultJson is not null && dev is not null)
        {
            await _artifacts.WriteAsync(run.Id, ArtifactKind.DevResult, run.DevResultJson, ct).ConfigureAwait(false);
        }

        if (next == WorkflowStage.Failed)
        {
            var detail = string.IsNullOrWhiteSpace(trace) ? "" : $" Last error: {FirstLine(trace)}";
            await FailAsync(db, run, WorkflowStage.Developing,
                $"Development failed on attempt {run.DevAttempts} of {WorkflowLimits.MaxDevAttempts}: {reason}{detail}", null, ct).ConfigureAwait(false);
            return;
        }

        await AddLogAsync(db, run, StepOutcome.Failed, "system",
            Clip($"Dev attempt {run.DevAttempts} of {WorkflowLimits.MaxDevAttempts} failed: {reason} Retrying with the error trace.", 2000), ct)
            .ConfigureAwait(false);
        Transition(run, next);
        run.IsExecuting = false;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task RunQaAsync(FactoryDbContext db, WorkflowRun run, ProjectContext ctx, CancellationToken ct)
    {
        var audit = ctx.Project is { QaAppProject: { Length: > 0 } app }
            ? new QaAuditOptions { AppProject = app, AppUrl = _options.QaAudit.AppUrl, DefaultRoutes = _options.QaAudit.DefaultRoutes }
            : _options.QaAudit;
        var prompt = PromptBuilder.Qa(run, ctx.Paths, audit, BuildCommands(ctx));
        var started = UtcNow;
        var invocation = new AgentInvocation(run.Id, run.ItemId, WorkflowStage.QaTesting, AgentCatalog.Qa, ArtifactKind.QaReport,
            prompt, Math.Max(1, run.DevAttempts), run.ReviewCycles) { Paths = ctx.Paths };
        var result = await _agents.RunAsync(invocation, ct).ConfigureAwait(false);
        await LogAgentResultAsync(db, run, ctx, AgentCatalog.Qa, Math.Max(1, run.DevAttempts), prompt, started, result, ct).ConfigureAwait(false);
        if (!result.Succeeded || result.OutputJson is null)
        {
            await FailAgentAsync(db, run, result, ct).ConfigureAwait(false);
            return;
        }

        var qa = FactoryJson.Deserialize<QaReportArtifact>(result.OutputJson) with
        {
            RunId = run.Id.ToString("D"),
            Attempt = Math.Max(1, run.DevAttempts),
        };
        if (qa.Verdict == QaVerdict.Pass && qa.MigrationChecks.Any(m => m.Destructive))
        {
            // Safety rule 1 is not negotiable: destructive DDL can never pass QA.
            qa = qa with { Verdict = QaVerdict.Fail, ReworkInstructions = (qa.ReworkInstructions + " Destructive DDL found; remove it.").Trim() };
        }

        run.QaReportJson = FactoryJson.Serialize(qa);
        var next = WorkflowStateMachine.AfterQa(qa.Verdict, run.DevAttempts);
        if (qa.Verdict == QaVerdict.Fail)
        {
            var entry = ReworkInstructionsBuilder.ForQaFailure(qa, run.ReviewCycles, run.DevAttempts, UtcNow);
            await SaveReworkAsync(run, entry, run.ReviewCycles, Math.Min(run.DevAttempts + 1, WorkflowLimits.MaxDevAttempts), ct).ConfigureAwait(false);
        }

        if (next == WorkflowStage.Failed)
        {
            await _artifacts.WriteAsync(run.Id, ArtifactKind.QaReport, run.QaReportJson, ct).ConfigureAwait(false);
            await FailAsync(db, run, WorkflowStage.QaTesting,
                $"QA failed on attempt {run.DevAttempts} of {WorkflowLimits.MaxDevAttempts}. {qa.ReworkInstructions}".Trim(), null, ct).ConfigureAwait(false);
            return;
        }

        if (next != WorkflowStage.Developing)
        {
            run.PendingFeedback = null;
        }

        await CompleteStageAsync(db, run, ArtifactKind.QaReport, run.QaReportJson, next, ct).ConfigureAwait(false);
    }

    private async Task RunReviewAsync(FactoryDbContext db, WorkflowRun run, ProjectContext ctx, CancellationToken ct)
    {
        var cycle = run.ReviewCycles + 1;
        var commitSha = run.DevResultJson is null ? "" : FactoryJson.Deserialize<DevResultArtifact>(run.DevResultJson).CommitSha;

        // Fan-out: the three reviewers are independent and audit the same commit and the same QA screenshots,
        // so they run concurrently. The DbContext is only touched after Task.WhenAll (fan-in).
        var calls = AgentCatalog.Reviewers.Select(async reviewer =>
        {
            var prompt = PromptBuilder.Review(run, reviewer.Category, ctx.Paths);
            var started = UtcNow;
            var invocation = new AgentInvocation(run.Id, run.ItemId, WorkflowStage.ParallelReview, reviewer.Agent, ArtifactKind.Review, prompt, cycle,
                run.ReviewCycles) { Paths = ctx.Paths };
            var result = await _agents.RunAsync(invocation, ct).ConfigureAwait(false);
            return (reviewer.Agent, reviewer.Category, Prompt: prompt, Started: started, Result: result);
        }).ToList();
        var results = await Task.WhenAll(calls).ConfigureAwait(false);

        var outputs = new List<ReviewerOutput>();
        var failures = new List<string>();
        foreach (var (agent, category, prompt, started, result) in results)
        {
            await LogAgentResultAsync(db, run, ctx, agent, cycle, prompt, started, result, ct).ConfigureAwait(false);
            if (!result.Succeeded || result.OutputJson is null)
            {
                failures.Add($"{agent}: {result.Error}");
                continue;
            }

            var report = FactoryJson.Deserialize<ReviewReportArtifact>(result.OutputJson) with
            {
                RunId = run.Id.ToString("D"),
                Cycle = cycle,
                CommitSha = commitSha,
            };
            await _artifacts.WriteFileAsync(run.Id, ArtifactFiles.ReviewerFileName(category), FactoryJson.Serialize(report), ct).ConfigureAwait(false);
            outputs.Add(new ReviewerOutput(category, report));
        }

        if (failures.Count > 0)
        {
            await FailAsync(db, run, WorkflowStage.ParallelReview, $"Parallel review failed. {string.Join(" | ", failures)}", null, ct).ConfigureAwait(false);
            return;
        }

        var merged = ReviewAggregator.Merge(run.Id, cycle, commitSha, outputs);
        run.ReviewJson = FactoryJson.Serialize(merged);
        var check = _validator.Validate(ArtifactKind.Review, run.ReviewJson);
        if (!check.IsValid)
        {
            await FailAsync(db, run, WorkflowStage.ParallelReview, "Merged review does not match the schema: " + check, null, ct).ConfigureAwait(false);
            return;
        }

        var tally = ReviewAggregator.Tally(merged);
        var next = WorkflowStateMachine.AfterReview(tally.Critical, run.ReviewCycles);
        if (next == WorkflowStage.Failed)
        {
            await _artifacts.WriteAsync(run.Id, ArtifactKind.Review, run.ReviewJson, ct).ConfigureAwait(false);
            var titles = string.Join("; ", ReviewAggregator.CriticalFindings(merged).Take(5)
                .Select(c => $"{ReviewAggregator.DisplayName(c.Category)}: {c.Finding.Title}"));
            await FailAsync(db, run, WorkflowStage.ParallelReview,
                $"{tally.Critical} Critical finding(s) remain after {WorkflowLimits.MaxReviewCycles} review rework cycles; a person needs to decide. {titles}",
                null, ct).ConfigureAwait(false);
            return;
        }

        if (next == WorkflowStage.Developing)
        {
            var entry = ReworkInstructionsBuilder.ForReview(merged, run.ReviewCycles, run.DevAttempts, UtcNow);
            run.ReviewCycles++;
            run.DevAttempts = 0;
            await SaveReworkAsync(run, entry, run.ReviewCycles, 1, ct).ConfigureAwait(false);
        }
        else
        {
            run.PendingFeedback = null;
        }

        await CompleteStageAsync(db, run, ArtifactKind.Review, run.ReviewJson, next, ct).ConfigureAwait(false);
        if (next == WorkflowStage.AwaitingPrApproval)
        {
            await TryPublishPullRequestAsync(db, run, ctx, "system", ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Pre-flight recall: queries episodic memory, saves 00_memory_context.json and logs what was found.
    /// Memory is advisory, so a failure here never fails the run.
    /// </summary>
    private async Task RecallAsync(FactoryDbContext db, WorkflowRun run, ProjectContext ctx, MemoryRecallStage stage, string query, CancellationToken ct)
    {
        MemoryContextArtifact? context;
        try
        {
            var scope = new MemoryScope(ctx.Project?.Key, ctx.Project?.IncludeSharedLessons ?? true);
            context = await _recall.RecallAsync(run.Id, run.ItemId, stage, query, scope, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogRecallCrashed(_logger, run.Id, ex);
            return;
        }

        if (context is null)
        {
            return;
        }

        if (stage == MemoryRecallStage.Planning && run.MemoryContextJson is not null)
        {
            try
            {
                context = MemoryContextMerge.KeepEarlierDuplicates(FactoryJson.Deserialize<MemoryContextArtifact>(run.MemoryContextJson), context);
            }
            catch (System.Text.Json.JsonException)
            {
                // An older or hand-edited context; use the fresh one.
            }
        }

        var json = FactoryJson.Serialize(context);
        var check = _validator.Validate(ArtifactKind.MemoryContext, json);
        if (!check.IsValid)
        {
            LogRecallInvalid(_logger, run.Id, check.ToString());
            return;
        }

        run.MemoryContextJson = json;
        await _artifacts.WriteAsync(run.Id, ArtifactKind.MemoryContext, json, ct).ConfigureAwait(false);
        await AddLogAsync(db, run, StepOutcome.Succeeded, "memory", Clip($"Memory recall before {stage}: {context.Notes}", 2000), ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Adds a Pending curation for the curator worker, unless memory or this kind of curation is turned off.</summary>
    private async Task<Guid?> QueueCurationAsync(FactoryDbContext db, WorkflowRun run, CurationOutcome outcome, string actor, string? comment, CancellationToken ct)
    {
        var memory = _options.Memory;
        if (_curations is null || !memory.Enabled
            || (outcome == CurationOutcome.Approved && !memory.CurateOnApproval)
            || (outcome == CurationOutcome.Rejected && !memory.CurateOnRejection))
        {
            return null;
        }

        var sequence = 1 + (await db.MemoryCurations.Where(c => c.RunId == run.Id).MaxAsync(c => (int?)c.Sequence, ct).ConfigureAwait(false) ?? 0);
        var curation = new MemoryCuration
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            ItemId = run.ItemId,
            Outcome = outcome,
            Sequence = sequence,
            RequestedBy = Clip(actor, 128),
            HumanComment = string.IsNullOrWhiteSpace(comment) ? null : Clip(comment, 4000),
            CreatedUtc = UtcNow,
        };
        db.MemoryCurations.Add(curation);
        await AddLogAsync(db, run, StepOutcome.Started, "memory",
            outcome == CurationOutcome.Approved
                ? "Memory curator queued: the approved run and its lessons will be indexed."
                : "Memory curator queued: the rejection feedback will be indexed as a lesson.", ct).ConfigureAwait(false);
        return curation.Id;
    }

    /// <summary>File in the run folder with the factory and agent versions the run started with.</summary>
    public const string RunVersionsFileName = "run_versions.json";

    public async Task<PullRequestResult> PublishPullRequestAsync(Guid runId, string actor, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var run = await LoadAsync(db, runId, cancellationToken).ConfigureAwait(false);
        if (run.Stage is not (WorkflowStage.AwaitingPrApproval or WorkflowStage.Completed))
        {
            throw new InvalidWorkflowTransitionException($"Run is at {run.Stage.ToDisplayName()}; a pull request is opened once review passes.");
        }

        var ctx = await _projects.ForProjectAsync(run.ProjectId, cancellationToken).ConfigureAwait(false);
        var result = await TryPublishPullRequestAsync(db, run, ctx, actor, cancellationToken).ConfigureAwait(false)
            ?? PullRequestResult.Failed(PullRequestSkipReason(ctx) ?? "Pull requests are not configured.");
        _notifier.Notify(run.Id);
        return result;
    }

    /// <summary>Why no pull request can be opened for this project, or null when one can.</summary>
    private string? PullRequestSkipReason(ProjectContext ctx) => ctx.Project switch
    {
        _ when _pullRequests is null || !_options.PullRequests.Enabled => "Pull requests are turned off (Factory:PullRequests:Enabled).",
        null => "Runs outside a registered project do not open pull requests.",
        { OpenPullRequests: false } => $"Opening pull requests is turned off for project '{ctx.Project.Name}'.",
        { GitHubRepository: null or "" } => $"Project '{ctx.Project.Name}' has no GitHub repository set, so the branch was not pushed.",
        _ => null,
    };

    /// <summary>
    /// Pushes feat/&lt;ticket-id&gt; and opens (or updates) the pull request against the project's default branch, with the
    /// agent versions in its description. A failure is recorded on the run and in the step log; it never fails the run.
    /// Returns null when pull requests do not apply to this project.
    /// </summary>
    private async Task<PullRequestResult?> TryPublishPullRequestAsync(FactoryDbContext db, WorkflowRun run, ProjectContext ctx, string actor, CancellationToken ct)
    {
        var skip = PullRequestSkipReason(ctx);
        if (skip is not null)
        {
            if (ctx.Project is not null && ctx.Project.OpenPullRequests)
            {
                await AddLogAsync(db, run, StepOutcome.Succeeded, "github", Clip($"Pull request not opened: {skip}", 2000), ct).ConfigureAwait(false);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            return null;
        }

        var project = ctx.Project!;
        var branch = run.DevResultJson is null ? BranchFor(run, null) : BranchFor(run, FactoryJson.Deserialize<DevResultArtifact>(run.DevResultJson).Branch);
        RunVersionSnapshot? versions = null;
        if (run.AgentVersionsJson is not null)
        {
            try
            {
                versions = FactoryJson.Deserialize<RunVersionSnapshot>(run.AgentVersionsJson);
            }
            catch (System.Text.Json.JsonException)
            {
                // Shown as "not recorded" in the description.
            }
        }

        var request = new PullRequestRequest(ctx.Paths.RepositoryRoot, project.GitHubRepository!, project.GitRemoteName, project.DefaultBranch, branch,
            PullRequestBodyBuilder.Title(run), PullRequestBodyBuilder.Build(run, versions), project.DraftPullRequests);
        PullRequestResult result;
        try
        {
            result = await _pullRequests!.PublishAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            result = PullRequestResult.Failed(ex.Message);
        }

        run.PullRequestUpdatedUtc = UtcNow;
        if (result.Succeeded)
        {
            run.PullRequestUrl = result.Url ?? run.PullRequestUrl;
            run.PullRequestNumber = result.Number ?? run.PullRequestNumber;
            run.PullRequestError = null;
            await AddLogAsync(db, run, StepOutcome.Succeeded, actor == "system" ? "github" : actor,
                Clip($"{(result.Created ? "Opened" : "Updated")} pull request {result.Url} ({branch} → {project.DefaultBranch}) in {project.GitHubRepository}.", 2000),
                ct).ConfigureAwait(false);
        }
        else
        {
            run.PullRequestError = Clip(result.Error ?? "Unknown error.", 2000);
            await AddLogAsync(db, run, StepOutcome.Failed, actor == "system" ? "github" : actor,
                Clip($"Could not push {branch} or open the pull request in {project.GitHubRepository}: {result.Error}", 2000), ct).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>The factory version and every agent in the project as the run starts, compared with .factory/manifest.json.</summary>
    private async Task<RunVersionSnapshot> SnapshotVersionsAsync(ProjectContext ctx, CancellationToken ct)
    {
        var agents = await ProjectAssetService.SnapshotAgentsAsync(ctx.Paths.RepositoryRoot, ctx.Paths.AgentsDirectory, ct).ConfigureAwait(false);
        ProjectManifest? manifest = null;
        try
        {
            manifest = await ProjectManifest.ReadAsync(ctx.Paths.RepositoryRoot, ct).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            // An unreadable manifest is reported on the project's page; the run still records the agents' hashes.
        }

        return new RunVersionSnapshot
        {
            FactoryVersion = Projects.FactoryVersion.Build,
            ManifestFactoryVersion = manifest?.FactoryVersion,
            ProjectKey = ctx.Project?.Key,
            CapturedUtc = UtcNow,
            Agents = agents,
        };
    }

    private static string DescribeVersions(RunVersionSnapshot versions)
    {
        var agents = versions.Agents.Count == 0
            ? "no agent files found"
            : string.Join(", ", versions.Agents.Select(a => $"{a.Name} {a.Version ?? "?"}{(a.ChangedLocally ? " (changed locally)" : "")}"));
        return $"Factory {versions.FactoryVersion}; agents: {agents}.";
    }

    private static string? BaseBranch(ProjectContext ctx) => ctx.Project?.DefaultBranch;

    private IReadOnlyList<string> BuildCommands(ProjectContext ctx) => ctx.Project?.BuildCommandList() ?? _options.Verification.Commands;

    private void EnqueueCuration(Guid? curationId)
    {
        if (curationId is { } id)
        {
            _curations?.Enqueue(id);
        }
    }

    /// <summary>Adds <paramref name="entry"/> to the cumulative rework history, saves rework_instructions.json and queues a summary.</summary>
    private async Task SaveReworkAsync(WorkflowRun run, ReworkEntry entry, int reviewCycle, int nextDevAttempt, CancellationToken ct)
    {
        var previous = run.ReworkJson is null ? null : FactoryJson.Deserialize<ReworkInstructionsArtifact>(run.ReworkJson);
        var branch = run.DevResultJson is null ? BranchFor(run, null) : FactoryJson.Deserialize<DevResultArtifact>(run.DevResultJson).Branch;
        var rework = ReworkInstructionsBuilder.Append(previous, run.Id, run.ItemId, branch, reviewCycle, nextDevAttempt, entry);
        run.ReworkJson = FactoryJson.Serialize(rework);
        run.PendingFeedback = ReworkInstructionsBuilder.Describe(rework);
        await _artifacts.WriteAsync(run.Id, ArtifactKind.ReworkInstructions, run.ReworkJson, ct).ConfigureAwait(false);
    }

    /// <summary>The feature branch for a run: feat/&lt;ticket-id&gt;, unless the developer already reported one.</summary>
    internal static string BranchFor(WorkflowRun run, string? reported) =>
        !string.IsNullOrWhiteSpace(reported) && reported.StartsWith("feat/", StringComparison.Ordinal)
            ? reported
            : "feat/" + new string(run.ItemId.Select(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-').ToArray());

    private async Task FailAgentAsync(FactoryDbContext db, WorkflowRun run, AgentRunResult result, CancellationToken ct)
    {
        var detail = result.ValidationErrors.Count > 0 ? $" {string.Join("; ", result.ValidationErrors.Take(5))}" : "";
        await FailAsync(db, run, run.Stage, $"{result.Error}{detail}", null, ct).ConfigureAwait(false);
    }

    /// <summary>Runs one agent, logs the call and returns the validated JSON, or fails the run and returns null.</summary>
    private async Task<string?> RunAgentAsync(FactoryDbContext db, WorkflowRun run, ProjectContext ctx, string agent, ArtifactKind kind, string prompt, int attempt,
        CancellationToken ct)
    {
        var started = UtcNow;
        var result = await _agents.RunAsync(new AgentInvocation(run.Id, run.ItemId, run.Stage, agent, kind, prompt, attempt) { Paths = ctx.Paths }, ct)
            .ConfigureAwait(false);
        await LogAgentResultAsync(db, run, ctx, agent, attempt, prompt, started, result, ct).ConfigureAwait(false);
        if (result.Succeeded && result.OutputJson is not null)
        {
            return result.OutputJson;
        }

        await FailAgentAsync(db, run, result, ct).ConfigureAwait(false);
        return null;
    }

    private async Task LogAgentResultAsync(FactoryDbContext db, WorkflowRun run, ProjectContext ctx, string agent, int attempt, string prompt, DateTime started,
        AgentRunResult result, CancellationToken ct)
    {
        // The agent file as it was when it ran: a project may edit its copy between runs (or mid-run).
        var used = await ProjectAssetService.DescribeAgentAsync(ctx.Paths.AgentsDirectory, agent, ct).ConfigureAwait(false);
        var log = NewLog(run, await NextSequenceAsync(db, run, ct).ConfigureAwait(false),
            result.Succeeded ? StepOutcome.Succeeded : StepOutcome.Failed, "agent",
            result.Succeeded ? $"{agent} returned a valid {Describe(result)}" : result.Error);
        log.AgentName = agent;
        log.AgentVersion = used?.Version is { } version ? Clip(version, 32) : null;
        log.AgentSha256 = used?.Sha256;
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

    /// <summary>Saved artifacts a run still lacks before it can be resumed at <paramref name="stage"/>.</summary>
    public static IReadOnlyList<ArtifactKind> MissingArtifactsFor(WorkflowRun run, WorkflowStage stage) =>
        WorkflowStateMachine.PrerequisitesFor(stage).Where(kind => ArtifactJson(run, kind) is null).ToList();

    public static string? ArtifactJson(WorkflowRun run, ArtifactKind kind) => kind switch
    {
        ArtifactKind.Intake => run.IntakeJson,
        ArtifactKind.Plan => run.PlanJson,
        ArtifactKind.Design => run.DesignJson,
        ArtifactKind.DevResult => run.DevResultJson,
        ArtifactKind.QaReport => run.QaReportJson,
        ArtifactKind.Review => run.ReviewJson,
        ArtifactKind.ReworkInstructions => run.ReworkJson,
        ArtifactKind.MemoryContext => run.MemoryContextJson,
        _ => null,
    };

    private static string FirstLine(string text) => text.Trim().Split('\n')[0].Trim();

    private static string Describe(AgentRunResult result) =>
        $"artifact in {result.Duration.TotalSeconds:0.0}s ({result.Usage.InputTokens} in / {result.Usage.OutputTokens} out tokens).";

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not update backlog item {ItemId} at its source")]
    private static partial void LogIntakeUpdateFailed(ILogger logger, string itemId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Memory recall for run {RunId} threw; continuing without memory")]
    private static partial void LogRecallCrashed(ILogger logger, Guid runId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Memory context for run {RunId} broke its schema and was skipped: {Errors}")]
    private static partial void LogRecallInvalid(ILogger logger, Guid runId, string errors);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {RunId} crashed during {Stage}")]
    private static partial void LogStageCrashed(ILogger logger, Guid runId, WorkflowStage stage, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Stop requested for run {RunId} by {Actor}; ending its agent")]
    private static partial void LogStopRequested(ILogger logger, Guid runId, string actor);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {RunId} paused in {Stage} by {Actor}")]
    private static partial void LogPaused(ILogger logger, Guid runId, WorkflowStage stage, string actor);

    private sealed record StopRequest(string Actor, string? Reason);

    /// <summary>The cancellation a Stop uses for one executing run, linked to the worker's shutdown token.</summary>
    private sealed class RunControl(CancellationToken shutdown) : IDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        private StopRequest? _request;

        public CancellationToken Token => _stop.Token;

        public StopRequest? StopRequest => Volatile.Read(ref _request);

        public void Stop(StopRequest request)
        {
            if (Interlocked.CompareExchange(ref _request, request, null) is null)
            {
                try
                {
                    _stop.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Finished in the meantime.
                }
            }
        }

        public void Dispose() => _stop.Dispose();
    }
}
