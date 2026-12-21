using System.Net;
using System.Text.Json.Nodes;
using Factory.Contracts.Artifacts;
using Factory.Orchestrator.Memory;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Memory;

/// <summary>QdrantMemoryStore against a scripted HTTP handler: the exact REST calls and payload (de)serialisation.</summary>
public sealed class QdrantMemoryStoreTests
{
    private static readonly Guid RunId = Guid.Parse("5f0c1c8e-3d2a-4b8e-9f6a-1b2c3d4e5f60");
    private readonly FakeHttpHandler _http = new();

    private QdrantMemoryStore Store(string? apiKey = null) =>
        new(_http.CreateClient("http://qdrant.test:6333/"), new QdrantOptions { ApiKey = apiKey });

    private static CompletedRunMemory SampleRun() => new()
    {
        RunId = RunId.ToString("D"),
        ItemId = "FEAT-001",
        Title = "Region filter on the Sales page",
        Summary = "Added a region filter backed by a parameterised query.",
        Rationale = "Managers need per-region totals.",
        PlanSummary = "One Blazor change, one query change.",
        ModifiedFiles = ["SampleApp/Components/Pages/Sales.razor"],
        ArchitecturePatterns = ["EF Core through IDbContextFactory"],
        StackTags = [StackLayer.Blazor, StackLayer.Sql, StackLayer.PowerBi],
        ReviewCycles = 1,
        ApprovedBy = "lead",
        CompletedUtc = new DateTime(2026, 12, 21, 8, 30, 0, DateTimeKind.Utc),
        EmbeddingModel = "local-hash-384",
    };

    /// <summary>A Qdrant that has no collections yet (or one with a 'content' vector of <paramref name="existingSize"/>) and accepts everything.</summary>
    private void EmptyQdrant(int? existingSize = null) => _http.Respond = (method, path, _) => path switch
    {
        _ when path.EndsWith("/exists", StringComparison.Ordinal) =>
            (HttpStatusCode.OK, $$"""{"result":{"exists":{{(existingSize is null ? "false" : "true")}}},"status":"ok"}"""),
        _ when method == HttpMethod.Get && path.StartsWith("/collections/", StringComparison.Ordinal) =>
            (HttpStatusCode.OK, "{\"result\":{\"config\":{\"params\":{\"vectors\":{\"content\":{\"size\":" + existingSize + ",\"distance\":\"Cosine\"}}}}},\"status\":\"ok\"}"),
        _ => (HttpStatusCode.OK, """{"result":true,"status":"ok"}"""),
    };

    private static MemoryPoint RunPoint(float[] request, float[] content) => new(RunId,
        new Dictionary<string, float[]> { [MemoryVectors.Request] = request, [MemoryVectors.Content] = content }, MemoryPayload.From(SampleRun()));

    [Fact]
    public async Task Upsert_CreatesTheCollectionWithCosineNamedVectors_ThenPutsThePoint()
    {
        EmptyQdrant();

        await Store().UpsertAsync(MemoryCollection.CompletedRuns, [RunPoint([0.6f, 0.8f, 0f], [1f, 0f, 0f])], default);

        var requests = _http.Requests.ToList();
        Assert.Equal("/collections/factory_completed_runs/exists", requests[0].PathAndQuery);
        var create = requests.Single(r => r.Method == HttpMethod.Put && r.PathAndQuery == "/collections/factory_completed_runs");
        foreach (var name in new[] { "request", "content" })
        {
            Assert.Equal(3, create.Json!["vectors"]![name]!["size"]!.GetValue<int>());
            Assert.Equal("Cosine", (string?)create.Json["vectors"]![name]!["distance"]);
        }

        var upsert = requests.Last();
        Assert.Equal(HttpMethod.Put, upsert.Method);
        Assert.Equal("/collections/factory_completed_runs/points?wait=true", upsert.PathAndQuery);
        var point = upsert.Json!["points"]![0]!;
        Assert.Equal(RunId.ToString("D"), (string?)point["id"]);
        Assert.Equal([0.6f, 0.8f, 0f], point["vector"]!["request"]!.AsArray().Select(v => v!.GetValue<float>()));
        Assert.Equal([1f, 0f, 0f], point["vector"]!["content"]!.AsArray().Select(v => v!.GetValue<float>()));
    }

