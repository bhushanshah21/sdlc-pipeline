using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Orchestrator.Configuration;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Agents;

/// <summary>
/// Demo runner (Factory:Claude:Mode = Simulated): returns canned, schema-valid artifacts so the
/// dashboard and state machine can be exercised end to end without the Claude Code CLI.
/// </summary>
public sealed class SimulatedAgentRunner(IArtifactSchemaValidator validator, IOptions<FactoryOptions> options) : IAgentRunner
{
    public async Task<AgentRunResult> RunAsync(AgentInvocation invocation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var delay = options.Value.Claude.SimulatedDelayMilliseconds;
        if (delay > 0)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        var json = invocation.OutputKind switch
        {
            ArtifactKind.Intake => FactoryJson.Serialize(SampleArtifacts.Intake(invocation.RunId, invocation.ItemId)),
            ArtifactKind.Plan => FactoryJson.Serialize(SampleArtifacts.Plan(invocation.RunId, invocation.ItemId)),
            ArtifactKind.DevResult => FactoryJson.Serialize(SampleArtifacts.DevResult(invocation.RunId, invocation.Attempt)),
            ArtifactKind.QaReport => FactoryJson.Serialize(SampleArtifacts.QaReport(invocation.RunId, invocation.Attempt, QaVerdict.Pass)),
            ArtifactKind.Review => FactoryJson.Serialize(SampleArtifacts.Review(invocation.RunId, invocation.Attempt,
                CategoryFor(invocation.AgentName), ReviewVerdict.Approved)),
            _ => throw new ArgumentOutOfRangeException(nameof(invocation)),
        };

        var validation = validator.Validate(invocation.OutputKind, json);
        return new AgentRunResult
        {
            Succeeded = validation.IsValid,
            OutputJson = json,
            ValidationErrors = validation.Errors,
            FailureKind = validation.IsValid ? AgentFailureKind.None : AgentFailureKind.SchemaViolation,
            Error = validation.IsValid ? null : "Simulated artifact broke its schema.",
            Duration = TimeSpan.FromMilliseconds(delay),
            Usage = new AgentUsage(1200, 400, 0, 0, 0m),
            SessionId = "simulated",
        };
    }

    private static ReviewCategory CategoryFor(string agentName) => agentName switch
    {
        _ when agentName.EndsWith("security", StringComparison.OrdinalIgnoreCase) => ReviewCategory.Security,
        _ when agentName.EndsWith("uiux", StringComparison.OrdinalIgnoreCase) => ReviewCategory.UiUx,
        _ => ReviewCategory.Codebase,
    };
}

/// <summary>Valid example artifacts, shared by the simulated runner and the tests.</summary>
public static class SampleArtifacts
{
    public static IntakeArtifact Intake(Guid runId, string itemId) => new()
    {
        RunId = runId.ToString("D"),
        ItemId = itemId,
        Source = "markdown",
        ItemType = WorkItemType.Feature,
        Priority = WorkItemPriority.High,
        Title = $"{itemId} (simulated intake)",
        Summary = "Simulated intake summary for pipeline demos.",
        AcceptanceCriteria = ["The change is visible in the dashboard."],
        AffectedLayers = [StackLayer.Blazor, StackLayer.Sql],
        DuplicateCheck = new DuplicateCheck { IsDuplicate = false, Notes = "No overlapping runs found." },
        ClassificationRationale = "Simulated: UI page plus a SQL query change.",
    };

    public static PlanArtifact Plan(Guid runId, string itemId) => new()
    {
        RunId = runId.ToString("D"),
        ItemId = itemId,
        Summary = "Simulated plan.",
        EstimatedComplexity = Complexity.Medium,
        ImpactedComponents =
        [
            new ImpactedComponent { Path = "SampleApp/Components/Pages/Sales.razor", Layer = StackLayer.Blazor, ChangeType = ChangeType.Modify, Description = "Add filter." },
        ],
        ImpactedTables =
        [
            new ImpactedTable { Schema = "sales", Name = "SalesOrder", ChangeType = ChangeType.Modify, Description = "Read only." },
        ],
        Tasks =
        [
            new PlanTask { Id = "T1", Title = "Add filter", Description = "Add a region filter to the Sales page.", Layer = StackLayer.Blazor },
        ],
        Risks = ["None (simulated)."],
        TestStrategy = "bUnit test for the filter; integration test for the query.",
    };

    public static DevResultArtifact DevResult(Guid runId, int attempt) => new()
    {
        RunId = runId.ToString("D"),
        Attempt = Math.Clamp(attempt, 1, 3),
        Status = DevStatus.Succeeded,
        Summary = "Simulated development result.",
        ChangedFiles =
        [
            new ChangedFile { Path = "SampleApp/Components/Pages/Sales.razor", ChangeType = ChangeType.Modify, Description = "Added filter." },
        ],
        BuildSucceeded = true,
        TestsAdded = 1,
    };

    public static QaReportArtifact QaReport(Guid runId, int attempt, QaVerdict verdict) => new()
    {
        RunId = runId.ToString("D"),
        Attempt = Math.Clamp(attempt, 1, 3),
        Verdict = verdict,
        TestsRun = 10,
        TestsPassed = verdict == QaVerdict.Pass ? 10 : 9,
        TestsFailed = verdict == QaVerdict.Pass ? 0 : 1,
        Failures = verdict == QaVerdict.Pass
            ? []
            : [new QaFailure { Test = "SalesFilterTests.FiltersByRegion", Message = "Expected 3 rows, got 0.", Severity = FindingSeverity.High }],
        ReworkInstructions = verdict == QaVerdict.Pass ? "" : "Fix the region filter predicate.",
    };

    public static ReviewReportArtifact Review(Guid runId, int cycle, ReviewCategory category, ReviewVerdict verdict) => new()
    {
        RunId = runId.ToString("D"),
        Cycle = Math.Clamp(cycle, 1, 3),
        OverallVerdict = verdict,
        Categories =
        [
            new ReviewCategoryReport
            {
                Category = category,
                Verdict = verdict,
                Findings = verdict == ReviewVerdict.Approved
                    ? []
                    : [new ReviewFinding { Id = $"{category}-1", Severity = FindingSeverity.Medium, Title = "Needs work", Description = "Simulated finding.", File = "SampleApp/Program.cs", Line = 10, Recommendation = "Fix it." }],
            },
        ],
    };
}
