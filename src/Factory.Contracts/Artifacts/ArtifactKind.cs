namespace Factory.Contracts.Artifacts;

/// <summary>The five hand-off artifacts exchanged between agents.</summary>
public enum ArtifactKind
{
    Intake = 1,
    Plan = 2,
    DevResult = 3,
    QaReport = 4,
    Review = 5,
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
        ArtifactKind.Review => "05_review.json",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>JSON Schema file name in .sdlc/schemas/ for each artifact.</summary>
    public static string SchemaFileName(this ArtifactKind kind) =>
        Path.ChangeExtension(kind.FileName(), ".schema.json");

    public static Type ClrType(this ArtifactKind kind) => kind switch
    {
        ArtifactKind.Intake => typeof(IntakeArtifact),
        ArtifactKind.Plan => typeof(PlanArtifact),
        ArtifactKind.DevResult => typeof(DevResultArtifact),
        ArtifactKind.QaReport => typeof(QaReportArtifact),
        ArtifactKind.Review => typeof(ReviewReportArtifact),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
