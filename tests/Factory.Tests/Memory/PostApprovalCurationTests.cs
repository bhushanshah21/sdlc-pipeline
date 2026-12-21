using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Hosting;
using Factory.Orchestrator.Memory;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Workflow;
using Factory.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Factory.Tests.Memory;

/// <summary>Post-approval indexing: what a human PR decision queues, and what the curator stores.</summary>
public sealed class PostApprovalCurationTests : IDisposable
{
    private readonly RecordingCurationQueue _curations = new();
    private readonly EngineHarness _h;
    private readonly InMemoryMemoryStore _store = new();

    public PostApprovalCurationTests() => _h = new EngineHarness(curations: _curations);

    public void Dispose() => _h.Dispose();

    private MemoryCurator Curator(IMemoryStore? store = null) => new(
        _h.Db, _h.Agents, new JsonSchemaArtifactValidator(), new FileArtifactStore(_h.Paths),
        new LocalHashingEmbeddingService(), store ?? _store, new RunNotifier(), _h.Paths);

    private async Task<Guid> RunToPrApprovalAsync()
    {
        var id = await _h.RunPastPlanApprovalAsync();
        Assert.Equal(WorkflowStage.AwaitingPrApproval, (await _h.GetRunAsync(id)).Stage);
        return id;
    }

    private async Task<List<MemoryCuration>> CurationsAsync(Guid runId)
    {
        await using var db = _h.Db.CreateDbContext();
        return await db.MemoryCurations.AsNoTracking().Where(c => c.RunId == runId).OrderBy(c => c.Sequence).ToListAsync();
    }

    [Fact]
    public async Task ApprovingThePr_QueuesAnApprovedCuration_InTheSameSaveAsTheApproval()
    {
        var id = await RunToPrApprovalAsync();

        await _h.Engine.ApproveAsync(id, "lead", "Looks good, ship it");

        var curation = Assert.Single(await CurationsAsync(id));
        Assert.Equal(CurationOutcome.Approved, curation.Outcome);
        Assert.Equal(CurationStatus.Pending, curation.Status);
        Assert.Equal("lead", curation.RequestedBy);
        Assert.Equal("Looks good, ship it", curation.HumanComment);
        Assert.Equal(1, curation.Sequence);
        Assert.Equal([curation.Id], _curations.Enqueued);
        Assert.Equal(WorkflowStage.Completed, (await _h.GetRunAsync(id)).Stage);
    }

    [Fact]
    public async Task RejectingThePrWithFeedback_QueuesARejectedCuration_CarryingTheFeedback()
    {
        var id = await RunToPrApprovalAsync();

        await _h.Engine.RejectAsync(id, "lead", "The filter must default to the user's own region.");

        var curation = Assert.Single(await CurationsAsync(id));
        Assert.Equal(CurationOutcome.Rejected, curation.Outcome);
        Assert.Equal("The filter must default to the user's own region.", curation.HumanComment);
        Assert.Equal([curation.Id], _curations.Enqueued);
        Assert.Equal(WorkflowStage.Developing, (await _h.GetRunAsync(id)).Stage);
    }

    [Fact]
    public async Task PlanDecisions_NeverQueueACuration()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();

        await _h.Engine.RejectAsync(id, "lead", "Split the SQL change out.");
        await _h.Engine.ExecuteAsync(id);
        await _h.Engine.ApproveAsync(id, "lead");

