namespace Factory.Contracts.Artifacts;

/// <summary>04_qa_report.json: the QA Agent's verdict on a development attempt.</summary>
public sealed record QaReportArtifact
{
    public string SchemaVersion { get; init; } = ArtifactFiles.SchemaVersion;
    public required string RunId { get; init; }
    public required int Attempt { get; init; }
    public required QaVerdict Verdict { get; init; }
    public required int TestsRun { get; init; }
    public required int TestsPassed { get; init; }
    public required int TestsFailed { get; init; }
    public IReadOnlyList<QaFailure> Failures { get; init; } = [];
    public string ReworkInstructions { get; init; } = "";
}

public sealed record QaFailure
{
    public required string Test { get; init; }
    public required string Message { get; init; }
    public required FindingSeverity Severity { get; init; }
}
