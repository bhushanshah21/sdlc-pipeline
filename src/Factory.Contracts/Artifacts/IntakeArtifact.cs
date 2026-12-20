namespace Factory.Contracts.Artifacts;

/// <summary>01_intake.json: the Intake Agent's normalised view of one backlog item.</summary>
public sealed record IntakeArtifact
{
    public string SchemaVersion { get; init; } = ArtifactFiles.SchemaVersion;
    public required string RunId { get; init; }
    public required string ItemId { get; init; }
    public required string Source { get; init; }
    public required WorkItemType ItemType { get; init; }
    public required WorkItemPriority Priority { get; init; }
    public required string Title { get; init; }
    public required string Summary { get; init; }
    public IReadOnlyList<string> AcceptanceCriteria { get; init; } = [];
    public required IReadOnlyList<StackLayer> AffectedLayers { get; init; }
    public required DuplicateCheck DuplicateCheck { get; init; }
    public required string ClassificationRationale { get; init; }
}

public sealed record DuplicateCheck
{
    public required bool IsDuplicate { get; init; }
    public IReadOnlyList<string> OverlappingRunIds { get; init; } = [];
    public string Notes { get; init; } = "";
}
