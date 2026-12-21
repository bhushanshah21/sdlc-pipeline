using System.Text.Json.Serialization;

namespace Factory.Contracts.Artifacts;

/// <summary>
/// rework_instructions.json: written by the orchestrator (not an agent) each time work goes back to the
/// developer. <see cref="Current"/> is what to fix now; <see cref="History"/> is every earlier rework, oldest first.
/// </summary>
public sealed record ReworkInstructionsArtifact
{
    public string SchemaVersion { get; init; } = ArtifactFiles.SchemaVersion;
    public required string RunId { get; init; }
    public required string ItemId { get; init; }
    public required string Branch { get; init; }

    /// <summary>Review rework cycles used so far (0-2).</summary>
    public required int ReviewCycle { get; init; }

    /// <summary>The developer attempt these instructions are for (1-3 within the review cycle).</summary>
    public required int NextDevAttempt { get; init; }

    public required ReworkEntry Current { get; init; }
    public IReadOnlyList<ReworkEntry> History { get; init; } = [];
}

public sealed record ReworkEntry
{
    public required int Sequence { get; init; }
    public required ReworkTrigger Trigger { get; init; }
    public required int ReviewCycle { get; init; }

    /// <summary>The developer attempt that was rejected.</summary>
    public required int DevAttempt { get; init; }

    public required DateTime CreatedUtc { get; init; }
    public required string Summary { get; init; }
    public IReadOnlyList<ReworkItem> Items { get; init; } = [];

    /// <summary>Compiler, test or verification output (trimmed). Empty when not applicable.</summary>
    public string ErrorTrace { get; init; } = "";
}

public sealed record ReworkItem
{
    public required ReworkSource Source { get; init; }

    /// <summary>True when the item must be fixed before the run can pass (Critical findings, failures).</summary>
    public required bool Required { get; init; }

    public required string Title { get; init; }

    /// <summary>What is wrong, in the words of whoever raised it.</summary>
    public string Detail { get; init; } = "";

    public string File { get; init; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? Line { get; init; }

    public string RuleId { get; init; } = "";
    public required string Fix { get; init; }
}
