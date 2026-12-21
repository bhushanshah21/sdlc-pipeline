using System.Text.Json;
using Factory.Contracts.Artifacts;
using Factory.Orchestrator.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Memory;

/// <summary>Pre-flight recall: what episodic memory knows that is relevant to a new run.</summary>
public interface IMemoryRecall
{
    /// <summary>
    /// Returns the top similar completed runs and lessons for <paramref name="queryText"/>, or null when memory is
    /// turned off. Never throws for an unreachable store or embedder: the context then says memoryAvailable=false.
    /// </summary>
    Task<MemoryContextArtifact?> RecallAsync(Guid runId, string itemId, MemoryRecallStage stage, string queryText, CancellationToken cancellationToken);

    /// <summary>Recall limited to <paramref name="scope"/>: the run's project, plus shared lessons when it allows them.</summary>
    Task<MemoryContextArtifact?> RecallAsync(Guid runId, string itemId, MemoryRecallStage stage, string queryText, MemoryScope scope,
        CancellationToken cancellationToken) =>
        RecallAsync(runId, itemId, stage, queryText, cancellationToken);
}

public sealed partial class MemoryRecallService : IMemoryRecall
{
    private readonly IEmbeddingService _embedder;
    private readonly IMemoryStore _store;
    private readonly MemoryOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<MemoryRecallService> _logger;

    public MemoryRecallService(IEmbeddingService embedder, IMemoryStore store, IOptions<FactoryOptions> options,
        TimeProvider? time = null, ILogger<MemoryRecallService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _embedder = embedder;
        _store = store;
        _options = options.Value.Memory;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger<MemoryRecallService>.Instance;
    }

    public Task<MemoryContextArtifact?> RecallAsync(Guid runId, string itemId, MemoryRecallStage stage, string queryText,
        CancellationToken cancellationToken) =>
        RecallAsync(runId, itemId, stage, queryText, MemoryScope.Unscoped, cancellationToken);

    public async Task<MemoryContextArtifact?> RecallAsync(Guid runId, string itemId, MemoryRecallStage stage, string queryText, MemoryScope scope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!_options.Enabled)
        {
            return null;
        }

        var context = new MemoryContextArtifact
        {
            RunId = runId.ToString("D"),
            ItemId = itemId,
            RecalledAtStage = stage,
            GeneratedUtc = _time.GetUtcNow().UtcDateTime,
            QueryText = queryText,
            MemoryAvailable = false,
            EmbeddingModel = _embedder.ModelId,
            DuplicateThreshold = _options.DuplicateThreshold,
            PotentialDuplicate = false,
        };

