using System.Diagnostics;
using Factory.Contracts.Artifacts;
using Factory.Contracts.Intake;
using Factory.Contracts.Validation;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Projects;
using Factory.Orchestrator.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Factory.Orchestrator.Memory;

/// <summary>Turns a human PR decision into long-term memory.</summary>
public interface IMemoryCurator
{
    /// <summary>Runs the curator agent for one queued curation and indexes the result. Safe to call again after a failure.</summary>
    Task<CurationStatus> CurateAsync(Guid curationId, CancellationToken cancellationToken);
}

/// <summary>
/// Post-approval indexing. Only runs for curations queued by a human PR decision, so unverified or broken code never
/// enters long-term memory: Approved -> one point in factory_completed_runs plus lessons; Rejected -> lessons only
/// (the human's feedback is always one of them). Rule suggestions are stored for review in the dashboard and never
/// written to CLAUDE.md or .claude/rules/.
/// </summary>
public sealed partial class MemoryCurator : IMemoryCurator
{
    private readonly IDbContextFactory<FactoryDbContext> _dbFactory;
    private readonly IAgentRunner _agents;
    private readonly IArtifactSchemaValidator _validator;
    private readonly IArtifactStore _artifacts;
    private readonly IEmbeddingService _embedder;
    private readonly IMemoryStore _store;
    private readonly IRunNotifier _notifier;
    private readonly TimeProvider _time;
    private readonly ILogger<MemoryCurator> _logger;
    private readonly IIntakeProvider? _intake;
    private readonly IProjectContextProvider _projects;

