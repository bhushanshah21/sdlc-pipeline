namespace Factory.Contracts.Artifacts;

/// <summary>03_dev_result.json: what the Developer Agent changed in workspace/ on one attempt.</summary>
public sealed record DevResultArtifact
{
    public string SchemaVersion { get; init; } = ArtifactFiles.SchemaVersion;
    public required string RunId { get; init; }
    public required int Attempt { get; init; }
    public required DevStatus Status { get; init; }
    public required string Summary { get; init; }

    /// <summary>Feature branch the change was committed on, e.g. feat/FEAT-001.</summary>
    public required string Branch { get; init; }

    /// <summary>Commit the reviewers audit. Empty when nothing could be committed (failed build).</summary>
    public required string CommitSha { get; init; }

    public required IReadOnlyList<ChangedFile> ChangedFiles { get; init; }
    public IReadOnlyList<MigrationInfo> Migrations { get; init; } = [];
    public required bool BuildSucceeded { get; init; }
    public required bool TestsSucceeded { get; init; }
    public int TestsRun { get; init; }
    public int TestsFailed { get; init; }
    public int TestsAdded { get; init; }

    /// <summary>Compiler or test error output (trimmed). Empty when build and tests passed.</summary>
    public string ErrorTrace { get; init; } = "";

    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>True when the attempt is good enough to hand to QA.</summary>
    public bool IsSuccessful() => Status != DevStatus.Failed && BuildSucceeded && TestsSucceeded;
}

public sealed record ChangedFile
{
    public required string Path { get; init; }
    public required ChangeType ChangeType { get; init; }
    public required string Description { get; init; }
}

public sealed record MigrationInfo
{
    public required string Name { get; init; }
    public required bool Idempotent { get; init; }
}
