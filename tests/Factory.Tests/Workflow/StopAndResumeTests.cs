using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Workflow;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Workflow;

/// <summary>Stop (the kill switch), Resume, and what a restart does to runs that were in an agent stage.</summary>
public sealed class StopAndResumeTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private readonly EngineHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Stop_WhileTheDeveloperRuns_EndsTheAgent_PausesTheRun_AndDoesNotCountTheAttempt()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();
        await _h.Engine.ApproveAsync(id, "lead");
        var blocker = BlockAgent(AgentCatalog.Developer, firstCallOnly: true);

        var executing = _h.Engine.ExecuteAsync(id);
        await blocker.Started.Task.WaitAsync(Wait);
        Assert.True(_h.Engine.IsRunning(id));

        Assert.Equal(StopRunResult.Stopping, await _h.Engine.StopAsync(id, "lead", "Wrong ticket"));
        await executing.WaitAsync(Wait);

        Assert.True(blocker.Cancelled, "The agent's cancellation token was not cancelled, so its process tree would keep running.");
        Assert.False(_h.Engine.IsRunning(id));
        var run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.Developing, run.Stage);
        Assert.True(run.IsPaused);
        Assert.False(run.IsExecuting);
        Assert.Equal(0, run.DevAttempts); // The stopped attempt is not counted.
        Assert.Null(run.LastError);
        Assert.Equal("lead", run.PausedBy);
        Assert.Equal("Wrong ticket", run.PauseReason);
        Assert.NotNull(run.PausedUtc);
        Assert.DoesNotContain(run.Steps, s => s.Outcome == StepOutcome.Failed);
        var paused = Assert.Single(run.Steps, s => s.Outcome == StepOutcome.Paused);
        Assert.Contains("attempt is not counted", paused.Message, StringComparison.Ordinal);

        // Resume: the developer runs again as attempt 1 and the run carries on to the PR gate.
        _h.Queue.Enqueued.Clear();
        await _h.Engine.ResumeAsync(id, "lead");
        Assert.Equal([id], _h.Queue.Enqueued);
        await _h.Engine.ExecuteAsync(id);

        run = await _h.GetRunAsync(id);
        Assert.False(run.IsPaused);
        Assert.Null(run.PauseReason);
        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Equal([1, 1], _h.Agents.Calls.Where(c => c.AgentName == AgentCatalog.Developer).Select(c => c.Attempt));
        Assert.Contains(run.Steps, s => s.Outcome == StepOutcome.Resumed);
    }

    [Fact]
    public async Task Stop_DuringParallelReview_EndsEveryReviewer()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();
        await _h.Engine.ApproveAsync(id, "lead");
        var started = 0;
        var cancelled = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Agents.Override = async (inv, ct) =>
        {
            if (inv.Stage != WorkflowStage.ParallelReview)
            {
                return null;
            }

            if (Interlocked.Increment(ref started) == AgentCatalog.Reviewers.Count)
            {
                allStarted.TrySetResult();
            }

            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref cancelled);
                throw;
            }

            return null;
        };

        var executing = _h.Engine.ExecuteAsync(id);
        await allStarted.Task.WaitAsync(Wait);
        await _h.Engine.StopAsync(id, "lead");
        await executing.WaitAsync(Wait);

        Assert.Equal(AgentCatalog.Reviewers.Count, cancelled);
        var run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.ParallelReview, run.Stage);
        Assert.True(run.IsPaused);
        Assert.Equal(0, run.ReviewCycles);
    }

    [Fact]
    public async Task Stop_OfAQueuedRun_PausesIt_SoTheWorkerSkipsIt()
    {
        var id = await _h.Engine.StartRunAsync("FEAT-001", "tester");

        Assert.Equal(StopRunResult.Paused, await _h.Engine.StopAsync(id, "lead"));
        Assert.Equal(StopRunResult.AlreadyPaused, await _h.Engine.StopAsync(id, "lead"));

        await _h.Engine.ExecuteAsync(id); // what the worker does when the id comes off the queue
        Assert.Empty(_h.Agents.Calls);
        var run = await _h.GetRunAsync(id);
        Assert.True(run.IsPaused);
        Assert.Equal(WorkflowStage.Intake, run.Stage);
        Assert.Contains(run.Steps, s => s.Outcome == StepOutcome.Paused && s.Actor == "lead");
    }

    [Fact]
    public async Task Stop_AtAnApprovalGate_IsRefused()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();

        var ex = await Assert.ThrowsAsync<InvalidWorkflowTransitionException>(() => _h.Engine.StopAsync(id, "lead"));
        Assert.Contains("only runs in an agent stage can be stopped", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resume_OfARunThatIsNotPaused_IsRefused()
    {
        var id = await _h.Engine.StartRunAsync("FEAT-001", "tester");

        await Assert.ThrowsAsync<InvalidWorkflowTransitionException>(() => _h.Engine.ResumeAsync(id, "lead"));
    }

    [Fact]
    public async Task Resume_WhileTheStoppedAgentIsStillEnding_IsRefused()
    {
        var id = await _h.Engine.StartRunAsync("FEAT-001", "tester");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Agents.Override = async (inv, ct) =>
        {
            started.TrySetResult();
            await release.Task; // an agent that takes its time to exit after the stop
            ct.ThrowIfCancellationRequested();
            return null;
        };

        var executing = _h.Engine.ExecuteAsync(id);
        await started.Task.WaitAsync(Wait);
        await _h.Engine.StopAsync(id, "lead");

        await Assert.ThrowsAsync<InvalidOperationException>(() => _h.Engine.ResumeAsync(id, "lead"));
        release.SetResult();
        await executing.WaitAsync(Wait);
        await _h.Engine.ResumeAsync(id, "lead");
    }

    [Fact]
    public async Task StopAll_StopsRunningAndQueuedRuns_ButNotGates_AndResumeAllQueuesThemAgain()
    {
        var atGate = await _h.StartAndRunToPlanApprovalAsync("FEAT-001");
        var queued = await _h.Engine.StartRunAsync("BUG-001", "tester");
        var blocker = BlockAgent(AgentCatalog.Intake, firstCallOnly: true);
        var running = await _h.Engine.StartRunAsync("FEAT-002", "tester");
        var executing = _h.Engine.ExecuteAsync(running);
        await blocker.Started.Task.WaitAsync(Wait);

        Assert.Equal(2, await _h.Engine.StopAllAsync("lead"));
        await executing.WaitAsync(Wait);

        Assert.True((await _h.GetRunAsync(queued)).IsPaused);
        Assert.True((await _h.GetRunAsync(running)).IsPaused);
        Assert.False((await _h.GetRunAsync(atGate)).IsPaused);
        Assert.Equal(0, await _h.Engine.StopAllAsync("lead"));

        _h.Queue.Enqueued.Clear();
        Assert.Equal(2, await _h.Engine.ResumeAllPausedAsync("lead"));
        Assert.Equal(new HashSet<Guid> { queued, running }, _h.Queue.Enqueued.ToHashSet());
        Assert.False((await _h.GetRunAsync(queued)).IsPaused);
    }

    [Fact]
    public async Task Restart_ByDefault_PausesInterruptedAndQueuedRuns_InsteadOfStartingThem()
    {
        using var cts = new CancellationTokenSource();
        var blocker = BlockAgent(AgentCatalog.Planner, firstCallOnly: true);
        var interrupted = await _h.Engine.StartRunAsync("FEAT-001", "tester");
        var executing = _h.Engine.ExecuteAsync(interrupted, cts.Token);
        await blocker.Started.Task.WaitAsync(Wait);
        await cts.CancelAsync(); // the dashboard is shutting down (Ctrl+C)
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executing);
        Assert.True((await _h.GetRunAsync(interrupted)).IsExecuting);

        var queued = await _h.Engine.StartRunAsync("BUG-001", "tester"); // never started
        var atGate = await _h.StartAndRunToPlanApprovalAsync("FEAT-002");
        _h.Queue.Enqueued.Clear();

        // What the worker does on start-up.
        Assert.Equal(2, await _h.Engine.RecoverInterruptedRunsAsync());

        Assert.Empty(_h.Queue.Enqueued);
        foreach (var id in new[] { interrupted, queued })
        {
            var run = await _h.GetRunAsync(id);
            Assert.True(run.IsPaused);
            Assert.False(run.IsExecuting);
            Assert.Equal("system", run.PausedBy);
            Assert.Contains("factory restarted", run.PauseReason, StringComparison.Ordinal);
            Assert.Contains(run.Steps, s => s.Outcome == StepOutcome.Paused);
            Assert.DoesNotContain(run.Steps, s => s.Outcome == StepOutcome.Recovered);
        }

        Assert.Equal(WorkflowStage.Planning, (await _h.GetRunAsync(interrupted)).Stage);
        Assert.False((await _h.GetRunAsync(atGate)).IsPaused);

        // A second restart finds nothing new to pause.
        Assert.Equal(0, await _h.Engine.RecoverInterruptedRunsAsync());

        // Resume picks up at the checkpoint: Intake is not run again.
        await _h.Engine.ResumeAsync(interrupted, "lead");
        await _h.Engine.ExecuteAsync(interrupted);
        var resumed = await _h.GetRunAsync(interrupted);
        Assert.Equal(WorkflowStage.AwaitingPlanApproval, resumed.Stage);
        Assert.Equal(1, _h.Agents.Calls.Count(c => c.AgentName == AgentCatalog.Intake && c.ItemId == "FEAT-001"));
    }

    [Fact]
    public async Task Restart_WithAutoResume_StillLeavesRunsThatAPersonStoppedPaused()
    {
        using var h = new EngineHarness(options: new FactoryOptions { AutoResumeInterruptedRuns = true });
        var stopped = await h.Engine.StartRunAsync("FEAT-001", "tester");
        await h.Engine.StopAsync(stopped, "lead");
        var queued = await h.Engine.StartRunAsync("BUG-001", "tester");
        h.Queue.Enqueued.Clear();

        Assert.Equal(1, await h.Engine.RecoverInterruptedRunsAsync());

        Assert.Equal([queued], h.Queue.Enqueued);
        Assert.True((await h.GetRunAsync(stopped)).IsPaused);
        Assert.False((await h.GetRunAsync(queued)).IsPaused);
    }

    [Fact]
    public async Task ResumeFromStep_ClearsThePause()
    {
        var id = await _h.Engine.StartRunAsync("FEAT-001", "tester");
        await _h.Engine.StopAsync(id, "lead");

        var run = await _h.Engine.ResumeFromStepAsync(id, WorkflowStage.Intake, "lead");

        Assert.False(run.IsPaused);
        Assert.Null(run.PausedBy);
        Assert.False((await _h.GetRunAsync(id)).IsPaused);
    }

    private Blocker BlockAgent(string agent, bool firstCallOnly)
    {
        var blocker = new Blocker();
        var calls = 0;
        _h.Agents.Override = async (inv, ct) =>
        {
            if (inv.AgentName != agent || (firstCallOnly && Interlocked.Increment(ref calls) > 1))
            {
                return null;
            }

            blocker.Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                blocker.Cancelled = true;
                throw;
            }

            return null;
        };
        return blocker;
    }

    private sealed class Blocker
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Cancelled { get; set; }
    }
}