    [Fact]
    public async Task Upsert_SerialisesThePayloadCamelCaseWithSchemaEnumSpelling()
    {
        EmptyQdrant();

        await Store().UpsertAsync(MemoryCollection.CompletedRuns, [RunPoint([1f, 0f], [0f, 1f])], default);

        var payload = _http.Requests.Last().Json!["points"]![0]!["payload"]!.AsObject();
        Assert.Equal("FEAT-001", (string?)payload["itemId"]);
        Assert.Equal(["Blazor", "SQL", "PowerBI"], payload["stackTags"]!.AsArray().Select(n => (string?)n));
        Assert.Equal(["SampleApp/Components/Pages/Sales.razor"], payload["modifiedFiles"]!.AsArray().Select(n => (string?)n));
        Assert.Equal("2026-12-21T08:30:00Z", (string?)payload["completedUtc"]);
        Assert.Equal("lead", (string?)payload["approvedBy"]);
        Assert.Null(payload["RunId"]); // camelCase only
    }

    [Fact]
    public async Task Payload_RoundTripsThroughAQdrantSearchResponse()
    {
        var payload = MemoryPayload.From(SampleRun()).ToJsonString();
        _http.Respond = (method, path, _) => path switch
        {
            _ when path.EndsWith("/exists", StringComparison.Ordinal) => (HttpStatusCode.OK, """{"result":{"exists":true}}"""),
            _ when method == HttpMethod.Get => (HttpStatusCode.OK,
                """{"result":{"config":{"params":{"vectors":{"request":{"size":2,"distance":"Cosine"},"content":{"size":2,"distance":"Cosine"}}}}}}"""),
            _ => (HttpStatusCode.OK, $$"""{"result":{"points":[{"id":"{{RunId:D}}","version":3,"score":0.9132,"payload":{{payload}}}]},"status":"ok","time":0.001}"""),
        };

        var hits = await Store().SearchAsync(MemoryCollection.CompletedRuns, MemoryVectors.Request, [1f, 0f], 3, default);
        var runs = MemoryPayload.Read<CompletedRunMemory>(hits);

        var query = _http.Requests.Last();
        Assert.Equal("/collections/factory_completed_runs/points/query", query.PathAndQuery);
        Assert.Equal(3, query.Json!["limit"]!.GetValue<int>());
        Assert.Equal("request", (string?)query.Json["using"]);
        Assert.True(query.Json["with_payload"]!.GetValue<bool>());
        Assert.Equal(2, query.Json["query"]!.AsArray().Count);
        var hit = Assert.Single(runs);
        Assert.Equal(0.9132, hit.Score, 4);
        Assert.Equal(SampleRun(), hit.Memory, new CompletedRunComparer());
    }

    [Fact]
    public async Task Search_OnAMissingCollection_ReturnsNothingWithoutCreatingIt()
    {
        EmptyQdrant();

        var hits = await Store().SearchAsync(MemoryCollection.LessonsLearned, MemoryVectors.Content, [1f, 0f], 3, default);

        Assert.Empty(hits);
        Assert.DoesNotContain(_http.Requests, r => r.Method == HttpMethod.Put);
        Assert.Equal("/collections/factory_lessons_learned/exists", Assert.Single(_http.Requests).PathAndQuery);
    }

