using Factory.Contracts.Artifacts;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Memory;

public sealed record MemorySearchResult(
    IReadOnlyList<ScoredMemory<CompletedRunMemory>> Runs,
    IReadOnlyList<ScoredMemory<LessonMemory>> Lessons,
    string? Error);

/// <summary>Backs the dashboard's Memory &amp; Lessons Learned page: search, curation status and rule-suggestion review.</summary>
public sealed class MemoryExplorer(
    IEmbeddingService embedder,
    IMemoryStore store,
    IDbContextFactory<FactoryDbContext> dbFactory,
    IMemoryCurationQueue queue,
    IRunNotifier notifier,
    IOptions<FactoryOptions> options,
    TimeProvider time)
{
    public MemoryOptions Options => options.Value.Memory;

    public string StoreDescription => store.Description;

    public string EmbeddingModel => embedder.ModelId;

    public Task<MemoryStoreHealth> CheckHealthAsync(CancellationToken cancellationToken = default) => store.CheckHealthAsync(cancellationToken);

    /// <summary>Similarity search across both collections; with an empty query, lists what is stored.</summary>
    public async Task<MemorySearchResult> SearchAsync(string? query, int limit = 10, CancellationToken cancellationToken = default) =>
        await SearchAsync(query, null, limit, cancellationToken).ConfigureAwait(false);

    /// <summary>Same, limited to the memories of one project (<paramref name="projectKey"/> null: every project).</summary>
    public async Task<MemorySearchResult> SearchAsync(string? query, string? projectKey, int limit = 10, CancellationToken cancellationToken = default)
    {
        var filter = projectKey is null ? null : new MemoryFilter(projectKey);
        try
        {
            IReadOnlyList<MemoryHit> runs, lessons;
            if (string.IsNullOrWhiteSpace(query))
            {
                runs = await store.ListAsync(MemoryCollection.CompletedRuns, limit, filter, cancellationToken).ConfigureAwait(false);
                lessons = await store.ListAsync(MemoryCollection.LessonsLearned, limit, filter, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var vector = await embedder.EmbedAsync(query, EmbeddingPurpose.Query, cancellationToken).ConfigureAwait(false);
                runs = await store.SearchAsync(MemoryCollection.CompletedRuns, MemoryVectors.Content, vector, limit, filter, cancellationToken).ConfigureAwait(false);
                lessons = await store.SearchAsync(MemoryCollection.LessonsLearned, MemoryVectors.Content, vector, limit, filter, cancellationToken)
                    .ConfigureAwait(false);
            }

            var runList = MemoryPayload.Read<CompletedRunMemory>(runs);
            var lessonList = MemoryPayload.Read<LessonMemory>(lessons);
            if (string.IsNullOrWhiteSpace(query))
            {
                runList = runList.OrderByDescending(r => r.Memory.CompletedUtc).ToList();
                lessonList = lessonList.OrderByDescending(l => l.Memory.RecordedUtc).ToList();
            }

            return new MemorySearchResult(runList, lessonList, null);
        }
        catch (Exception ex) when (ex is MemoryStoreException or EmbeddingException or HttpRequestException)
        {
            return new MemorySearchResult([], [], ex.Message);
        }
    }

    public async Task<IReadOnlyList<RuleSuggestionRecord>> GetRuleSuggestionsAsync(RuleSuggestionStatus? status = null, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.RuleSuggestions.AsNoTracking();
        if (status is not null)
        {
            query = query.Where(s => s.Status == status);
        }

        return await query.OrderByDescending(s => s.CreatedUtc).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records a human decision on a rule suggestion. Accepting does not edit CLAUDE.md or .claude/rules/; an engineer
    /// adds the bullet in a normal, reviewed change.
    /// </summary>
    public async Task DecideRuleSuggestionAsync(Guid suggestionId, bool accept, string actor, string? note = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var suggestion = await db.RuleSuggestions.FirstOrDefaultAsync(s => s.Id == suggestionId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Rule suggestion {suggestionId:D} was not found.");
        suggestion.Status = accept ? RuleSuggestionStatus.Accepted : RuleSuggestionStatus.Dismissed;
        suggestion.DecidedBy = actor.Length <= 128 ? actor : actor[..128];
        suggestion.DecidedUtc = time.GetUtcNow().UtcDateTime;
        suggestion.DecisionNote = string.IsNullOrWhiteSpace(note) ? null : note.Length <= 1000 ? note : note[..1000];
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        notifier.Notify(suggestion.RunId);
    }

    public async Task<IReadOnlyList<MemoryCuration>> GetCurationsAsync(Guid? runId = null, int take = 50, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.MemoryCurations.AsNoTracking().Include(c => c.RuleSuggestions).AsQueryable();
        if (runId is not null)
        {
            query = query.Where(c => c.RunId == runId);
        }

        return await query.OrderByDescending(c => c.CreatedUtc).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Puts a failed curation back in the queue (e.g. after starting the qdrant container).</summary>
    public async Task RetryCurationAsync(Guid curationId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var curation = await db.MemoryCurations.FirstOrDefaultAsync(c => c.Id == curationId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Curation {curationId:D} was not found.");
        if (curation.Status != CurationStatus.Failed)
        {
            throw new InvalidOperationException($"Only failed curations can be retried (this one is {curation.Status}).");
        }

        curation.Status = CurationStatus.Pending;
        curation.Error = null;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        queue.Enqueue(curation.Id);
        notifier.Notify(curation.RunId);
    }

    public static CuratedMemoryRecord? ParseCurated(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return FactoryJson.Deserialize<CuratedMemoryRecord>(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
