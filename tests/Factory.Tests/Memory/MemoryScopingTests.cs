using System.Net;
using Factory.Contracts.Artifacts;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Memory;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Workflow;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Memory;

/// <summary>Memory is tagged by project and recalled per project, with optional shared general lessons.</summary>
public sealed class MemoryScopingTests
{
    private static readonly Guid NewRun = Guid.Parse("00000000-0000-0000-0000-0000000000bb");

    private static async Task<InMemoryMemoryStore> TwoProjectsAsync()
    {
        var store = new InMemoryMemoryStore();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await store.UpsertAsync(MemoryCollection.CompletedRuns,
        [
            MemoryTestData.RunPoint(a, MemoryTestData.AtCosine(0.9), MemoryTestData.Run(a, "FEAT-1", "Sales region filter", "A") with { ProjectKey = "sales" }),
            MemoryTestData.RunPoint(b, MemoryTestData.AtCosine(0.99), MemoryTestData.Run(b, "FEAT-1", "HR region filter", "B") with { ProjectKey = "hr" }),
        ], default);
        await store.UpsertAsync(MemoryCollection.LessonsLearned,
        [
            Lesson("sales: build", "sales", LessonCategory.Build, 0.5),
            Lesson("hr: sql injection", "hr", LessonCategory.Owasp, 0.95),
            Lesson("hr: their build quirk", "hr", LessonCategory.Build, 0.97),
            Lesson("legacy: contrast", null, LessonCategory.Accessibility, 0.6),
        ], default);
        return store;
    }

    private static MemoryPoint Lesson(string title, string? project, LessonCategory category, double score) =>
        new(Guid.NewGuid(), MemoryTestData.AtCosine(score), MemoryPayload.From(MemoryTestData.Lesson(Guid.NewGuid(), title, category) with { ProjectKey = project }));

    [Fact]
    public async Task Recall_ReturnsOnlyTheProjectsOwnRuns_PlusSharedGeneralLessons()
    {
        var recall = new MemoryRecallService(new FixedEmbedder(), await TwoProjectsAsync(), MemoryTestData.Options());

        var context = await recall.RecallAsync(NewRun, "FEAT-2", MemoryRecallStage.Intake, "region filter", new MemoryScope("sales"), default);

        Assert.NotNull(context);
        Assert.Equal(["Sales region filter"], context.SimilarRuns.Select(r => r.Title));
        Assert.Equal(["hr: sql injection", "legacy: contrast", "sales: build"], context.Lessons.Select(l => l.Title));
        Assert.DoesNotContain(context.Lessons, l => l.Title == "hr: their build quirk");
    }

    [Fact]
    public async Task Recall_WithSharedLessonsTurnedOff_StaysInsideTheProject()
    {
        var recall = new MemoryRecallService(new FixedEmbedder(), await TwoProjectsAsync(), MemoryTestData.Options());

        var context = await recall.RecallAsync(NewRun, "FEAT-2", MemoryRecallStage.Intake, "q", new MemoryScope("sales", IncludeSharedLessons: false), default);

        Assert.Equal(["sales: build"], context!.Lessons.Select(l => l.Title));
    }

    [Fact]
    public async Task Recall_WithoutAProject_SeesEverything_AsBefore()
    {
        var recall = new MemoryRecallService(new FixedEmbedder(), await TwoProjectsAsync(), MemoryTestData.Options());

        var context = await recall.RecallAsync(NewRun, "FEAT-2", MemoryRecallStage.Intake, "q", default);

        Assert.Equal(2, context!.SimilarRuns.Count);
        Assert.Equal(3, context.Lessons.Count);
    }

    [Fact]
    public async Task SharedCategories_AreConfigurable()
    {
        var recall = new MemoryRecallService(new FixedEmbedder(), await TwoProjectsAsync(),
            MemoryTestData.Options(m => m.SharedLessonCategories = ["Build"]));

        var context = await recall.RecallAsync(NewRun, "FEAT-2", MemoryRecallStage.Intake, "q", new MemoryScope("sales"), default);

        Assert.Equal(["hr: their build quirk", "sales: build"], context!.Lessons.Select(l => l.Title));
    }