    public MemoryCurator(
        IDbContextFactory<FactoryDbContext> dbFactory,
        IAgentRunner agents,
        IArtifactSchemaValidator validator,
        IArtifactStore artifacts,
        IEmbeddingService embedder,
        IMemoryStore store,
        IRunNotifier notifier,
        FactoryPaths paths,
        TimeProvider? time = null,
        ILogger<MemoryCurator>? logger = null,
        IIntakeProvider? intake = null,
        IProjectContextProvider? projects = null)
    {
        _dbFactory = dbFactory;
        _agents = agents;
        _validator = validator;
        _artifacts = artifacts;
        _embedder = embedder;
        _store = store;
        _notifier = notifier;
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger<MemoryCurator>.Instance;
        _intake = intake;
        _projects = projects ?? new FixedProjectContextProvider(paths, intake ?? NullIntakeProvider.Instance);
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    public async Task<CurationStatus> CurateAsync(Guid curationId, CancellationToken cancellationToken)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var curation = await db.MemoryCurations.FirstOrDefaultAsync(c => c.Id == curationId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Curation {curationId:D} was not found.");
        if (curation.Status == CurationStatus.Succeeded)
        {
            return curation.Status;
        }

        curation.Status = CurationStatus.Running;
        curation.Attempts++;
        curation.StartedUtc = UtcNow;
        curation.Error = null;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _notifier.Notify(curation.RunId);

        var run = await db.Runs.AsNoTracking()
            .Include(r => r.Steps.OrderBy(s => s.Sequence))
            .FirstAsync(r => r.Id == curation.RunId, cancellationToken).ConfigureAwait(false);

        var ctx = await _projects.ForProjectAsync(run.ProjectId, cancellationToken).ConfigureAwait(false);
        var prompt = PromptBuilder.Curator(run, curation, HumanDecisions(run), ctx.Paths);
        curation.PromptText = prompt;
        var clock = Stopwatch.StartNew();
        var result = await _agents.RunAsync(
            new AgentInvocation(run.Id, run.ItemId, run.Stage, AgentCatalog.Curator, ArtifactKind.CuratedMemory, prompt, curation.Attempts) { Paths = ctx.Paths },
            cancellationToken).ConfigureAwait(false);
        curation.DurationMs = (long)(result.Duration > TimeSpan.Zero ? result.Duration : clock.Elapsed).TotalMilliseconds;
        curation.InputTokens += result.Usage.InputTokens;
        curation.OutputTokens += result.Usage.OutputTokens;
        curation.CostUsd = result.Usage.CostUsd is null ? curation.CostUsd : (curation.CostUsd ?? 0) + result.Usage.CostUsd;

        if (!result.Succeeded || result.OutputJson is null)
        {
            curation.RawOutput = result.RawOutput;
            var detail = result.ValidationErrors.Count > 0 ? " " + string.Join("; ", result.ValidationErrors.Take(5)) : "";
            return await FailAsync(db, curation, $"The curator agent did not return a valid 06_curated_memory.json: {result.Error}{detail}", cancellationToken)
                .ConfigureAwait(false);
        }

        // The orchestrator, not the agent, decides which run and which human decision this record is about.
        var record = FactoryJson.Deserialize<CuratedMemoryRecord>(result.OutputJson) with
        {
            RunId = run.Id.ToString("D"),
            ItemId = run.ItemId,
            Outcome = curation.Outcome,
        };
        record = EnsureHumanFeedbackLesson(record, curation);
        var json = FactoryJson.Serialize(record);
        var check = _validator.Validate(ArtifactKind.CuratedMemory, json);
        if (!check.IsValid)
        {
            return await FailAsync(db, curation, "Curated memory does not match the schema: " + check, cancellationToken).ConfigureAwait(false);
        }

        curation.CuratedJson = json;
        curation.RawOutput = null;
        try
        {
            var (runs, lessons) = await IndexAsync(run, ctx, curation, record, cancellationToken).ConfigureAwait(false);
            curation.IndexedRuns = runs;
            curation.IndexedLessons = lessons;
            curation.EmbeddingModel = _embedder.ModelId;
        }
        catch (Exception ex) when (ex is MemoryStoreException or EmbeddingException or HttpRequestException)
        {
            LogIndexingFailed(_logger, run.Id, ex);
            return await FailAsync(db, curation, $"Curated, but indexing into memory failed: {ex.Message}", cancellationToken).ConfigureAwait(false);
        }

        await _artifacts.WriteAsync(run.Id, ArtifactKind.CuratedMemory, json, cancellationToken).ConfigureAwait(false);
        await _artifacts.WriteFileAsync(run.Id, ArtifactFiles.CurationFileName(curation.Outcome, curation.Sequence), json, cancellationToken)
            .ConfigureAwait(false);

        var hasSuggestions = await db.RuleSuggestions.AnyAsync(s => s.CurationId == curation.Id, cancellationToken).ConfigureAwait(false);
        if (!hasSuggestions)
        {
            foreach (var suggestion in record.RuleSuggestions)
            {
                db.RuleSuggestions.Add(new RuleSuggestionRecord
                {
                    Id = Guid.NewGuid(),
                    CurationId = curation.Id,
                    RunId = run.Id,
                    ItemId = run.ItemId,
                    TargetFile = suggestion.TargetFile,
                    Bullet = suggestion.Bullet,
                    Rationale = suggestion.Rationale,
                    CreatedUtc = UtcNow,
                });
            }
        }

        curation.Status = CurationStatus.Succeeded;
        curation.CompletedUtc = UtcNow;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        LogCurated(_logger, run.Id, curation.Outcome, curation.IndexedRuns, curation.IndexedLessons, record.RuleSuggestions.Count);
        _notifier.Notify(run.Id);
        return curation.Status;
    }

    /// <summary>Embeds and upserts. Approved: the run plus its lessons. Rejected: lessons only.</summary>
    private async Task<(int Runs, int Lessons)> IndexAsync(WorkflowRun run, ProjectContext ctx, MemoryCuration curation, CuratedMemoryRecord record,
        CancellationToken ct)
    {
        var runs = 0;
        if (curation.Outcome == CurationOutcome.Approved)
        {
            var plan = TryParse<PlanArtifact>(run.PlanJson);
            var intake = TryParse<IntakeArtifact>(run.IntakeJson);
            var memory = new CompletedRunMemory
            {
                RunId = run.Id.ToString("D"),
                ProjectKey = ctx.Project?.Key,
                ItemId = run.ItemId,
                Title = record.Title,
                Summary = record.Summary,
                RequestText = await RequestTextAsync(run, ctx.Project is null ? _intake : ctx.Intake, intake, ct).ConfigureAwait(false),
                Rationale = record.Rationale,
                PlanSummary = plan?.Summary ?? "",
                ModifiedFiles = record.ModifiedFiles,
                ArchitecturePatterns = record.ArchitecturePatterns,
                StackTags = record.StackTags,
                ReviewCycles = run.ReviewCycles,
                ApprovedBy = curation.RequestedBy,
                CompletedUtc = DateTime.SpecifyKind(run.CompletedUtc ?? UtcNow, DateTimeKind.Utc),
                EmbeddingModel = _embedder.ModelId,
            };
            var vectors = new Dictionary<string, float[]>(StringComparer.Ordinal)
            {
                [MemoryVectors.Request] = await _embedder.EmbedAsync(
                    string.IsNullOrWhiteSpace(memory.RequestText) ? memory.Title : memory.RequestText, EmbeddingPurpose.Document, ct).ConfigureAwait(false),
                [MemoryVectors.Content] = await _embedder.EmbedAsync(memory.EmbeddedText(), EmbeddingPurpose.Document, ct).ConfigureAwait(false),
            };
            await _store.UpsertAsync(MemoryCollection.CompletedRuns, [new MemoryPoint(run.Id, vectors, MemoryPayload.From(memory))], ct).ConfigureAwait(false);
            runs = 1;
        }

        var points = new List<MemoryPoint>();
        for (var i = 0; i < record.LessonsLearned.Count; i++)
        {
            var lesson = record.LessonsLearned[i];
            var id = MemoryIds.ForLesson(curation.Id, i);
            var memory = new LessonMemory
            {
                LessonId = id.ToString("D"),
                RunId = run.Id.ToString("D"),
                ProjectKey = ctx.Project?.Key,
                ItemId = run.ItemId,
                Outcome = curation.Outcome,
                Category = lesson.Category,
                Title = lesson.Title,
                Problem = lesson.Problem,
                Resolution = lesson.Resolution,
                Recurring = lesson.Recurring,
                RuleIds = lesson.RuleIds,
                StackTags = record.StackTags,
                RecordedUtc = UtcNow,
                EmbeddingModel = _embedder.ModelId,
            };
            var vector = await _embedder.EmbedAsync(memory.EmbeddedText(), EmbeddingPurpose.Document, ct).ConfigureAwait(false);
            points.Add(new MemoryPoint(id, vector, MemoryPayload.From(memory)));
        }

        await _store.UpsertAsync(MemoryCollection.LessonsLearned, points, ct).ConfigureAwait(false);
        return (runs, points.Count);
    }

    /// <summary>
    /// The ticket as it was asked, embedded the same way pre-flight recall embeds a new ticket, so the same request
    /// scores near 1.0. Falls back to the intake agent's normalised text when the item is gone from the source.
    /// </summary>
    private static async Task<string> RequestTextAsync(WorkflowRun run, IIntakeProvider? source, IntakeArtifact? intake, CancellationToken ct)
    {
        if (source is not null)
        {
            try
            {
                if (await source.GetItemAsync(run.ItemId, ct).ConfigureAwait(false) is { } item)
                {
                    return MemoryQueries.ForIntake(item);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or KeyNotFoundException)
            {
                // Fall through to the intake artifact.
            }
        }

        return intake is null ? run.ItemTitle : MemoryQueries.ForPlanning(intake);
    }

    /// <summary>A rejected PR always teaches at least the reviewer's own words.</summary>
    internal static CuratedMemoryRecord EnsureHumanFeedbackLesson(CuratedMemoryRecord record, MemoryCuration curation)
    {
        if (curation.Outcome != CurationOutcome.Rejected || string.IsNullOrWhiteSpace(curation.HumanComment)
            || record.LessonsLearned.Any(l => l.Category == LessonCategory.HumanFeedback))
        {
            return record;
        }

        return record with
        {
            LessonsLearned = [CuratedMemoryBuilder.HumanFeedbackLesson(curation.HumanComment), .. record.LessonsLearned.Take(9)],
        };
    }

    /// <summary>Every human approval and rejection (plan and PR), oldest first, for the curator prompt.</summary>
    internal static IReadOnlyList<string> HumanDecisions(WorkflowRun run) =>
        run.Steps
            .Where(s => s.Outcome is StepOutcome.Approved or StepOutcome.Rejected)
            .OrderBy(s => s.Sequence)
            .Select(s => $"{s.StartedUtc:yyyy-MM-dd HH:mm} UTC, {s.Actor}, {s.Outcome}: {s.Message}")
            .ToList();

    private async Task<CurationStatus> FailAsync(FactoryDbContext db, MemoryCuration curation, string error, CancellationToken ct)
    {
        curation.Status = CurationStatus.Failed;
        curation.Error = error.Length <= 4000 ? error : error[..4000];
        curation.CompletedUtc = UtcNow;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        LogCurationFailed(_logger, curation.RunId, curation.Id, error);
        _notifier.Notify(curation.RunId);
        return curation.Status;
    }

    private static T? TryParse<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return FactoryJson.Deserialize<T>(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Curated run {RunId} ({Outcome}): {Runs} run(s), {Lessons} lesson(s), {Suggestions} rule suggestion(s)")]
    private static partial void LogCurated(ILogger logger, Guid runId, CurationOutcome outcome, int runs, int lessons, int suggestions);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Curation {CurationId} for run {RunId} failed: {Error}")]
    private static partial void LogCurationFailed(ILogger logger, Guid runId, Guid curationId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Indexing curated memory for run {RunId} failed")]
    private static partial void LogIndexingFailed(ILogger logger, Guid runId, Exception exception);
}
