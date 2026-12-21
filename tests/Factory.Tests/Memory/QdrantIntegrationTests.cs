using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Memory;
using Factory.Orchestrator.Workflow;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Memory;

/// <summary>
/// Real round trip against a running Qdrant. Opt-in: set FACTORY_TEST_QDRANT_URL (e.g. http://localhost:6333 after
/// `docker compose up -d qdrant`). Without it the test returns at once, so `dotnet test` never needs Qdrant.
/// Uses throw-away collection names and never deletes anything.
/// </summary>
public sealed class QdrantIntegrationTests
{
    private static readonly string? Url = Environment.GetEnvironmentVariable("FACTORY_TEST_QDRANT_URL");

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApprovedRun_IsCuratedIntoQdrant_AndTheSameTicketIsRecalledAsAPotentialDuplicate()
    {
        if (string.IsNullOrWhiteSpace(Url))
        {
            return; // Opt-in only.
        }

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var qdrant = new QdrantOptions
        {
            Url = Url,
            CompletedRunsCollection = $"test_completed_runs_{suffix}",
            LessonsCollection = $"test_lessons_learned_{suffix}",
        };
        using var http = new HttpClient();
        var store = new QdrantMemoryStore(http, qdrant);
        var embedder = new LocalHashingEmbeddingService();
        var curations = new RecordingCurationQueue();
        using var h = new EngineHarness(recall: new MemoryRecallService(embedder, store, MemoryTestData.Options()), curations: curations);
        var curator = new MemoryCurator(h.Db, h.Agents, new JsonSchemaArtifactValidator(), new FileArtifactStore(h.Paths), embedder, store,
            new RunNotifier(), h.Paths, intake: h.Intake);

        Assert.True((await store.CheckHealthAsync(default)).Reachable);
        var first = await h.RunPastPlanApprovalAsync();
        await h.Engine.ApproveAsync(first, "lead", "ship it");
        Assert.Equal(Factory.Orchestrator.Persistence.CurationStatus.Succeeded, await curator.CurateAsync(Assert.Single(curations.Enqueued), default));

        var runs = MemoryPayload.Read<CompletedRunMemory>(await store.ListAsync(MemoryCollection.CompletedRuns, 10, default));
        Assert.Equal(first.ToString("D"), Assert.Single(runs).Memory.RunId);
        Assert.Single(await store.ListAsync(MemoryCollection.LessonsLearned, 10, default));

        var second = await h.Engine.StartRunAsync("FEAT-001", "t");
        await h.Engine.ExecuteAsync(second);

        var context = FactoryJson.Deserialize<MemoryContextArtifact>((await h.GetRunAsync(second)).MemoryContextJson!);
        Assert.True(context.MemoryAvailable, context.Notes);
        Assert.True(context.PotentialDuplicate, context.Notes);
        Assert.Equal(first.ToString("D"), context.SimilarRuns[0].RunId);
        Assert.True(context.SimilarRuns[0].Score > 0.85, context.Notes);
        Assert.Contains(h.Agents.Calls, c => c.AgentName == AgentCatalog.Intake && c.RunId == second && c.Prompt.Contains("\"potentialDuplicate\": true", StringComparison.Ordinal));
    }
}
