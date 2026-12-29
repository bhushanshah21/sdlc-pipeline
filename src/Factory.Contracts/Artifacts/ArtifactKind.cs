namespace Factory.Contracts.Artifacts;

/// <summary>The hand-off artifacts exchanged between agents, plus the orchestrator's rework and memory files.</summary>
public enum ArtifactKind
{
    Intake = 1,
    Plan = 2,
    DevResult = 3,
    QaReport = 4,
    Review = 5,
    ReworkInstructions = 6,

    /// <summary>00_memory_context.json: what pre-flight recall found in episodic memory (written by the orchestrator).</summary>
    MemoryContext = 7,

    /// <summary>06_curated_memory.json: the Memory Curator Agent's output after a human PR decision.</summary>
    CuratedMemory = 8,

    /// <summary>02_design.json: the Designer Agent's screens, states and fields, with HTML mockups in design/rev-&lt;n&gt;/.</summary>
    Design = 9,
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
        ArtifactKind.MemoryContext => "00_memory_context.json",
        ArtifactKind.CuratedMemory => "06_curated_memory.json",
        ArtifactKind.Design => "02_design.json",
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
        ArtifactKind.MemoryContext => "00_memory_context.schema.json",
        ArtifactKind.CuratedMemory => "06_curated_memory.schema.json",
        ArtifactKind.Design => "02_design.schema.json",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>File name of one reviewer's own output, e.g. 05_review_security.json.</summary>
    public static string ReviewerFileName(ReviewCategory category) =>
        $"05_review_{category.ToString().ToLowerInvariant()}.json";

    /// <summary>File name of one curation, e.g. 06_curated_memory_rejected_2.json. The latest is also saved as 06_curated_memory.json.</summary>
    public static string CurationFileName(CurationOutcome outcome, int sequence) =>
        $"06_curated_memory_{outcome.ToString().ToLowerInvariant()}_{sequence}.json";

    public static Type ClrType(this ArtifactKind kind) => kind switch
    {
        ArtifactKind.Intake => typeof(IntakeArtifact),
        ArtifactKind.Plan => typeof(PlanArtifact),
        ArtifactKind.DevResult => typeof(DevResultArtifact),
        ArtifactKind.QaReport => typeof(QaReportArtifact),
        ArtifactKind.Review => typeof(ReviewReportArtifact),
        ArtifactKind.ReworkInstructions => typeof(ReworkInstructionsArtifact),
        ArtifactKind.MemoryContext => typeof(MemoryContextArtifact),
        ArtifactKind.CuratedMemory => typeof(CuratedMemoryRecord),
        ArtifactKind.Design => typeof(DesignArtifact),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