        try
        {
            var vector = await _embedder.EmbedAsync(queryText, EmbeddingPurpose.Query, cancellationToken).ConfigureAwait(false);
            var self = runId.ToString("D");

            // Ask for a few extra in case the current run (re-indexed after a rejection) comes back.
            // Runs are matched on what was asked (the request vector), so the same ticket twice scores near 1.0.
            // Completed runs never cross projects; lessons do when they are general (shared categories) and the project allows it.
            var runFilter = ForRuns(scope);
            var lessonFilter = ForLessons(scope, _options);
            var runHits = await _store.SearchAsync(MemoryCollection.CompletedRuns, MemoryVectors.Request, vector, _options.RecallTopRuns + 2, runFilter,
                cancellationToken).ConfigureAwait(false);
            var lessonHits = await _store.SearchAsync(MemoryCollection.LessonsLearned, MemoryVectors.Content, vector, _options.RecallTopLessons + 2,
                lessonFilter, cancellationToken).ConfigureAwait(false);

            var runs = MemoryPayload.Read<CompletedRunMemory>(runHits)
                .Where(r => !string.Equals(r.Memory.RunId, self, StringComparison.OrdinalIgnoreCase) && r.Score >= _options.MinRelevanceScore)
                .OrderByDescending(r => r.Score)
                .Take(Math.Max(0, _options.RecallTopRuns))
                .Select(r => ToRecalled(r, _options.DuplicateThreshold))
                .ToList();
            var lessons = MemoryPayload.Read<LessonMemory>(lessonHits)
                .Where(l => !string.Equals(l.Memory.RunId, self, StringComparison.OrdinalIgnoreCase) && l.Score >= _options.MinRelevanceScore)
                .OrderByDescending(l => l.Score)
                .Take(Math.Max(0, _options.RecallTopLessons))
                .Select(ToRecalled)
                .ToList();

            var duplicates = runs.Where(r => r.IsPotentialDuplicate).ToList();
            return context with
            {
                MemoryAvailable = true,
                PotentialDuplicate = duplicates.Count > 0,
                SimilarRuns = runs,
                Lessons = lessons,
                Notes = Describe(runs, lessons.Count, duplicates),
            };
        }
        catch (Exception ex) when (ex is MemoryStoreException or EmbeddingException or HttpRequestException or JsonException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            LogRecallFailed(_logger, runId, stage, ex);
            return context with { Notes = $"Memory recall skipped: {ex.Message}" };
        }
    }

    internal static MemoryFilter? ForRuns(MemoryScope scope) => scope.ProjectKey is null ? null : new MemoryFilter(scope.ProjectKey);

    internal static MemoryFilter? ForLessons(MemoryScope scope, MemoryOptions options) =>
        scope.ProjectKey is null
            ? null
            : new MemoryFilter(scope.ProjectKey, scope.IncludeSharedLessons ? options.SharedLessonCategories : null);

    /// <remarks>The duplicate flag uses the same rounded score that is shown, so 0.85 on screen is never flagged.</remarks>
    internal static RecalledRun ToRecalled(ScoredMemory<CompletedRunMemory> hit, double threshold) => new()
    {
        RunId = hit.Memory.RunId,
        ItemId = hit.Memory.ItemId,
        Title = hit.Memory.Title,
        Summary = hit.Memory.Summary,
        Score = Round(hit.Score),
        IsPotentialDuplicate = DuplicateDetector.IsPotentialDuplicate(Round(hit.Score), threshold),
        ModifiedFiles = hit.Memory.ModifiedFiles,
        ArchitecturePatterns = hit.Memory.ArchitecturePatterns,
        StackTags = hit.Memory.StackTags.Distinct().ToList(),
        CompletedUtc = DateTime.SpecifyKind(hit.Memory.CompletedUtc, DateTimeKind.Utc),
    };

    private static RecalledLesson ToRecalled(ScoredMemory<LessonMemory> hit) => new()
    {
        LessonId = hit.Memory.LessonId,
        RunId = hit.Memory.RunId,
        ItemId = hit.Memory.ItemId,
        Category = hit.Memory.Category,
        Title = hit.Memory.Title,
        Problem = hit.Memory.Problem,
        Resolution = hit.Memory.Resolution,
        Score = Round(hit.Score),
        StackTags = hit.Memory.StackTags.Distinct().ToList(),
    };

    /// <summary>Scores are clamped to the schema's [-1, 1] (float rounding can give 1.0000001).</summary>
    private static double Round(double score) => Math.Clamp(Math.Round(score, 4), -1, 1);

    private static string Describe(IReadOnlyList<RecalledRun> runs, int lessons, IReadOnlyList<RecalledRun> duplicates)
    {
        var text = $"{runs.Count} similar completed run(s) and {lessons} lesson(s) recalled.";
        if (runs.Count > 0 && duplicates.Count == 0)
        {
            text += $" Closest: {runs[0].ItemId} (similarity {runs[0].Score:0.00}).";
        }

        return duplicates.Count == 0
            ? text
            : text + " Potential duplicate of " + string.Join(", ", duplicates.Select(d => $"{d.ItemId} (run {d.RunId}, similarity {d.Score:0.00})")) + ".";
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Memory recall for run {RunId} before {Stage} was skipped")]
    private static partial void LogRecallFailed(ILogger logger, Guid runId, MemoryRecallStage stage, Exception exception);
}

public static class MemoryContextMerge
{
    /// <summary>
    /// The Planning refresh searches with the intake summary, which can score an earlier duplicate lower than the raw
    /// ticket did before Intake. A potential duplicate, once flagged, stays flagged so the plan reviewer still sees it.
    /// </summary>
    public static MemoryContextArtifact KeepEarlierDuplicates(MemoryContextArtifact? previous, MemoryContextArtifact next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (previous is null || !next.MemoryAvailable)
        {
            return previous is { PotentialDuplicate: true } && !next.MemoryAvailable
                ? next with { PotentialDuplicate = true, SimilarRuns = previous.SimilarRuns, Notes = $"{next.Notes} Kept from the recall before {previous.RecalledAtStage}: {previous.Notes}" }
                : next;
        }

        var carried = previous.SimilarRuns
            .Where(p => p.IsPotentialDuplicate && !next.SimilarRuns.Any(n => n.RunId == p.RunId && n.IsPotentialDuplicate))
            .ToList();
        if (carried.Count == 0)
        {
            return next;
        }

        var runs = carried.Concat(next.SimilarRuns.Where(n => carried.All(c => c.RunId != n.RunId))).ToList();
        return next with
        {
            PotentialDuplicate = true,
            SimilarRuns = runs.Take(10).ToList(),
            Notes = $"{next.Notes} Potential duplicate flagged before {previous.RecalledAtStage}: " +
                    string.Join(", ", carried.Select(c => $"{c.ItemId} (run {c.RunId}, similarity {c.Score:0.00})")) + ".",
        };
    }
}

/// <summary>Used when memory is turned off: no context, no 00_memory_context.json.</summary>
public sealed class NullMemoryRecall : IMemoryRecall
{
    public Task<MemoryContextArtifact?> RecallAsync(Guid runId, string itemId, MemoryRecallStage stage, string queryText, CancellationToken cancellationToken) =>
        Task.FromResult<MemoryContextArtifact?>(null);
}
