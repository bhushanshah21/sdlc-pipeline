using System.Text.Json.Serialization;

namespace Factory.Contracts.Artifacts;

public enum WorkItemType { Feature, Bug, Chore, Spike }

public enum WorkItemPriority { Critical, High, Medium, Low }

/// <summary>Layers of the target enterprise stack an item can touch.</summary>
public enum StackLayer
{
    Blazor,
    [JsonStringEnumMemberName("SQL")] Sql,
    [JsonStringEnumMemberName("SSRS")] Ssrs,
    [JsonStringEnumMemberName("PowerBI")] PowerBi,
}

public enum ChangeType { Create, Modify, Delete }

public enum Complexity { Low, Medium, High }

public enum ReportKind
{
    [JsonStringEnumMemberName("SSRS")] Ssrs,
    [JsonStringEnumMemberName("PowerBI")] PowerBi,
}

public enum DevStatus { Succeeded, Partial, Failed }

public enum QaVerdict { Pass, Fail }

public enum ReviewCategory { Codebase, Security, UiUx }

public enum ReviewVerdict { Approved, ChangesRequested }

public enum FindingSeverity { Info, Low, Medium, High, Critical }

/// <summary>Severity of a reviewer finding. Any Critical finding sends the run back to development.</summary>
public enum ReviewSeverity { Critical, Warning, Suggestion }

/// <summary>The three device viewports the QA audit captures.</summary>
public enum DeviceKind { Desktop, Tablet, Mobile }

/// <summary>axe-core impact levels, PascalCase.</summary>
public enum AccessibilityImpact { Critical, Serious, Moderate, Minor }

/// <summary>What sent a run back to the developer.</summary>
public enum ReworkTrigger { DevFailure, BuildVerification, QaFailure, ReviewCritical, PrRejected }

/// <summary>Who raised a rework item.</summary>
public enum ReworkSource { Developer, Build, Qa, Codebase, Security, UiUx, Human }

/// <summary>Which human PR decision a curation records. Only Approved runs enter factory_completed_runs.</summary>
public enum CurationOutcome { Approved, Rejected }

/// <summary>The stage pre-flight recall ran before.</summary>
public enum MemoryRecallStage { Intake, Planning }

/// <summary>What a lesson learned is about, so recall can surface recurring OWASP, ADA and SQL causes.</summary>
public enum LessonCategory { HumanFeedback, Owasp, Accessibility, Sql, Codebase, Build, Qa }
