using Factory.Contracts.Workflow;
using Factory.Orchestrator.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Factory.Orchestrator.Workflow;

public sealed record RunSummary(
    Guid Id,
    string ItemId,
    string ItemTitle,
    string? ItemType,
    string? ItemPriority,
    WorkflowStage Stage,
    WorkflowStage? FailedAtStage,
    bool IsExecuting,
    int DevAttempts,
    int ReviewCycles,
    string? LastError,
    DateTime UpdatedUtc,
    Guid? ProjectId = null,
    string? ProjectName = null,
    string? PullRequestUrl = null,
    bool IsPaused = false);

/// <summary>Read-only queries for the dashboard (no tracking).</summary>
public sealed class WorkflowQueries(IDbContextFactory<FactoryDbContext> dbFactory)
{
    public async Task<IReadOnlyList<RunSummary>> GetRunsAsync(int take = 200, CancellationToken cancellationToken = default) =>
        await GetRunsAsync(null, take, cancellationToken).ConfigureAwait(false);

    /// <summary>Latest runs, optionally only those of one project.</summary>
    public async Task<IReadOnlyList<RunSummary>> GetRunsAsync(Guid? projectId, int take = 200, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Runs.AsNoTracking()
            .Where(r => projectId == null || r.ProjectId == projectId)
            .OrderByDescending(r => r.UpdatedUtc)
            .Take(take)
            .Select(r => new RunSummary(r.Id, r.ItemId, r.ItemTitle, r.ItemType, r.ItemPriority, r.Stage, r.FailedAtStage,
                r.IsExecuting, r.DevAttempts, r.ReviewCycles, r.LastError, r.UpdatedUtc, r.ProjectId, r.Project != null ? r.Project.Name : null,
                r.PullRequestUrl, r.IsPaused))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkflowRun?> GetRunAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Runs.AsNoTracking()
            .Include(r => r.Project)
            .Include(r => r.Steps.OrderBy(s => s.Sequence))
            .FirstOrDefaultAsync(r => r.Id == runId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Item ids with a run that is not finished, so the backlog panel can show them as busy.</summary>
    public Task<IReadOnlyDictionary<string, Guid>> GetActiveRunsByItemAsync(CancellationToken cancellationToken = default) =>
        GetActiveRunsByItemAsync(null, cancellationToken);

    /// <summary>Same, for the items of one project (null: runs without a project).</summary>
    public async Task<IReadOnlyDictionary<string, Guid>> GetActiveRunsByItemAsync(Guid? projectId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var active = await db.Runs.AsNoTracking()
            .Where(r => r.ProjectId == projectId && r.Stage != WorkflowStage.Completed && r.Stage != WorkflowStage.Failed)
            .Select(r => new { r.ItemId, r.Id })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return active.GroupBy(a => a.ItemId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
    }
}
