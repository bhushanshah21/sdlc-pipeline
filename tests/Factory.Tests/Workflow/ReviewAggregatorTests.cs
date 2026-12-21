using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Workflow;

namespace Factory.Tests.Workflow;

public sealed class ReviewAggregatorTests
{
    private static readonly Guid RunId = Guid.Parse("7d1e2f3a-4b5c-4d6e-8f70-0123456789ab");
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    private static ReviewFinding Finding(string id, ReviewSeverity severity, int? line = 10) => new()
    {
        Id = id,
        Severity = severity,
        Title = $"{severity} finding {id}",
        Description = "Something to look at.",
        File = "SampleApp/Components/Pages/Sales.razor",
        Line = line,
        Recommendation = "Change it like this.",
    };

    private static ReviewerOutput Output(ReviewCategory category, ReviewVerdict claimed, params ReviewFinding[] findings) =>
        new(category, new ReviewReportArtifact
        {
            RunId = Guid.NewGuid().ToString("D"),
            Cycle = 1,
            CommitSha = "",
            OverallVerdict = claimed,
            Categories = [new ReviewCategoryReport { Category = category, Verdict = claimed, Findings = findings }],
        });

    [Fact]
    public void Merge_CombinesTheThreeReviewers_InCategoryOrder_WithTheSameCommit()
    {
        var merged = ReviewAggregator.Merge(RunId, 2, Sha,
        [
            Output(ReviewCategory.UiUx, ReviewVerdict.Approved, Finding("UX-1", ReviewSeverity.Warning, line: null)),
            Output(ReviewCategory.Codebase, ReviewVerdict.Approved, Finding("CODE-1", ReviewSeverity.Suggestion)),
            Output(ReviewCategory.Security, ReviewVerdict.Approved),
        ]);

        Assert.Equal([ReviewCategory.Codebase, ReviewCategory.Security, ReviewCategory.UiUx], merged.Categories.Select(c => c.Category));
        Assert.Equal(RunId.ToString("D"), merged.RunId);
        Assert.Equal(2, merged.Cycle);
        Assert.Equal(Sha, merged.CommitSha);
        Assert.Equal(ReviewVerdict.Approved, merged.OverallVerdict);
        Assert.Equal(new ReviewTally(0, 1, 1), ReviewAggregator.Tally(merged));
        Assert.True(new JsonSchemaArtifactValidator().Validate(ArtifactKind.Review, FactoryJson.Serialize(merged)).IsValid);
    }

    [Fact]
    public void Merge_DerivesVerdictsFromCriticalFindings_NotFromWhatTheAgentClaimed()
    {
        var merged = ReviewAggregator.Merge(RunId, 1, Sha,
        [
            Output(ReviewCategory.Security, ReviewVerdict.Approved, Finding("SEC-1", ReviewSeverity.Critical)),
            Output(ReviewCategory.UiUx, ReviewVerdict.ChangesRequested, Finding("UX-1", ReviewSeverity.Warning)),
        ]);

        Assert.Equal(ReviewVerdict.ChangesRequested, merged.Categories.Single(c => c.Category == ReviewCategory.Security).Verdict);
        Assert.Equal(ReviewVerdict.Approved, merged.Categories.Single(c => c.Category == ReviewCategory.UiUx).Verdict);
        Assert.Equal(ReviewVerdict.ChangesRequested, merged.OverallVerdict);
        var critical = Assert.Single(ReviewAggregator.CriticalFindings(merged));
        Assert.Equal(ReviewCategory.Security, critical.Category);
    }

    [Fact]
    public void Merge_SortsFindingsBySeverity_CriticalFirst()
    {
        var merged = ReviewAggregator.Merge(RunId, 1, Sha,
        [
            Output(ReviewCategory.Codebase, ReviewVerdict.ChangesRequested,
                Finding("A", ReviewSeverity.Suggestion), Finding("B", ReviewSeverity.Critical), Finding("C", ReviewSeverity.Warning)),
        ]);

        Assert.Equal(["B", "C", "A"], merged.Categories[0].Findings.Select(f => f.Id));
    }

    [Fact]
    public void Merge_KeepsFindingsOfAMislabelledEntry_UnderTheCategoryTheReviewerWasAskedFor()
    {
        var mislabelled = new ReviewerOutput(ReviewCategory.Security, new ReviewReportArtifact
        {
            RunId = RunId.ToString("D"),
            Cycle = 1,
            CommitSha = Sha,
            OverallVerdict = ReviewVerdict.ChangesRequested,
            Categories = [new ReviewCategoryReport { Category = ReviewCategory.Codebase, Verdict = ReviewVerdict.ChangesRequested, Findings = [Finding("SEC-1", ReviewSeverity.Critical)] }],
        });

        var merged = ReviewAggregator.Merge(RunId, 1, Sha, [mislabelled]);

        var security = Assert.Single(merged.Categories);
        Assert.Equal(ReviewCategory.Security, security.Category);
        Assert.Equal("SEC-1", Assert.Single(security.Findings).Id);
    }

    [Fact]
    public void Merge_MakesDuplicateFindingIdsUnique()
    {
        var merged = ReviewAggregator.Merge(RunId, 1, Sha,
        [
            Output(ReviewCategory.Codebase, ReviewVerdict.Approved, Finding("F-1", ReviewSeverity.Warning)),
            Output(ReviewCategory.UiUx, ReviewVerdict.Approved, Finding("F-1", ReviewSeverity.Warning), Finding("", ReviewSeverity.Suggestion)),
        ]);

        var ids = merged.Categories.SelectMany(c => c.Findings).Select(f => f.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains("F-1-2", ids);
        Assert.DoesNotContain("", ids);
    }

    [Fact]
    public void Merge_WithoutReviewers_Throws() =>
        Assert.Throws<ArgumentException>(() => ReviewAggregator.Merge(RunId, 1, Sha, []));

    [Fact]
    public void NullLine_IsWrittenExplicitly_SoTheSchemaAcceptsIt()
    {
        var merged = ReviewAggregator.Merge(RunId, 1, Sha, [Output(ReviewCategory.UiUx, ReviewVerdict.Approved, Finding("UX-1", ReviewSeverity.Warning, line: null))]);

        var json = FactoryJson.Serialize(merged);

        Assert.Contains("\"line\": null", json, StringComparison.Ordinal);
        Assert.True(new JsonSchemaArtifactValidator().Validate(ArtifactKind.Review, json).IsValid);
    }

    [Theory]
    [InlineData(ReviewCategory.Codebase, "Codebase")]
    [InlineData(ReviewCategory.Security, "OWASP Security")]
    [InlineData(ReviewCategory.UiUx, "UI/UX & ADA")]
    public void DisplayNames(ReviewCategory category, string expected) =>
        Assert.Equal(expected, ReviewAggregator.DisplayName(category));

    [Fact]
    public void SimulatedReviews_FromAllThreeReviewers_MergeIntoAValidCombinedReview()
    {
        var merged = ReviewAggregator.Merge(RunId, 1, Sha, Enum.GetValues<ReviewCategory>()
            .Select(c => new ReviewerOutput(c, SampleArtifacts.ScenarioReview(RunId, 1, c, withCritical: c == ReviewCategory.Security))));

        Assert.Equal(new ReviewTally(1, 1, 2), ReviewAggregator.Tally(merged));
        Assert.True(new JsonSchemaArtifactValidator().Validate(ArtifactKind.Review, FactoryJson.Serialize(merged)).IsValid);
    }
}
