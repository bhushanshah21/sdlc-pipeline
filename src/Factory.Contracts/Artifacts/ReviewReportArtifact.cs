namespace Factory.Contracts.Artifacts;

/// <summary>
/// 05_review.json: the combined output of the parallel Codebase, Security and UI/UX reviewers.
/// Each reviewer returns a report with its own category; the orchestrator merges them.
/// </summary>
public sealed record ReviewReportArtifact
{
    public string SchemaVersion { get; init; } = ArtifactFiles.SchemaVersion;
    public required string RunId { get; init; }
    public required int Cycle { get; init; }
    public required ReviewVerdict OverallVerdict { get; init; }
    public required IReadOnlyList<ReviewCategoryReport> Categories { get; init; }
}

public sealed record ReviewCategoryReport
{
    public required ReviewCategory Category { get; init; }
    public required ReviewVerdict Verdict { get; init; }
    public IReadOnlyList<ReviewFinding> Findings { get; init; } = [];
}

public sealed record ReviewFinding
{
    public required string Id { get; init; }
    public required FindingSeverity Severity { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public string? File { get; init; }
    public int? Line { get; init; }
    public string Recommendation { get; init; } = "";
}
