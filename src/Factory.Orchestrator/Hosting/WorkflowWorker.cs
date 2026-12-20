using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Workflow;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Hosting;

/// <summary>Drains the run queue in the background. On start it re-queues runs interrupted by a restart.</summary>
public sealed partial class WorkflowWorker(
    IWorkflowEngine engine,
    IRunQueue queue,
    IOptions<FactoryOptions> options,
    ILogger<WorkflowWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var recovered = await engine.RecoverInterruptedRunsAsync(stoppingToken).ConfigureAwait(false);
            if (recovered > 0)
            {
                LogRecovered(logger, recovered);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogRecoveryFailed(logger, ex);
        }

        using var slots = new SemaphoreSlim(Math.Max(1, options.Value.MaxConcurrentRuns));
        var running = new List<Task>();
        await foreach (var runId in queue.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            await slots.WaitAsync(stoppingToken).ConfigureAwait(false);
            running.RemoveAll(t => t.IsCompleted);
            running.Add(Task.Run(async () =>
            {
                try
                {
                    await engine.ExecuteAsync(runId, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // Shutting down; the run resumes from its checkpoint on next start.
                }
                catch (Exception ex)
                {
                    LogRunFailed(logger, runId, ex);
                }
                finally
                {
                    slots.Release();
                }
            }, CancellationToken.None));
        }

        await Task.WhenAll(running).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Recovered {Count} interrupted run(s) from their last checkpoint")]
    private static partial void LogRecovered(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not recover interrupted runs; is the database reachable?")]
    private static partial void LogRecoveryFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Run {RunId} stopped with an unhandled error")]
    private static partial void LogRunFailed(ILogger logger, Guid runId, Exception exception);
}
