using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Workflow;

namespace Factory.Tests.Workflow;

public sealed class ReworkInstructionsBuilderTests
{
    private static readonly Guid RunId = Guid.Parse("9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d");
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Append_KeepsACumulativeHistory_OldestFirst()
    {
        var first = ReworkInstructionsBuilder.Append(null, RunId, "FEAT-001", "feat/FEAT-001", 0, 2,
            ReworkInstructionsBuilder.ForDevFailure(null, "The build failed.", "error CS0103", 0, 1, Now, fromVerification: false));
        var second = ReworkInstructionsBuilder.Append(first, RunId, "FEAT-001", "feat/FEAT-001", 0, 3,
            ReworkInstructionsBuilder.ForQaFailure(SampleArtifacts.QaReport(RunId, 2, QaVerdict.Fail), 0, 2, Now));
        var third = ReworkInstructionsBuilder.Append(second, RunId, "FEAT-001", "feat/FEAT-001", 1, 1,
            ReworkInstructionsBuilder.ForPrRejection("Rename the label.", 0, 3, Now));

        Assert.Empty(first.History);
        Assert.Equal(1, first.Current.Sequence);
        Assert.Equal([ReworkTrigger.DevFailure, ReworkTrigger.QaFailure], third.History.Select(h => h.Trigger));
        Assert.Equal([1, 2], third.History.Select(h => h.Sequence));
        Assert.Equal(3, third.Current.Sequence);
        Assert.Equal(ReworkTrigger.PrRejected, third.Current.Trigger);
        Assert.Equal(1, third.ReviewCycle);
        Assert.Equal(1, third.NextDevAttempt);
        Assert.True(new JsonSchemaArtifactValidator().Validate(ArtifactKind.ReworkInstructions, FactoryJson.Serialize(third)).IsValid);
    }

    [Fact]
    public void ForDevFailure_CarriesTheErrorTrace_AndMarksVerificationFailures()
    {
        var entry = ReworkInstructionsBuilder.ForDevFailure(SampleArtifacts.FailedBuild(RunId, "FEAT-001", 1), "The build failed.",
            "Sales.razor(42,17): error CS0103", 0, 1, Now, fromVerification: true);

        Assert.Equal(ReworkTrigger.BuildVerification, entry.Trigger);
        Assert.Contains("error CS0103", entry.ErrorTrace, StringComparison.Ordinal);
        Assert.Equal(ReworkSource.Build, Assert.Single(entry.Items).Source);
        Assert.Contains("does not compile", entry.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void ForDevFailure_TrimsVeryLongTraces()
    {
        var entry = ReworkInstructionsBuilder.ForDevFailure(null, "x", new string('e', 50_000), 0, 1, Now, fromVerification: false);

        Assert.True(entry.ErrorTrace.Length < 9_000);
        Assert.EndsWith("[truncated]", entry.ErrorTrace, StringComparison.Ordinal);
    }

    [Fact]
    public void ForReview_RequiresCriticalItems_ListsWarnings_AndSkipsSuggestions()
    {
        var review = ReviewAggregator.Merge(RunId, 1, "abcdef1", Enum.GetValues<ReviewCategory>()
            .Select(c => new ReviewerOutput(c, SampleArtifacts.ScenarioReview(RunId, 1, c, withCritical: c == ReviewCategory.Security))));

        var entry = ReworkInstructionsBuilder.ForReview(review, 0, 2, Now);

        Assert.Equal(ReworkTrigger.ReviewCritical, entry.Trigger);
        Assert.Equal(2, entry.Items.Count);
        var first = entry.Items[0];
        Assert.True(first.Required);
        Assert.Equal(ReworkSource.Security, first.Source);
        Assert.Equal("OWASP-A03", first.RuleId);
        Assert.Equal(48, first.Line);
        Assert.False(entry.Items[1].Required);
        Assert.Equal(ReworkSource.UiUx, entry.Items[1].Source);
        Assert.Contains("1 Critical", entry.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void ForQaFailure_TurnsDestructiveDdlIntoARequiredItem()
    {
        var qa = SampleArtifacts.QaReport(RunId, 1, QaVerdict.Fail) with
        {
            MigrationChecks = [new MigrationCheck { File = "Database/004_Cleanup.sql", Destructive = true, Statements = ["DROP TABLE sales.Old"] }],
            AppStarted = false,
        };

        var entry = ReworkInstructionsBuilder.ForQaFailure(qa, 0, 1, Now);

        Assert.Contains(entry.Items, i => i.Title == "Destructive DDL" && i.File == "Database/004_Cleanup.sql" && i.Required);
        Assert.Contains(entry.Items, i => i.Title == "The app did not start");
        Assert.Contains(entry.Items, i => i.Title == "SalesFilterTests.FiltersByRegion");
    }

    [Fact]
    public void Describe_SummarisesTheCurrentRework()
    {
        var rework = ReworkInstructionsBuilder.Append(null, RunId, "FEAT-001", "feat/FEAT-001", 0, 2,
            ReworkInstructionsBuilder.ForDevFailure(null, "The build failed.", "error CS0103: _region", 0, 1, Now, fromVerification: false));

        var text = ReworkInstructionsBuilder.Describe(rework);

        Assert.StartsWith("Rework #1 (DevFailure) for dev attempt 2", text, StringComparison.Ordinal);
        Assert.Contains("MUST", text, StringComparison.Ordinal);
        Assert.Contains("error CS0103: _region", text, StringComparison.Ordinal);
    }
}
