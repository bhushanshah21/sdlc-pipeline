using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Memory;
using Factory.Orchestrator.Persistence;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Memory;

/// <summary>Pre-flight recall wired into the engine: 00_memory_context.json before Intake and Planning.</summary>
public sealed class PreFlightRecallTests : IDisposable
{
    private readonly InMemoryMemoryStore _store = new();
    private readonly LocalHashingEmbeddingService _embedder = new();
    private readonly EngineHarness _h;

    public PreFlightRecallTests() =>
        _h = new EngineHarness(recall: new MemoryRecallService(_embedder, _store, MemoryTestData.Options()));

    public void Dispose() => _h.Dispose();

    private async Task RememberAsync(CompletedRunMemory run, params LessonMemory[] lessons)
    {
        await _store.UpsertAsync(MemoryCollection.CompletedRuns,
            [MemoryTestData.RunPoint(Guid.Parse(run.RunId), await _embedder.EmbedAsync(run.RequestText, EmbeddingPurpose.Document, default), run)], default);
        foreach (var lesson in lessons)
        {
            await _store.UpsertAsync(MemoryCollection.LessonsLearned,
                [new MemoryPoint(Guid.Parse(lesson.LessonId), await _embedder.EmbedAsync(lesson.EmbeddedText(), EmbeddingPurpose.Document, default), MemoryPayload.From(lesson))], default);
        }
    }

    [Fact]
    public async Task BeforeIntakeAndPlanning_RecallWritesAValidMemoryContext_AndBothAgentsReceiveIt()
    {
        var earlier = Guid.NewGuid();
        var backlog = await File.ReadAllTextAsync(RepoPaths.SampleBacklog("FEAT-001.md"));
        await RememberAsync(
            MemoryTestData.Run(earlier, "FEAT-000", "Earlier sales page change", "Built it.") with { RequestText = backlog },
            MemoryTestData.Lesson(earlier, "SQL injection through FromSqlRaw interpolation on the Sales page"));

        var id = await _h.StartAndRunToPlanApprovalAsync();

        var run = await _h.GetRunAsync(id);
        var file = Path.Combine(_h.Paths.RunDirectory(id), "00_memory_context.json");
        Assert.True(File.Exists(file));
        Assert.True(new JsonSchemaArtifactValidator().Validate(ArtifactKind.MemoryContext, run.MemoryContextJson!).IsValid);
        var context = FactoryJson.Deserialize<MemoryContextArtifact>(run.MemoryContextJson!);
        Assert.Equal(MemoryRecallStage.Planning, context.RecalledAtStage); // refreshed with the intake summary
        Assert.True(context.MemoryAvailable);

        var intake = _h.Agents.Calls.Single(c => c.AgentName == AgentCatalog.Intake);
        var planner = _h.Agents.Calls.Single(c => c.AgentName == AgentCatalog.Planner);
        Assert.Contains("00_memory_context.json", intake.Prompt, StringComparison.Ordinal);
        Assert.Contains("isPotentialDuplicate", intake.Prompt, StringComparison.Ordinal);
        Assert.Contains("\"recalledAtStage\": \"Intake\"", intake.Prompt, StringComparison.Ordinal);
        Assert.Contains("\"itemId\": \"FEAT-000\"", intake.Prompt, StringComparison.Ordinal);
        Assert.Contains("SQL injection through FromSqlRaw", intake.Prompt, StringComparison.Ordinal);
        Assert.Contains("\"recalledAtStage\": \"Planning\"", planner.Prompt, StringComparison.Ordinal);
        Assert.Contains("Lesson applied", planner.Prompt, StringComparison.Ordinal);
        Assert.Contains(run.Steps, s => s.Actor == "memory" && s.Message!.StartsWith("Memory recall before Intake", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheSameBacklogItemDoneBefore_IsFlaggedAsAPotentialDuplicate_BeforeIntake()
    {
        var item = await _h.Intake.GetItemAsync("FEAT-001");
        var earlier = Guid.NewGuid();
        await RememberAsync(MemoryTestData.Run(earlier, "FEAT-001", item!.Title, "Built it.") with { RequestText = MemoryQueries.ForIntake(item) });

        var id = await _h.Engine.StartRunAsync("FEAT-001", "t");
        await _h.Engine.ExecuteAsync(id);

        var intake = _h.Agents.Calls.Single(c => c.AgentName == AgentCatalog.Intake);
        Assert.Contains("\"potentialDuplicate\": true", intake.Prompt, StringComparison.Ordinal);
        var steps = (await _h.GetRunAsync(id)).Steps;
        Assert.Contains(steps, s => s.Message?.Contains("Potential duplicate of FEAT-001", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task WithAnEmptyMemory_TheRunStillGetsAContext_AndProceeds()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync();

        var run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.AwaitingPlanApproval, run.Stage);
        var context = FactoryJson.Deserialize<MemoryContextArtifact>(run.MemoryContextJson!);
        Assert.Empty(context.SimilarRuns);
        Assert.False(context.PotentialDuplicate);
    }

    [Fact]
    public async Task WhenQdrantIsDown_TheRunCarriesOnWithoutMemory()
    {
        using var h = new EngineHarness(recall: new MemoryRecallService(_embedder, new UnreachableStore(), MemoryTestData.Options()));

        var id = await h.StartAndRunToPlanApprovalAsync();

        var run = await h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.AwaitingPlanApproval, run.Stage);
        Assert.False(FactoryJson.Deserialize<MemoryContextArtifact>(run.MemoryContextJson!).MemoryAvailable);
    }

    [Fact]
    public async Task WithoutRecall_NoMemoryContextIsWritten_AndPromptsAreUnchanged()
    {
        using var h = new EngineHarness();

        var id = await h.StartAndRunToPlanApprovalAsync();

        Assert.Null((await h.GetRunAsync(id)).MemoryContextJson);
        Assert.False(File.Exists(Path.Combine(h.Paths.RunDirectory(id), "00_memory_context.json")));
        Assert.DoesNotContain("Episodic memory", h.Agents.Calls.First().Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARecallThatThrowsUnexpectedly_NeverFailsTheRun()
    {
        using var h = new EngineHarness(recall: new ThrowingRecall());

        var id = await h.StartAndRunToPlanApprovalAsync();

        Assert.Equal(WorkflowStage.AwaitingPlanApproval, (await h.GetRunAsync(id)).Stage);
    }

    private sealed class ThrowingRecall : IMemoryRecall
    {
        public Task<MemoryContextArtifact?> RecallAsync(Guid runId, string itemId, MemoryRecallStage stage, string queryText, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("bug in recall");
    }
}
