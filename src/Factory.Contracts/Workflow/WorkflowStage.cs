namespace Factory.Contracts.Workflow;

/// <summary>
/// Every stage a work item passes through in the software factory.
/// The numeric values are persisted and must never be reordered.
/// </summary>
public enum WorkflowStage
{
    Intake = 0,
    Planning = 1,
    AwaitingPlanApproval = 2,
    Developing = 3,
    QaTesting = 4,
    ParallelReview = 5,
    AwaitingPrApproval = 6,
    Completed = 7,
    Failed = 8,

    /// <summary>The Designer Agent turns the approved plan into HTML mockups (UI work only). Added after Failed: values never move.</summary>
    Designing = 9,

    /// <summary>A human approves the mockups, or rejects them with feedback, before any code is written.</summary>
    AwaitingDesignApproval = 10,
}

public static class WorkflowStageExtensions
{
    /// <summary>Stages where a human must approve or reject before the run can continue.</summary>
    public static bool IsApprovalGate(this WorkflowStage stage) =>
        stage is WorkflowStage.AwaitingPlanApproval or WorkflowStage.AwaitingDesignApproval or WorkflowStage.AwaitingPrApproval;

    /// <summary>Stages that end a run.</summary>
    public static bool IsTerminal(this WorkflowStage stage) =>
        stage is WorkflowStage.Completed or WorkflowStage.Failed;

    /// <summary>Stages that are executed by one or more agents.</summary>
    public static bool IsAgentStage(this WorkflowStage stage) =>
        stage is WorkflowStage.Intake or WorkflowStage.Planning or WorkflowStage.Designing or WorkflowStage.Developing
            or WorkflowStage.QaTesting or WorkflowStage.ParallelReview;

    /// <summary>Human-friendly label for dashboards and logs.</summary>
    public static string ToDisplayName(this WorkflowStage stage) => stage switch
    {
        WorkflowStage.Intake => "Intake",
        WorkflowStage.Planning => "Planning",
        WorkflowStage.AwaitingPlanApproval => "Awaiting Plan Approval",
        WorkflowStage.Designing => "Designing",
        WorkflowStage.AwaitingDesignApproval => "Awaiting Design Approval",
        WorkflowStage.Developing => "Developing",
        WorkflowStage.QaTesting => "QA Testing",
        WorkflowStage.ParallelReview => "Parallel Review",
        WorkflowStage.AwaitingPrApproval => "Awaiting PR Approval",
        WorkflowStage.Completed => "Completed",
        WorkflowStage.Failed => "Failed",
        _ => stage.ToString(),
    };

    /// <summary>The ordered "happy path" shown on the Kanban board. Designing and its gate only apply to UI work.</summary>
    public static IReadOnlyList<WorkflowStage> PipelineOrder { get; } =
    [
        WorkflowStage.Intake,
        WorkflowStage.Planning,
        WorkflowStage.AwaitingPlanApproval,
        WorkflowStage.Designing,
        WorkflowStage.AwaitingDesignApproval,
        WorkflowStage.Developing,
        WorkflowStage.QaTesting,
        WorkflowStage.ParallelReview,
        WorkflowStage.AwaitingPrApproval,
        WorkflowStage.Completed,
    ];
}
