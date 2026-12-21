using System.Text.Json.Serialization;

namespace Factory.Contracts.Artifacts;

/// <summary>
/// 05_review.json (one reviewer) and 05_combined_review.json (all three merged by the orchestrator).
/// Each reviewer returns a report with its own category; the orchestrator merges them.
/// </summary>
public sealed record ReviewReportArtifact
{
    public string SchemaVersion { get; init; } = ArtifactFiles.SchemaVersion;
    public required string RunId { get; init; }
    public required int Cycle { get; init; }

    /// <summary>The commit every reviewer audited.</summary>
    public required string CommitSha { get; init; }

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
    public required ReviewSeverity Severity { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }

    /// <summary>Path relative to workspace/ (or a screenshot path for visual findings).</summary>
    public required string File { get; init; }

    /// <summary>1-based line, or null when the finding is not tied to one line (e.g. a screenshot).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required int? Line { get; init; }

    /// <summary>Concrete fix instructions for the developer.</summary>
    public required string Recommendation { get; init; }

    /// <summary>Rule reference such as "OWASP-A03", "WCAG-1.4.3" or "EFCORE-N+1".</summary>
    public string RuleId { get; init; } = "";

    /// <summary>Device the finding was seen on (UI/UX findings only).</summary>
    public DeviceKind? Device { get; init; }
}
