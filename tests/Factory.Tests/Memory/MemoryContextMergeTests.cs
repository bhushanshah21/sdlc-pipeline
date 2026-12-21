using Factory.Contracts.Artifacts;
using Factory.Orchestrator.Memory;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Memory;

public sealed class MemoryContextMergeTests
{
    private static MemoryContextArtifact Context(MemoryRecallStage stage, bool available, params (string Run, double Score)[] runs) => new()
    {
        RunId = Guid.NewGuid().ToString("D"),
        ItemId = "FEAT-300",
        RecalledAtStage = stage,
        GeneratedUtc = DateTime.UtcNow,
        QueryText = "q",
        MemoryAvailable = available,
        EmbeddingModel = "m",
        DuplicateThreshold = 0.85,
        PotentialDuplicate = runs.Any(r => r.Score > 0.85),
        SimilarRuns = runs.Select(r => new RecalledRun
        {
            RunId = r.Run, ItemId = "FEAT-001", Title = "t", Summary = "s", Score = r.Score,
            IsPotentialDuplicate = r.Score > 0.85, CompletedUtc = DateTime.UtcNow,
        }).ToList(),
    };

    [Fact]
    public void ADuplicateFlaggedBeforeIntake_StaysFlaggedAfterThePlanningRefresh()
    {
        var run = Guid.NewGuid().ToString("D");
        var intake = Context(MemoryRecallStage.Intake, true, (run, 0.97));
        var planning = Context(MemoryRecallStage.Planning, true, (run, 0.61), (Guid.NewGuid().ToString("D"), 0.4));

        var merged = MemoryContextMerge.KeepEarlierDuplicates(intake, planning);

        Assert.True(merged.PotentialDuplicate);
        Assert.Equal(2, merged.SimilarRuns.Count);
        Assert.Equal((run, 0.97, true), (merged.SimilarRuns[0].RunId, merged.SimilarRuns[0].Score, merged.SimilarRuns[0].IsPotentialDuplicate));
        Assert.Contains("flagged before Intake", merged.Notes, StringComparison.Ordinal);
        Assert.Equal(MemoryRecallStage.Planning, merged.RecalledAtStage);
    }

    [Fact]
    public void WithoutAnEarlierDuplicate_TheRefreshIsUsedAsIs()
    {
        var planning = Context(MemoryRecallStage.Planning, true, (Guid.NewGuid().ToString("D"), 0.5));

        Assert.Same(planning, MemoryContextMerge.KeepEarlierDuplicates(Context(MemoryRecallStage.Intake, true, (Guid.NewGuid().ToString("D"), 0.7)), planning));
        Assert.Same(planning, MemoryContextMerge.KeepEarlierDuplicates(null, planning));
    }

    [Fact]
    public void WhenMemoryWentDownBeforePlanning_TheEarlierDuplicateIsKept()
    {
        var intake = Context(MemoryRecallStage.Intake, true, (Guid.NewGuid().ToString("D"), 0.95));

        var merged = MemoryContextMerge.KeepEarlierDuplicates(intake, Context(MemoryRecallStage.Planning, false));

        Assert.True(merged.PotentialDuplicate);
        Assert.Single(merged.SimilarRuns);
    }

    [Fact]
    public async Task InMemoryStore_WithAFile_SurvivesARestart()
    {
        using var dir = new TempDirectory();
        var file = dir.Combine("memory", "local-memory.json");
        var id = Guid.NewGuid();
        await new InMemoryMemoryStore(file).UpsertAsync(MemoryCollection.CompletedRuns,
            [MemoryTestData.RunPoint(id, [1f, 0f], MemoryTestData.Run(id, "FEAT-001", "Region filter", "s"))], default);

        var reopened = new InMemoryMemoryStore(file);
        var hits = await reopened.SearchAsync(MemoryCollection.CompletedRuns, MemoryVectors.Request, [1f, 0f], 3, default);

        Assert.Equal("FEAT-001", Assert.Single(MemoryPayload.Read<CompletedRunMemory>(hits)).Memory.ItemId);
        Assert.Equal(1.0, hits[0].Score, 5);
    }
}
