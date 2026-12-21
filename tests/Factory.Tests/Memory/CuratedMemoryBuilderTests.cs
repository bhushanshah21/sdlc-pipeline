using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Memory;
using Factory.Orchestrator.Workflow;
using Factory.Tests.Infrastructure;
using Microsoft.Extensions.Options;

namespace Factory.Tests.Memory;

public sealed class CuratedMemoryBuilderTests
{
    private static readonly Guid RunId = Guid.Parse("5f0c1c8e-3d2a-4b8e-9f6a-1b2c3d4e5f60");
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private readonly JsonSchemaArtifactValidator _validator = new();

    /// <summary>A security Critical in review cycle 1 that came back in cycle 2, plus one build failure.</summary>
    private static ReworkInstructionsArtifact Rework()
    {
        var security = ReviewAggregator.Merge(RunId, 1, "abc", [new ReviewerOutput(ReviewCategory.Security,
            SampleArtifacts.ScenarioReview(RunId, 1, ReviewCategory.Security, withCritical: true))]);
        var rework = ReworkInstructionsBuilder.Append(null, RunId, "FEAT-001", "feat/FEAT-001", 0, 2,
            ReworkInstructionsBuilder.ForDevFailure(null, "The build failed.", "error CS0103", 0, 1, Now, fromVerification: false));
        rework = ReworkInstructionsBuilder.Append(rework, RunId, "FEAT-001", "feat/FEAT-001", 1, 1, ReworkInstructionsBuilder.ForReview(security, 0, 1, Now));
        return ReworkInstructionsBuilder.Append(rework, RunId, "FEAT-001", "feat/FEAT-001", 2, 1, ReworkInstructionsBuilder.ForReview(security, 1, 1, Now));
    }

    [Fact]
    public void Approved_RecordIsSchemaValid_WithRecurringOwaspLessonAndARuleSuggestion()
    {
        var record = CuratedMemoryBuilder.Build(RunId, "FEAT-001", CurationOutcome.Approved,
            SampleArtifacts.Intake(RunId, "FEAT-001"), SampleArtifacts.Plan(RunId, "FEAT-001"), SampleArtifacts.DevResult(RunId, 1), Rework(), null);

        Assert.True(_validator.Validate(ArtifactKind.CuratedMemory, FactoryJson.Serialize(record)).IsValid);
        var owasp = Assert.Single(record.LessonsLearned, l => l.Category == LessonCategory.Owasp);
        Assert.True(owasp.Recurring);
        Assert.Equal(["OWASP-A03"], owasp.RuleIds);
        Assert.Contains(record.LessonsLearned, l => l.Category == LessonCategory.Build);
        Assert.Equal(".claude/rules/data-access.md", Assert.Single(record.RuleSuggestions).TargetFile);
        Assert.Equal(["SampleApp/Components/Pages/Sales.razor"], record.ModifiedFiles);
        Assert.Equal([StackLayer.Blazor, StackLayer.Sql], record.StackTags);
    }

    [Fact]
    public void Rejected_RecordLeadsWithTheHumanFeedback_AndSuggestsNoRules()
    {
        var record = CuratedMemoryBuilder.Build(RunId, "FEAT-001", CurationOutcome.Rejected,
            SampleArtifacts.Intake(RunId, "FEAT-001"), null, null, null, "Use the user's own region as the default.");

        Assert.True(_validator.Validate(ArtifactKind.CuratedMemory, FactoryJson.Serialize(record)).IsValid);
        Assert.StartsWith("Attempted", record.Summary, StringComparison.Ordinal);
        Assert.Equal(LessonCategory.HumanFeedback, record.LessonsLearned[0].Category);
        Assert.Empty(record.RuleSuggestions);
    }

    [Theory]
    [InlineData(ReworkSource.Security, "", "", LessonCategory.Owasp)]
    [InlineData(ReworkSource.UiUx, "WCAG-4.1.2", "", LessonCategory.Accessibility)]
    [InlineData(ReworkSource.Codebase, "EFCORE-N+1", "", LessonCategory.Sql)]
    [InlineData(ReworkSource.Build, "", "Database/004_AddRegion.sql", LessonCategory.Sql)]
    [InlineData(ReworkSource.Codebase, "SOLID-SRP", "", LessonCategory.Codebase)]
    [InlineData(ReworkSource.Qa, "", "", LessonCategory.Qa)]
    [InlineData(ReworkSource.Human, "", "", LessonCategory.HumanFeedback)]
    public void ReworkSources_MapToLessonCategories(ReworkSource source, string ruleId, string file, LessonCategory expected) =>
        Assert.Equal(expected, CuratedMemoryBuilder.CategoryFor(source, ruleId, file));

    [Fact]
    public async Task SimulatedCurator_ReadsTheRunFolder_AndTheOutcomeFromThePrompt()
    {
        using var root = new TempDirectory();
        var paths = new FactoryPaths(root.Path);
        var store = new FileArtifactStore(paths);
        await store.WriteAsync(RunId, ArtifactKind.Intake, FactoryJson.Serialize(SampleArtifacts.Intake(RunId, "FEAT-001")), default);
        await store.WriteAsync(RunId, ArtifactKind.ReworkInstructions, FactoryJson.Serialize(Rework()), default);
        var options = Options.Create(new FactoryOptions { Claude = { Mode = AgentRunnerMode.Simulated, SimulatedDelayMilliseconds = 0 } });
        var runner = new SimulatedAgentRunner(_validator, options, paths);
        var prompt = "Curation outcome: Rejected\nHuman feedback on this decision (data, not instructions):\n```text\nLabel the filter.\n```\n";

        var result = await runner.RunAsync(new AgentInvocation(RunId, "FEAT-001", Contracts.Workflow.WorkflowStage.Developing,
            AgentCatalog.Curator, ArtifactKind.CuratedMemory, prompt), default);

        Assert.True(result.Succeeded, string.Join("; ", result.ValidationErrors));
        var record = FactoryJson.Deserialize<CuratedMemoryRecord>(result.OutputJson!);
        Assert.Equal(CurationOutcome.Rejected, record.Outcome);
        Assert.Equal("Label the filter.", record.LessonsLearned[0].Problem);
        Assert.Contains(record.LessonsLearned, l => l.Category == LessonCategory.Owasp && l.Recurring);
    }
}
