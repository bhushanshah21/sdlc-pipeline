using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Hosting;

/// <summary>Applies pending EF Core migrations at startup when Factory:ApplyMigrationsOnStartup is true.</summary>
public sealed partial class DatabaseMigrator(
    IDbContextFactory<FactoryDbContext> dbFactory,
    IOptions<FactoryOptions> options,
    ILogger<DatabaseMigrator> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.ApplyMigrationsOnStartup)
        {
            return;
        }

        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToList();
            if (pending.Count > 0)
            {
                LogApplying(logger, pending.Count, string.Join(", ", pending));
                await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep the dashboard up so it can show the backlog and a clear database error.
            LogMigrationFailed(logger, ex);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "Applying {Count} EF Core migration(s): {Migrations}")]
    private static partial void LogApplying(ILogger logger, int count, string migrations);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not apply EF Core migrations. Is SQL Server running (docker compose up -d sqlserver)?")]
    private static partial void LogMigrationFailed(ILogger logger, Exception exception);
}
