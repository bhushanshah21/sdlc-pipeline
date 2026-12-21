using Factory.Contracts.Artifacts;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Memory;
using Microsoft.Extensions.Options;

namespace Factory.Tests.Memory;

internal static class MemoryTestData
{
    public static IOptions<FactoryOptions> Options(Action<MemoryOptions>? configure = null)
    {
        var options = new FactoryOptions();
        configure?.Invoke(options.Memory);
        return Microsoft.Extensions.Options.Options.Create(options);
    }

    public static CompletedRunMemory Run(Guid runId, string itemId, string title, string summary) => new()
    {
        RunId = runId.ToString("D"),
        ItemId = itemId,
        Title = title,
        Summary = summary,
        StackTags = [StackLayer.Blazor],
        CompletedUtc = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc),
        EmbeddingModel = "test",
    };

    public static LessonMemory Lesson(Guid runId, string title, LessonCategory category = LessonCategory.Owasp) => new()
    {
        LessonId = Guid.NewGuid().ToString("D"),
        RunId = runId.ToString("D"),
        ItemId = "FEAT-001",
        Outcome = CurationOutcome.Approved,
        Category = category,
        Title = title,
        Problem = title,
        Resolution = "Fix it.",
        RecordedUtc = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc),
        EmbeddingModel = "test",
    };

    /// <summary>A completed-run point whose request and content vectors are both <paramref name="vector"/>.</summary>
    public static MemoryPoint RunPoint(Guid id, float[] vector, CompletedRunMemory run) =>
        new(id, new Dictionary<string, float[]> { [MemoryVectors.Request] = vector, [MemoryVectors.Content] = vector }, MemoryPayload.From(run));

    /// <summary>A unit vector at <paramref name="cosine"/> to (1, 0): its similarity to the query vector (1, 0) is exactly that.</summary>
    public static float[] AtCosine(double cosine) => [(float)cosine, (float)Math.Sqrt(Math.Max(0, 1 - cosine * cosine))];
}

/// <summary>Always embeds to (1, 0), so stored vectors set the exact similarity scores.</summary>
internal sealed class FixedEmbedder : IEmbeddingService
{
    public string ModelId => "fixed-2";

    public int Calls { get; private set; }

    public Task<float[]> EmbedAsync(string text, EmbeddingPurpose purpose, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(new[] { 1f, 0f });
    }
}

/// <summary>A store that is down, like Qdrant when the container is not running.</summary>
internal sealed class UnreachableStore : IMemoryStore
{
    public string Description => "down";

    public Task<MemoryStoreHealth> CheckHealthAsync(CancellationToken cancellationToken) => Task.FromResult(new MemoryStoreHealth(false, "down", "refused"));

    public Task UpsertAsync(MemoryCollection collection, IReadOnlyList<MemoryPoint> points, CancellationToken cancellationToken) =>
        throw new MemoryStoreException("Could not reach Qdrant at http://localhost:6333/: Connection refused");

    public Task<IReadOnlyList<MemoryHit>> SearchAsync(MemoryCollection collection, string vectorName, float[] vector, int limit, CancellationToken cancellationToken) =>
        throw new MemoryStoreException("Could not reach Qdrant at http://localhost:6333/: Connection refused");

    public Task<IReadOnlyList<MemoryHit>> ListAsync(MemoryCollection collection, int limit, CancellationToken cancellationToken) =>
        throw new MemoryStoreException("Could not reach Qdrant at http://localhost:6333/: Connection refused");
}
