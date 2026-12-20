namespace Factory.Contracts.Artifacts;

/// <summary>02_plan.json: the Planner Agent's implementation plan, reviewed by a human before development.</summary>
public sealed record PlanArtifact
{
    public string SchemaVersion { get; init; } = ArtifactFiles.SchemaVersion;
    public required string RunId { get; init; }
    public required string ItemId { get; init; }
    public required string Summary { get; init; }
    public required Complexity EstimatedComplexity { get; init; }
    public IReadOnlyList<ImpactedComponent> ImpactedComponents { get; init; } = [];
    public IReadOnlyList<ImpactedTable> ImpactedTables { get; init; } = [];
    public IReadOnlyList<ImpactedReport> ImpactedReports { get; init; } = [];
    public required IReadOnlyList<PlanTask> Tasks { get; init; }
    public IReadOnlyList<string> Risks { get; init; } = [];
    public IReadOnlyList<ClarifyingQuestion> ClarifyingQuestions { get; init; } = [];
    public required string TestStrategy { get; init; }
}

public sealed record ImpactedComponent
{
    public required string Path { get; init; }
    public required StackLayer Layer { get; init; }
    public required ChangeType ChangeType { get; init; }
    public required string Description { get; init; }
}

public sealed record ImpactedTable
{
    public string Schema { get; init; } = "dbo";
    public required string Name { get; init; }
    public required ChangeType ChangeType { get; init; }
    public required string Description { get; init; }
}

public sealed record ImpactedReport
{
    public required string Path { get; init; }
    public required ReportKind Kind { get; init; }
    public required ChangeType ChangeType { get; init; }
    public required string Description { get; init; }
}

public sealed record PlanTask
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public required StackLayer Layer { get; init; }
    public IReadOnlyList<string> DependsOn { get; init; } = [];
}

public sealed record ClarifyingQuestion
{
    public required string Question { get; init; }
    public required string Reason { get; init; }
    public required bool Blocking { get; init; }
}