    [Fact]
    public async Task Qdrant_ReceivesAShouldFilterOnProjectKeyAndSharedCategories()
    {
        var http = new FakeHttpHandler
        {
            Respond = (method, path, _) => path switch
            {
                _ when path.EndsWith("/exists", StringComparison.Ordinal) => (HttpStatusCode.OK, """{"result":{"exists":true}}"""),
                _ when method == HttpMethod.Get => (HttpStatusCode.OK, """{"result":{"config":{"params":{"vectors":{"content":{"size":2,"distance":"Cosine"}}}}}}"""),
                _ => (HttpStatusCode.OK, """{"result":{"points":[]},"status":"ok"}"""),
            },
        };
        var store = new QdrantMemoryStore(http.CreateClient("http://qdrant:6333/"), new QdrantOptions());

        await store.SearchAsync(MemoryCollection.LessonsLearned, MemoryVectors.Content, [1f, 0f], 3, new MemoryFilter("sales", ["Owasp", "Sql"]), default);
        await store.ListAsync(MemoryCollection.LessonsLearned, 10, new MemoryFilter("sales"), default);

        var search = http.Requests.Single(r => r.PathAndQuery.EndsWith("/points/query", StringComparison.Ordinal)).Json!;
        var should = search["filter"]!["should"]!.AsArray();
        Assert.Equal("projectKey", (string?)should[0]!["key"]);
        Assert.Equal("sales", (string?)should[0]!["match"]!["value"]);
        Assert.Equal("category", (string?)should[1]!["key"]);
        Assert.Equal(["Owasp", "Sql"], should[1]!["match"]!["any"]!.AsArray().Select(n => (string?)n));
        var scroll = http.Requests.Single(r => r.PathAndQuery.EndsWith("/points/scroll", StringComparison.Ordinal)).Json!;
        Assert.Single(scroll["filter"]!["should"]!.AsArray());
    }

    [Fact]
    public async Task Curator_TagsEveryPointWithTheRunsProject_AndTheEngineRecallsWithinIt()
    {
        var store = new InMemoryMemoryStore();
        var recall = new RecordingRecall();
        using var h = new ProjectHarness(recall: recall);
        var project = await h.RegisterAndInstallAsync();
        var id = await h.RunToPrGateAsync(project.Id);
        await h.Engine.ApproveAsync(id, "lead", "Looks good");
        var curator = new MemoryCurator(h.Db, h.Agents, new Factory.Contracts.Validation.JsonSchemaArtifactValidator(),
            new FileArtifactStore(h.Contexts), new LocalHashingEmbeddingService(), store, new RunNotifier(), h.FactoryPaths, projects: h.Contexts);
        Guid curationId;
        await using (var db = h.Db.CreateDbContext())
        {
            curationId = db.MemoryCurations.Single(c => c.RunId == id).Id;
        }

        Assert.Equal(CurationStatus.Succeeded, await curator.CurateAsync(curationId, default));

        var runs = MemoryPayload.Read<CompletedRunMemory>(await store.ListAsync(MemoryCollection.CompletedRuns, 10, default));
        var lessons = MemoryPayload.Read<LessonMemory>(await store.ListAsync(MemoryCollection.LessonsLearned, 10, default));
        Assert.Equal(project.Key, Assert.Single(runs).Memory.ProjectKey);
        Assert.All(lessons, l => Assert.Equal(project.Key, l.Memory.ProjectKey));
        Assert.All(recall.Scopes, s => Assert.Equal(new MemoryScope(project.Key, true), s));
        Assert.Equal(2, recall.Scopes.Count); // before Intake and before Planning
        Assert.True(File.Exists(Path.Combine(h.ProjectRoot, ".sdlc", "runs", id.ToString("D"), ArtifactKind.CuratedMemory.FileName())));
        Assert.Contains(h.Agents.Calls, c => c.AgentName == AgentCatalog.Curator && c.Paths?.RepositoryRoot == h.ProjectRoot);
    }

    private sealed class RecordingRecall : IMemoryRecall
    {
        public List<MemoryScope> Scopes { get; } = [];

        public Task<MemoryContextArtifact?> RecallAsync(Guid runId, string itemId, MemoryRecallStage stage, string queryText, CancellationToken cancellationToken) =>
            Task.FromResult<MemoryContextArtifact?>(null);

        public Task<MemoryContextArtifact?> RecallAsync(Guid runId, string itemId, MemoryRecallStage stage, string queryText, MemoryScope scope,
            CancellationToken cancellationToken)
        {
            Scopes.Add(scope);
            return Task.FromResult<MemoryContextArtifact?>(null);
        }
    }
}