    [Fact]
    public async Task Upsert_IntoACollectionWithAnotherVectorSize_FailsWithAClearMessage()
    {
        EmptyQdrant(existingSize: 1536);

        var ex = await Assert.ThrowsAsync<MemoryStoreException>(() =>
            Store().UpsertAsync(MemoryCollection.LessonsLearned, [new MemoryPoint(Guid.NewGuid(), new float[384], new JsonObject())], default));

        Assert.Contains("1536", ex.Message, StringComparison.Ordinal);
        Assert.Contains("384", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_http.Requests, r => r.PathAndQuery.Contains("/points", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Search_OnACollectionWithoutNamedVectors_FailsWithAClearMessage()
    {
        _http.Respond = (method, path, _) => path.EndsWith("/exists", StringComparison.Ordinal)
            ? (HttpStatusCode.OK, """{"result":{"exists":true}}""")
            : (HttpStatusCode.OK, """{"result":{"config":{"params":{"vectors":{"size":384,"distance":"Cosine"}}}}}""");

        var ex = await Assert.ThrowsAsync<MemoryStoreException>(() =>
            Store().SearchAsync(MemoryCollection.CompletedRuns, MemoryVectors.Request, new float[384], 3, default));

        Assert.Contains("no 'request' vector", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApiKey_IsSentAsTheApiKeyHeader_OnlyWhenConfigured()
    {
        EmptyQdrant();

        await Store(apiKey: "test-key").CheckHealthAsync(default);
        await Store().CheckHealthAsync(default);

        var requests = _http.Requests.ToList();
        Assert.Equal("test-key", requests[0].Headers["api-key"]);
        Assert.False(requests[1].Headers.ContainsKey("api-key"));
    }

    [Fact]
    public async Task ErrorStatus_BecomesAMemoryStoreException_WithQdrantsMessage()
    {
        _http.Respond = (_, _, _) => (HttpStatusCode.BadRequest, """{"status":{"error":"Wrong input: Vector dimension error"},"time":0}""");

        var ex = await Assert.ThrowsAsync<MemoryStoreException>(() => Store().ListAsync(MemoryCollection.CompletedRuns, 10, default));

        Assert.Contains("Vector dimension error", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnreachableQdrant_ReportsUnhealthy_InsteadOfThrowing()
    {
        using var client = new HttpClient(new ThrowingHandler()) { BaseAddress = new Uri("http://localhost:1/") };
        var store = new QdrantMemoryStore(client, new QdrantOptions());

        var health = await store.CheckHealthAsync(default);

        Assert.False(health.Reachable);
        Assert.Contains("docker compose up -d qdrant", health.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_UsesScroll_AndParsesPointsWithoutScores()
    {
        var payload = MemoryPayload.From(SampleRun()).ToJsonString();
        _http.Respond = (_, path, _) => path.EndsWith("/exists", StringComparison.Ordinal)
            ? (HttpStatusCode.OK, """{"result":{"exists":true}}""")
            : (HttpStatusCode.OK, "{\"result\":{\"points\":[{\"id\":\"" + RunId.ToString("D") + "\",\"payload\":" + payload + "},{\"id\":42,\"payload\":{\"foreign\":true}}],\"next_page_offset\":null}}");

        var hits = await Store().ListAsync(MemoryCollection.CompletedRuns, 25, default);

        var scroll = _http.Requests.Last();
        Assert.Equal("/collections/factory_completed_runs/points/scroll", scroll.PathAndQuery);
        Assert.Equal(25, scroll.Json!["limit"]!.GetValue<int>());
        Assert.Equal(2, hits.Count);
        Assert.Equal(RunId, hits[0].Id);
        Assert.Single(MemoryPayload.Read<CompletedRunMemory>(hits)); // the foreign payload is skipped, not fatal
    }

    [Fact]
    public void LessonIds_AreDeterministicUuids()
    {
        var curation = Guid.NewGuid();

        var first = MemoryIds.ForLesson(curation, 0);
        var again = MemoryIds.ForLesson(curation, 0);
        var second = MemoryIds.ForLesson(curation, 1);

        Assert.Equal(first, again);
        Assert.NotEqual(first, second);
        Assert.Equal('8', first.ToString("D")[14]); // RFC 9562 version 8
    }

    [Fact]
    public void LessonPayload_RoundTrips()
    {
        var lesson = new LessonMemory
        {
            LessonId = Guid.NewGuid().ToString("D"),
            RunId = RunId.ToString("D"),
            ItemId = "FEAT-001",
            Outcome = CurationOutcome.Rejected,
            Category = LessonCategory.Accessibility,
            Title = "Unlabelled select",
            Problem = "MudSelect without Label.",
            Resolution = "Add Label.",
            Recurring = true,
            RuleIds = ["WCAG-4.1.2"],
            StackTags = [StackLayer.Blazor],
            RecordedUtc = new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc),
            EmbeddingModel = "local-hash-384",
        };

        var json = MemoryPayload.From(lesson);
        var back = MemoryPayload.To<LessonMemory>(JsonNode.Parse(json.ToJsonString())!.AsObject());

        Assert.Equal("Accessibility", (string?)json["category"]);
        Assert.Equal("Rejected", (string?)json["outcome"]);
        Assert.Equal(lesson.Title, back.Title);
        Assert.Equal(lesson.RuleIds, back.RuleIds);
        Assert.Equal(lesson.StackTags, back.StackTags);
        Assert.Equal(lesson.Outcome, back.Outcome);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Connection refused");
    }

    private sealed class CompletedRunComparer : IEqualityComparer<CompletedRunMemory>
    {
        public bool Equals(CompletedRunMemory? x, CompletedRunMemory? y) =>
            x is not null && y is not null
            && x.RunId == y.RunId && x.ItemId == y.ItemId && x.Title == y.Title && x.Summary == y.Summary
            && x.Rationale == y.Rationale && x.PlanSummary == y.PlanSummary && x.ApprovedBy == y.ApprovedBy
            && x.ReviewCycles == y.ReviewCycles && x.CompletedUtc == y.CompletedUtc && x.EmbeddingModel == y.EmbeddingModel
            && x.ModifiedFiles.SequenceEqual(y.ModifiedFiles) && x.ArchitecturePatterns.SequenceEqual(y.ArchitecturePatterns)
            && x.StackTags.SequenceEqual(y.StackTags);

        public int GetHashCode(CompletedRunMemory obj) => obj.RunId.GetHashCode(StringComparison.Ordinal);
    }
}
