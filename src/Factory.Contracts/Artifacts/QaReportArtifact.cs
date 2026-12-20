namespace Factory.Contracts.Artifacts;

/// <summary>04_qa_report.json: the QA Agent's verdict on a development attempt, with the multi-device audit.</summary>
public sealed record QaReportArtifact
{
    public string SchemaVersion { get; init; } = ArtifactFiles.SchemaVersion;
    public required string RunId { get; init; }
    public required int Attempt { get; init; }
    public required QaVerdict Verdict { get; init; }

    /// <summary>The commit QA tested (from 03_dev_result.json).</summary>
    public required string CommitSha { get; init; }

    public required int TestsRun { get; init; }
    public required int TestsPassed { get; init; }
    public required int TestsFailed { get; init; }
    public IReadOnlyList<QaFailure> Failures { get; init; } = [];

    /// <summary>Destructive-DDL scan of every SQL script and migration the attempt touched.</summary>
    public IReadOnlyList<MigrationCheck> MigrationChecks { get; init; } = [];

    /// <summary>True when the target Blazor app started and answered HTTP requests.</summary>
    public required bool AppStarted { get; init; }

    /// <summary>Folder (relative to .sdlc/runs/&lt;runId&gt;/) holding screenshots/ and ui-audit-report.json.</summary>
    public required string AuditDirectory { get; init; }

    public IReadOnlyList<DeviceScreenshot> Screenshots { get; init; } = [];
    public IReadOnlyList<AccessibilityFinding> Accessibility { get; init; } = [];
    public string ReworkInstructions { get; init; } = "";
}

public sealed record QaFailure
{
    public required string Test { get; init; }
    public required string Message { get; init; }
    public required FindingSeverity Severity { get; init; }
}

public sealed record MigrationCheck
{
    public required string File { get; init; }
    public required bool Destructive { get; init; }
    public IReadOnlyList<string> Statements { get; init; } = [];
}

/// <summary>One full-page screenshot. <see cref="Path"/> is relative to .sdlc/runs/&lt;runId&gt;/.</summary>
public sealed record DeviceScreenshot
{
    public required string Route { get; init; }
    public required DeviceKind Device { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required string Path { get; init; }
    public required bool HorizontalOverflow { get; init; }
    public int UndersizedTouchTargets { get; init; }
}

/// <summary>One axe-core WCAG 2.1 AA violation on one route and device.</summary>
public sealed record AccessibilityFinding
{
    public required string Route { get; init; }
    public required DeviceKind Device { get; init; }
    public required string RuleId { get; init; }
    public required AccessibilityImpact Impact { get; init; }
    public IReadOnlyList<string> Wcag { get; init; } = [];
    public required string Description { get; init; }
    public string HelpUrl { get; init; } = "";
    public int NodeCount { get; init; }
}
