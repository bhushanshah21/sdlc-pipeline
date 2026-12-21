using Factory.Contracts.Artifacts;
using Factory.Orchestrator.Memory;

namespace Factory.Tests.Memory;

/// <summary>Pre-flight recall: top 3 runs and lessons, and the strict &gt; 0.85 potential-duplicate rule.</summary>
public sealed class DuplicateThresholdTests
{
    private static readonly Guid NewRun = Guid.Parse("00000000-0000-0000-0000-0000000000aa");

    [Theory]
    [InlineData(0.99, true)]
    [InlineData(0.8501, true)]
    [InlineData(0.85, false)]   // exactly at the threshold is not a duplicate
    [InlineData(0.8499, false)]
    [InlineData(0.2, false)]
    [InlineData(double.NaN, false)]
    public void DuplicateDetector_FlagsOnlyScoresStrictlyAboveTheThreshold(double score, bool expected) =>
        Assert.Equal(expected, DuplicateDetector.IsPotentialDuplicate(score, 0.85));

    [Fact]
    public async Task Recall_ReturnsTheTop3RunsAndLessons_AndFlagsOnlyRunsAbove085()
    {
        var store = new InMemoryMemoryStore();
        var scores = new[] { 0.97, 0.86, 0.85, 0.60, 0.30 };
        var ids = scores.Select(_ => Guid.NewGuid()).ToArray();
        await store.UpsertAsync(MemoryCollection.CompletedRuns,
            scores.Select((s, i) => MemoryTestData.RunPoint(ids[i], MemoryTestData.AtCosine(s),
                MemoryTestData.Run(ids[i], $"FEAT-10{i}", $"Run {i}", "summary"))).ToList(), default);
        await store.UpsertAsync(MemoryCollection.LessonsLearned,
            new[] { 0.9, 0.7, 0.5, 0.1 }.Select((s, i) => new MemoryPoint(Guid.NewGuid(), MemoryTestData.AtCosine(s),
                MemoryPayload.From(MemoryTestData.Lesson(ids[0], $"Lesson {i}")))).ToList(), default);
        var recall = new MemoryRecallService(new FixedEmbedder(), store, MemoryTestData.Options());

        var context = await recall.RecallAsync(NewRun, "FEAT-200", MemoryRecallStage.Intake, "region filter", default);

        Assert.NotNull(context);
        Assert.True(context.MemoryAvailable);
        Assert.Equal(["FEAT-100", "FEAT-101", "FEAT-102"], context.SimilarRuns.Select(r => r.ItemId));
        Assert.Equal([true, true, false], context.SimilarRuns.Select(r => r.IsPotentialDuplicate));
        Assert.True(context.PotentialDuplicate);
        Assert.Equal(["Lesson 0", "Lesson 1", "Lesson 2"], context.Lessons.Select(l => l.Title));
        Assert.Equal(0.85, context.DuplicateThreshold);
        Assert.Contains("Potential duplicate of FEAT-100", context.Notes, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Recall_WithNothingAboveTheThreshold_IsNotADuplicate()
    {
        var store = new InMemoryMemoryStore();
        var id = Guid.NewGuid();
        await store.UpsertAsync(MemoryCollection.CompletedRuns,
            [MemoryTestData.RunPoint(id, MemoryTestData.AtCosine(0.84), MemoryTestData.Run(id, "FEAT-001", "Run", "s"))], default);
        var recall = new MemoryRecallService(new FixedEmbedder(), store, MemoryTestData.Options());

        var context = await recall.RecallAsync(NewRun, "FEAT-200", MemoryRecallStage.Planning, "q", default);

        Assert.False(context!.PotentialDuplicate);
        Assert.False(Assert.Single(context.SimilarRuns).IsPotentialDuplicate);
    }

    [Fact]
    public async Task Recall_UsesTheConfiguredThresholdAndLimits()
    {
        var store = new InMemoryMemoryStore();
        foreach (var score in new[] { 0.80, 0.75 })
        {
            var id = Guid.NewGuid();
            await store.UpsertAsync(MemoryCollection.CompletedRuns,
                [MemoryTestData.RunPoint(id, MemoryTestData.AtCosine(score), MemoryTestData.Run(id, $"FEAT-{score}", "Run", "s"))], default);
        }

        var recall = new MemoryRecallService(new FixedEmbedder(), store, MemoryTestData.Options(m =>
        {
            m.DuplicateThreshold = 0.78;
            m.RecallTopRuns = 1;
        }));

        var context = await recall.RecallAsync(NewRun, "FEAT-200", MemoryRecallStage.Intake, "q", default);

        var only = Assert.Single(context!.SimilarRuns);
        Assert.True(only.IsPotentialDuplicate);
        Assert.Equal(0.78, context.DuplicateThreshold);
    }

    [Fact]
    public async Task Recall_NeverReturnsTheCurrentRun()
    {
        var store = new InMemoryMemoryStore();
        await store.UpsertAsync(MemoryCollection.CompletedRuns,
            [MemoryTestData.RunPoint(NewRun, MemoryTestData.AtCosine(1.0), MemoryTestData.Run(NewRun, "FEAT-200", "Itself", "s"))], default);
        var recall = new MemoryRecallService(new FixedEmbedder(), store, MemoryTestData.Options());

        var context = await recall.RecallAsync(NewRun, "FEAT-200", MemoryRecallStage.Planning, "q", default);

        Assert.Empty(context!.SimilarRuns);
        Assert.False(context.PotentialDuplicate);
    }

    [Fact]
    public async Task Recall_WhenQdrantIsDown_ReturnsAnUnavailableContext_InsteadOfThrowing()
    {
        var recall = new MemoryRecallService(new FixedEmbedder(), new UnreachableStore(), MemoryTestData.Options());

        var context = await recall.RecallAsync(NewRun, "FEAT-200", MemoryRecallStage.Intake, "q", default);

        Assert.NotNull(context);
        Assert.False(context.MemoryAvailable);
        Assert.Empty(context.SimilarRuns);
        Assert.Contains("Connection refused", context.Notes, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Recall_WhenMemoryIsTurnedOff_ReturnsNull()
    {
        var embedder = new FixedEmbedder();
        var recall = new MemoryRecallService(embedder, new InMemoryMemoryStore(), MemoryTestData.Options(m => m.Enabled = false));

        Assert.Null(await recall.RecallAsync(NewRun, "FEAT-200", MemoryRecallStage.Intake, "q", default));
        Assert.Equal(0, embedder.Calls);
    }

    [Fact]
    public async Task Recall_WithTheLocalEmbedder_FlagsTheSameTicketAsADuplicate_AndNotAnUnrelatedOne()
    {
        var embedder = new LocalHashingEmbeddingService();
        var store = new InMemoryMemoryStore();
        var done = MemoryTestData.Run(Guid.NewGuid(), "FEAT-001", "Add region filter to the Sales page", "Built the filter.") with
        {
            RequestText = "Add region filter to the Sales page. Feature. Sales managers can filter the Sales page orders grid by region.",
        };
        var other = MemoryTestData.Run(Guid.NewGuid(), "BUG-001", "Monthly SSRS report shows wrong totals", "Fixed it.") with
        {
            RequestText = "Monthly SSRS report shows wrong totals. Bug. Fix the date parameter of the monthly report.",
        };
        foreach (var run in new[] { done, other })
        {
            await store.UpsertAsync(MemoryCollection.CompletedRuns,
                [MemoryTestData.RunPoint(Guid.Parse(run.RunId), await embedder.EmbedAsync(run.RequestText, EmbeddingPurpose.Document, default), run)], default);
        }

        var recall = new MemoryRecallService(embedder, store, MemoryTestData.Options());
        var context = await recall.RecallAsync(NewRun, "FEAT-300", MemoryRecallStage.Intake,
            "Add a region filter to the Sales page. Feature. Sales managers can filter the Sales page orders grid by region", default);

        Assert.Equal("FEAT-001", context!.SimilarRuns[0].ItemId);
        Assert.True(context.SimilarRuns[0].IsPotentialDuplicate, $"score {context.SimilarRuns[0].Score}");
        Assert.False(context.SimilarRuns.Single(r => r.ItemId == "BUG-001").IsPotentialDuplicate);
    }
}
