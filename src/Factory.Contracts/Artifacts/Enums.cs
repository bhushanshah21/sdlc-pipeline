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
