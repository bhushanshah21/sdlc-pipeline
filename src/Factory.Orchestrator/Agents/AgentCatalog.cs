using Factory.Contracts.Artifacts;
using Factory.Contracts.Workflow;

namespace Factory.Orchestrator.Agents;

/// <summary>Which agent (by .claude/agents/&lt;name&gt;.md) runs each stage, and what it must return.</summary>
public static class AgentCatalog
{
    public const string Intake = "intake";
    public const string Planner = "planner";

    /// <summary>Turns an approved plan for UI work into HTML mockups built only from the project's design tokens.</summary>
    public const string Designer = "designer";
    public const string Developer = "developer";
    public const string Qa = "qa";
    public const string CodebaseReviewer = "reviewer-codebase";
    public const string SecurityReviewer = "reviewer-security";
    public const string UiUxReviewer = "reviewer-uiux";

    /// <summary>Runs after a human PR decision (not a workflow stage); returns 06_curated_memory.json.</summary>
    public const string Curator = "curator";

    public static IReadOnlyList<(string Agent, ReviewCategory Category)> Reviewers { get; } =
    [
        (CodebaseReviewer, ReviewCategory.Codebase),
        (SecurityReviewer, ReviewCategory.Security),
        (UiUxReviewer, ReviewCategory.UiUx),
    ];

    public static (string Agent, ArtifactKind Output) ForStage(WorkflowStage stage) => stage switch
    {
        WorkflowStage.Intake => (Intake, ArtifactKind.Intake),
        WorkflowStage.Planning => (Planner, ArtifactKind.Plan),
        WorkflowStage.Designing => (Designer, ArtifactKind.Design),
        WorkflowStage.Developing => (Developer, ArtifactKind.DevResult),
        WorkflowStage.QaTesting => (Qa, ArtifactKind.QaReport),
        WorkflowStage.ParallelReview => (CodebaseReviewer, ArtifactKind.Review),
        _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "Stage is not run by an agent."),
    };
}
