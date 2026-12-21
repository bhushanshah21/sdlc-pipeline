namespace Factory.Contracts.Artifacts;

/// <summary>The hand-off artifacts exchanged between agents, plus the orchestrator's rework instructions.</summary>
public enum ArtifactKind
{
    Intake = 1,
    Plan = 2,
    DevResult = 3,
    QaReport = 4,
    Review = 5,
    ReworkInstructions = 6,
}

public static class ArtifactFiles
{
    public const string SchemaVersion = "1.0";

    /// <summary>File name written to .sdlc/runs/&lt;runId&gt;/ for each artifact.</summary>
    public static string FileName(this ArtifactKind kind) => kind switch
    {
        ArtifactKind.Intake => "01_intake.json",
        ArtifactKind.Plan => "02_plan.json",
        ArtifactKind.DevResult => "03_dev_result.json",
        ArtifactKind.QaReport => "04_qa_report.json",
        ArtifactKind.Review => "05_combined_review.json",
        ArtifactKind.ReworkInstructions => "rework_instructions.json",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>JSON Schema file name in .sdlc/schemas/ for each artifact.</summary>
    public static string SchemaFileName(this ArtifactKind kind) => kind switch
    {
        ArtifactKind.Intake => "01_intake.schema.json",
        ArtifactKind.Plan => "02_plan.schema.json",
        ArtifactKind.DevResult => "03_dev_result.schema.json",
        ArtifactKind.QaReport => "04_qa_report.schema.json",
        ArtifactKind.Review => "05_review.schema.json",
        ArtifactKind.ReworkInstructions => "06_rework_instructions.schema.json",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>File name of one reviewer's own output, e.g. 05_review_security.json.</summary>
    public static string ReviewerFileName(ReviewCategory category) =>
        $"05_review_{category.ToString().ToLowerInvariant()}.json";

    public static Type ClrType(this ArtifactKind kind) => kind switch
    {
        ArtifactKind.Intake => typeof(IntakeArtifact),
        ArtifactKind.Plan => typeof(PlanArtifact),
        ArtifactKind.DevResult => typeof(DevResultArtifact),
        ArtifactKind.QaReport => typeof(QaReportArtifact),
        ArtifactKind.Review => typeof(ReviewReportArtifact),
        ArtifactKind.ReworkInstructions => typeof(ReworkInstructionsArtifact),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
