using Factory.Contracts.Workflow;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Hosting;
using Factory.Orchestrator.Workflow;
using Factory.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Factory.Tests.Hosting;

/// <summary>What the background worker does with interrupted runs when the factory starts again.</summary>
public sealed class WorkflowWorkerRestartTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnStart_InterruptedRunsArePaused_UnlessAutoResumeIsOn(bool autoResume)
    {
        var options = new FactoryOptions { AutoResumeInterruptedRuns = autoResume };
        using var h = new EngineHarness(options: options);
        var id = await h.Engine.StartRunAsync("FEAT-001", "tester");
        await using (var db = h.Db.CreateDbContext())
        {
            // As the database looks after Ctrl+C in the middle of Intake.
            var run = db.Runs.Single(r => r.Id == id);
            run.IsExecuting = true;
            await db.SaveChangesAsync();
        }

        h.Queue.Enqueued.Clear();
        using var worker = new WorkflowWorker(h.Engine, new ChannelRunQueue(), Options.Create(options), NullLogger<WorkflowWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        var after = await WaitAsync(h, id, r => !r.IsExecuting);
        await worker.StopAsync(CancellationToken.None);

        Assert.Empty(h.Agents.Calls);
        Assert.Equal(WorkflowStage.Intake, after.Stage);
        Assert.Equal(!autoResume, after.IsPaused);
        Assert.Equal(autoResume ? [id] : [], h.Queue.Enqueued);
    }

    private static async Task<Orchestrator.Persistence.WorkflowRun> WaitAsync(EngineHarness h, Guid id,
        Func<Orchestrator.Persistence.WorkflowRun, bool> done)
    {
        for (var i = 0; i < 200; i++)
        {
            var run = await h.GetRunAsync(id);
            if (done(run))
            {
                return run;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("The worker did not recover the run.");
    }
}
