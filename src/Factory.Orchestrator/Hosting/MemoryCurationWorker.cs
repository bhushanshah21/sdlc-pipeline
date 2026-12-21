using Factory.Orchestrator.Memory;
using Factory.Orchestrator.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Factory.Orchestrator.Hosting;

/// <summary>Runs the Memory Curator for each human PR decision, one at a time. On start it re-queues unfinished curations.</summary>
public sealed partial class MemoryCurationWorker(
    IMemoryCurator curator,
    IMemoryCurationQueue queue,
    IDbContextFactory<FactoryDbContext> dbFactory,
    ILogger<MemoryCurationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var recovered = await RecoverAsync(dbFactory, queue, stoppingToken).ConfigureAwait(false);
            if (recovered > 0)
            {
                LogRecovered(logger, recovered);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogRecoveryFailed(logger, ex);
        }

        await foreach (var curationId in queue.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await curator.CurateAsync(curationId, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return; // Left Running; re-queued on next start.
            }
            catch (Exception ex)
            {
                LogCurationCrashed(logger, curationId, ex);
            }
        }
    }

    /// <summary>Queues every Pending curation, and every Running one (interrupted by a restart).</summary>
    public static async Task<int> RecoverAsync(IDbContextFactory<FactoryDbContext> dbFactory, IMemoryCurationQueue queue, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var ids = await db.MemoryCurations.AsNoTracking()
            .Where(c => c.Status == CurationStatus.Pending || c.Status == CurationStatus.Running)
            .OrderBy(c => c.CreatedUtc)
            .Select(c => c.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var id in ids)
        {
            queue.Enqueue(id);
        }

        return ids.Count;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Re-queued {Count} unfinished memory curation(s)")]
    private static partial void LogRecovered(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not re-queue unfinished memory curations; is the database reachable?")]
    private static partial void LogRecoveryFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Memory curation {CurationId} stopped with an unhandled error")]
    private static partial void LogCurationCrashed(ILogger logger, Guid curationId, Exception exception);
}