        Assert.Empty(await CurationsAsync(id));
        Assert.Empty(_curations.Enqueued);
    }

    [Fact]
    public async Task RejectThenApprove_QueuesTwoCurations_NumberedInOrder()
    {
        var id = await RunToPrApprovalAsync();
        await _h.Engine.RejectAsync(id, "lead", "Add an accessible label.");
        await _h.Engine.ExecuteAsync(id);
        await _h.Engine.ApproveAsync(id, "lead");

        var curations = await CurationsAsync(id);

        Assert.Equal([(1, CurationOutcome.Rejected), (2, CurationOutcome.Approved)], curations.Select(c => (c.Sequence, c.Outcome)));
        Assert.Equal(2, _curations.Enqueued.Count);
    }

    [Fact]
    public async Task CurationTurnedOff_QueuesNothing()
    {
        using var h = new EngineHarness(curations: _curations);
        var engine = new WorkflowEngine(h.Db, h.Intake, h.Agents, new JsonSchemaArtifactValidator(), new FileArtifactStore(h.Paths), h.Queue,
            new RunNotifier(), h.Paths, options: MemoryTestData.Options(m => m.CurateOnApproval = false), curationQueue: _curations);
        var id = await engine.StartRunAsync("FEAT-001", "t");
        await engine.ExecuteAsync(id);
        await engine.ApproveAsync(id, "lead");
        await engine.ExecuteAsync(id);

        await engine.ApproveAsync(id, "lead");

        Assert.Empty(_curations.Enqueued);
    }

    [Fact]
    public async Task Curator_AfterApproval_IndexesTheRunAndItsLessons_AndStoresRuleSuggestionsForReview()
    {
        var id = await RunToPrApprovalAsync();
        await _h.Engine.ApproveAsync(id, "lead", "ship it");
        var curationId = Assert.Single(_curations.Enqueued);

        var status = await Curator().CurateAsync(curationId, default);

        Assert.Equal(CurationStatus.Succeeded, status);
        var call = _h.Agents.Calls.Last();
        Assert.Equal(AgentCatalog.Curator, call.AgentName);
        Assert.Equal(ArtifactKind.CuratedMemory, call.OutputKind);
        Assert.Contains("Curation outcome: Approved", call.Prompt, StringComparison.Ordinal);
        Assert.Contains("ship it", call.Prompt, StringComparison.Ordinal);
        Assert.Contains("02_plan.json", call.Prompt, StringComparison.Ordinal);

        var run = Assert.Single(MemoryPayload.Read<CompletedRunMemory>(await _store.ListAsync(MemoryCollection.CompletedRuns, 10, default)));
        Assert.Equal(id.ToString("D"), run.Memory.RunId);
        Assert.Equal("lead", run.Memory.ApprovedBy);
        Assert.Equal(1, _store.Count(MemoryCollection.LessonsLearned));

        var curation = Assert.Single(await CurationsAsync(id));
        Assert.Equal((1, 1), (curation.IndexedRuns, curation.IndexedLessons));
        Assert.Equal("local-hash-384", curation.EmbeddingModel);
        Assert.True(new JsonSchemaArtifactValidator().Validate(ArtifactKind.CuratedMemory, curation.CuratedJson!).IsValid);
        Assert.True(File.Exists(Path.Combine(_h.Paths.RunDirectory(id), "06_curated_memory.json")));
        Assert.True(File.Exists(Path.Combine(_h.Paths.RunDirectory(id), "06_curated_memory_approved_1.json")));

        await using var db = _h.Db.CreateDbContext();
        var suggestion = await db.RuleSuggestions.SingleAsync();
        Assert.Equal(RuleSuggestionStatus.Pending, suggestion.Status);
        Assert.Equal(".claude/rules/data-access.md", suggestion.TargetFile);
    }

    [Fact]
    public async Task Curator_NeverEditsClaudeMdOrRules()
    {
        Directory.CreateDirectory(Path.Combine(_h.Paths.RepositoryRoot, ".claude", "rules"));
        var rules = Path.Combine(_h.Paths.RepositoryRoot, ".claude", "rules", "data-access.md");
        var claude = Path.Combine(_h.Paths.RepositoryRoot, "CLAUDE.md");
        await File.WriteAllTextAsync(rules, "# rules\n");
        await File.WriteAllTextAsync(claude, "# claude\n");
        var id = await RunToPrApprovalAsync();
        await _h.Engine.ApproveAsync(id, "lead");

        await Curator().CurateAsync(Assert.Single(_curations.Enqueued), default);
        var explorer = new MemoryExplorer(new LocalHashingEmbeddingService(), _store, _h.Db, _curations, new RunNotifier(), MemoryTestData.Options(), TimeProvider.System);
        var suggestion = Assert.Single(await explorer.GetRuleSuggestionsAsync(RuleSuggestionStatus.Pending));
        await explorer.DecideRuleSuggestionAsync(suggestion.Id, accept: true, "lead");

        Assert.Equal("# rules\n", await File.ReadAllTextAsync(rules));
        Assert.Equal("# claude\n", await File.ReadAllTextAsync(claude));
        var decided = Assert.Single(await explorer.GetRuleSuggestionsAsync(RuleSuggestionStatus.Accepted));
        Assert.Equal("lead", decided.DecidedBy);
    }

    [Fact]
    public async Task Curator_AfterRejection_IndexesLessonsOnly_IncludingTheHumanFeedback()
    {
        var id = await RunToPrApprovalAsync();
        await _h.Engine.RejectAsync(id, "lead", "Default the filter to the user's own region.");
        var curationId = Assert.Single(_curations.Enqueued);

        var status = await Curator().CurateAsync(curationId, default);

        Assert.Equal(CurationStatus.Succeeded, status);
        Assert.Equal(0, _store.Count(MemoryCollection.CompletedRuns)); // unverified code never becomes a completed-run memory
        var lessons = MemoryPayload.Read<LessonMemory>(await _store.ListAsync(MemoryCollection.LessonsLearned, 10, default)).Select(l => l.Memory).ToList();
        var feedback = Assert.Single(lessons, l => l.Category == LessonCategory.HumanFeedback);
        Assert.Contains("own region", feedback.Problem, StringComparison.Ordinal);
        Assert.All(lessons, l => Assert.Equal(CurationOutcome.Rejected, l.Outcome));
        var curation = Assert.Single(await CurationsAsync(id));
        Assert.Equal(CurationOutcome.Rejected, FactoryJson.Deserialize<CuratedMemoryRecord>(curation.CuratedJson!).Outcome);
        Assert.Equal(0, curation.IndexedRuns);
    }

    [Fact]
    public async Task Curator_OverridesWhatTheAgentClaimsAboutRunAndOutcome()
    {
        var id = await RunToPrApprovalAsync();
        await _h.Engine.RejectAsync(id, "lead", "No.");
        _h.Agents.Override = (inv, _) => Task.FromResult<AgentRunResult?>(inv.AgentName == AgentCatalog.Curator
            ? FakeAgentRunner.Success(FactoryJson.Serialize(SampleArtifacts.CuratedMemory(Guid.NewGuid(), "OTHER-1", CurationOutcome.Approved)))
            : null);

        await Curator().CurateAsync(Assert.Single(_curations.Enqueued), default);

        var record = FactoryJson.Deserialize<CuratedMemoryRecord>((await CurationsAsync(id)).Single().CuratedJson!);
        Assert.Equal((id.ToString("D"), "FEAT-001", CurationOutcome.Rejected), (record.RunId, record.ItemId, record.Outcome));
        Assert.Equal(0, _store.Count(MemoryCollection.CompletedRuns));
    }

    [Fact]
    public async Task Curator_WhenTheAgentFails_MarksTheCurationFailed_AndStoresNothing()
    {
        var id = await RunToPrApprovalAsync();
        await _h.Engine.ApproveAsync(id, "lead");
        _h.Agents.Override = (inv, _) => Task.FromResult<AgentRunResult?>(inv.AgentName == AgentCatalog.Curator ? FakeAgentRunner.Failure("curator crashed") : null);

        var status = await Curator().CurateAsync(Assert.Single(_curations.Enqueued), default);

        Assert.Equal(CurationStatus.Failed, status);
        var curation = Assert.Single(await CurationsAsync(id));
        Assert.Contains("curator crashed", curation.Error, StringComparison.Ordinal);
        Assert.Equal(0, _store.Count(MemoryCollection.CompletedRuns));
        Assert.Equal(0, _store.Count(MemoryCollection.LessonsLearned));
        Assert.Equal(WorkflowStage.Completed, (await _h.GetRunAsync(id)).Stage); // the run itself is unaffected
    }

    [Fact]
    public async Task Curator_WhenQdrantIsDown_FailsTheCuration_AndRetryAfterwardsSucceeds()
    {
        var id = await RunToPrApprovalAsync();
        await _h.Engine.ApproveAsync(id, "lead");
        var curationId = Assert.Single(_curations.Enqueued);

        var first = await Curator(new UnreachableStore()).CurateAsync(curationId, default);
        var explorer = new MemoryExplorer(new LocalHashingEmbeddingService(), _store, _h.Db, _curations, new RunNotifier(), MemoryTestData.Options(), TimeProvider.System);
        await explorer.RetryCurationAsync(curationId);
        var second = await Curator().CurateAsync(curationId, default);

        Assert.Equal(CurationStatus.Failed, first);
        Assert.Equal(CurationStatus.Succeeded, second);
        Assert.Equal(2, _curations.Enqueued.Count);
        Assert.Equal(1, _store.Count(MemoryCollection.CompletedRuns));
        Assert.Equal(2, (await CurationsAsync(id)).Single().Attempts);
    }

    [Fact]
    public async Task Curator_RunTwice_DoesNotDuplicateMemoriesOrSuggestions()
    {
        var id = await RunToPrApprovalAsync();
        await _h.Engine.ApproveAsync(id, "lead");
        var curationId = Assert.Single(_curations.Enqueued);
        var curator = Curator();

        await curator.CurateAsync(curationId, default);
        await using (var db = _h.Db.CreateDbContext())
        {
            var c = await db.MemoryCurations.SingleAsync();
            c.Status = CurationStatus.Pending; // e.g. a restart re-queued it
            await db.SaveChangesAsync();
        }

        await curator.CurateAsync(curationId, default);

        Assert.Equal(1, _store.Count(MemoryCollection.CompletedRuns));
        Assert.Equal(1, _store.Count(MemoryCollection.LessonsLearned));
        await using var check = _h.Db.CreateDbContext();
        Assert.Equal(1, await check.RuleSuggestions.CountAsync());
    }

    [Fact]
    public async Task Worker_Recovery_RequeuesPendingAndInterruptedCurations_Only()
    {
        var id = await RunToPrApprovalAsync();
        await _h.Engine.RejectAsync(id, "lead", "Fix the label.");
        await _h.Engine.ExecuteAsync(id);
        await _h.Engine.ApproveAsync(id, "lead");
        await Curator().CurateAsync(_curations.Enqueued.First(), default); // the rejection one succeeds
        var recovered = new RecordingCurationQueue();

        var count = await MemoryCurationWorker.RecoverAsync(_h.Db, recovered, default);

        Assert.Equal(1, count);
        Assert.Equal([_curations.Enqueued.Last()], recovered.Enqueued);
    }
}
