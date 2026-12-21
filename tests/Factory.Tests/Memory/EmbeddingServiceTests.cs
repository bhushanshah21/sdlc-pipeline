using System.Net;
using Factory.Orchestrator.Memory;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Memory;

public sealed class EmbeddingServiceTests
{
    private readonly LocalHashingEmbeddingService _local = new();

    [Fact]
    public void Local_IsDeterministic_AndUnitLength()
    {
        var a = _local.Embed("Add a region filter to the Sales page");
        var b = new LocalHashingEmbeddingService().Embed("Add a region filter to the Sales page");

        Assert.Equal(384, a.Length);
        Assert.Equal(a, b);
        Assert.Equal(1.0, Math.Sqrt(a.Sum(v => (double)v * v)), 5);
        Assert.Equal("local-hash-384", _local.ModelId);
    }

    [Fact]
    public void Local_RanksRelatedTextAboveUnrelatedText()
    {
        var query = _local.Embed("Sales page: filter orders by region");
        var related = _local.Embed("Add a region filter to the Sales orders page");
        var unrelated = _local.Embed("Fix SSRS monthly report date parameter time zone");

        Assert.True(InMemoryMemoryStore.Cosine(query, related) > InMemoryMemoryStore.Cosine(query, unrelated) + 0.2);
    }

    [Fact]
    public void Local_IdenticalTicket_ScoresAboveTheDuplicateThreshold_AndCaseOrPunctuationDoNotMatter()
    {
        var a = _local.Embed("Region filter on the Sales page.");
        var b = _local.Embed("region FILTER on the sales page");

        Assert.True(DuplicateDetector.IsPotentialDuplicate(InMemoryMemoryStore.Cosine(a, b)));
    }

    [Fact]
    public void Local_EmptyText_GivesAFixedUnitVector()
    {
        var v = _local.Embed("  ");

        Assert.Equal(1f, v[0]);
        Assert.Equal(0f, v.Skip(1).Max());
    }

    [Fact]
    public async Task OpenAI_PostsModelAndInput_WithBearerKey_AndParsesData()
    {
        var http = new FakeHttpHandler { Respond = (_, _, _) => (HttpStatusCode.OK, """{"object":"list","data":[{"object":"embedding","index":0,"embedding":[0.1,-0.2,0.3]}]}""") };
        var service = new HttpEmbeddingService(new HttpClient(http),
            new EmbeddingOptions { Provider = EmbeddingProvider.OpenAI, ApiKey = "sk-test", Dimensions = 3 });

        var vector = await service.EmbedAsync("hello", EmbeddingPurpose.Document, default);

        var request = Assert.Single(http.Requests);
        Assert.Equal("/v1/embeddings", request.PathAndQuery);
        Assert.Equal("Bearer sk-test", request.Headers["Authorization"]);
        Assert.Equal("text-embedding-3-small", (string?)request.Json!["model"]);
        Assert.Equal("hello", (string?)request.Json["input"]![0]);
        Assert.Equal(3, request.Json["dimensions"]!.GetValue<int>());
        Assert.Equal([0.1f, -0.2f, 0.3f], vector);
        Assert.Equal("openai:text-embedding-3-small", service.ModelId);
    }

    [Theory]
    [InlineData(EmbeddingPurpose.Query, "query")]
    [InlineData(EmbeddingPurpose.Document, "document")]
    public async Task Voyage_SendsInputType_ForQueriesAndDocuments(EmbeddingPurpose purpose, string expected)
    {
        var http = new FakeHttpHandler { Respond = (_, _, _) => (HttpStatusCode.OK, """{"data":[{"embedding":[1.0,0.0]}],"model":"voyage-3.5"}""") };
        var service = new HttpEmbeddingService(new HttpClient(http), new EmbeddingOptions { Provider = EmbeddingProvider.Voyage, ApiKey = "pa-test" });

        await service.EmbedAsync("hello", purpose, default);

        var request = Assert.Single(http.Requests);
        Assert.Equal("/v1/embeddings", request.PathAndQuery);
        Assert.Equal(expected, (string?)request.Json!["input_type"]);
        Assert.Equal("voyage-3.5", (string?)request.Json["model"]);
        Assert.Null(request.Json["output_dimension"]);
    }

    [Fact]
    public async Task Ollama_UsesApiEmbed_WithoutAKey()
    {
        var http = new FakeHttpHandler { Respond = (_, _, _) => (HttpStatusCode.OK, """{"model":"nomic-embed-text","embeddings":[[0.5,0.5]]}""") };
        var service = new HttpEmbeddingService(new HttpClient(http), new EmbeddingOptions { Provider = EmbeddingProvider.Ollama });

        var vector = await service.EmbedAsync("hello", EmbeddingPurpose.Query, default);

        var request = Assert.Single(http.Requests);
        Assert.Equal("/api/embed", request.PathAndQuery);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.Equal([0.5f, 0.5f], vector);
    }

    [Fact]
    public async Task MissingApiKey_FailsBeforeAnyRequest_WithTheUserSecretsHint()
    {
        var http = new FakeHttpHandler();
        var service = new HttpEmbeddingService(new HttpClient(http), new EmbeddingOptions { Provider = EmbeddingProvider.OpenAI });

        var ex = await Assert.ThrowsAsync<EmbeddingException>(() => service.EmbedAsync("hello", EmbeddingPurpose.Query, default));

        Assert.Contains("user-secrets", ex.Message, StringComparison.Ordinal);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task ErrorBodies_NeverEchoTheApiKey()
    {
        var http = new FakeHttpHandler { Respond = (_, _, _) => (HttpStatusCode.Unauthorized, """{"error":{"message":"Incorrect API key provided: sk-secret-123"}}""") };
        var service = new HttpEmbeddingService(new HttpClient(http), new EmbeddingOptions { Provider = EmbeddingProvider.OpenAI, ApiKey = "sk-secret-123" });

        var ex = await Assert.ThrowsAsync<EmbeddingException>(() => service.EmbedAsync("hello", EmbeddingPurpose.Query, default));

        Assert.DoesNotContain("sk-secret-123", ex.Message, StringComparison.Ordinal);
        Assert.Contains("401", ex.Message, StringComparison.Ordinal);
    }
}
