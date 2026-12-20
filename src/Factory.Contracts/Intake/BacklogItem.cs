namespace Factory.Contracts.Intake;

/// <summary>
/// A raw work item from any intake source (local Markdown today, Jira or Freshdesk via MCP later).
/// Agents never depend on where it came from; they only see this shape.
/// </summary>
public sealed record BacklogItem
{
    /// <summary>Stable id from the source system, e.g. FEAT-001 or a Jira key.</summary>
    public required string Id { get; init; }

    public required string Title { get; init; }

    /// <summary>feature, bug, chore or spike, exactly as written at the source.</summary>
    public required string Type { get; init; }

    /// <summary>critical, high, medium or low, exactly as written at the source.</summary>
    public required string Priority { get; init; }

    /// <summary>Source status, normalised to <see cref="BacklogStatus"/> values.</summary>
    public required string Status { get; init; }

    /// <summary>The Markdown body (frontmatter removed).</summary>
    public required string Description { get; init; }

    /// <summary>Name of the provider that produced the item, e.g. "markdown".</summary>
    public required string Source { get; init; }

    /// <summary>A path or URL that identifies the item at its source.</summary>
    public required string SourceReference { get; init; }

    /// <summary>Any extra frontmatter or custom fields, kept as strings.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>();

    public DateTime? LastModifiedUtc { get; init; }
}

/// <summary>The status values every provider maps its own workflow onto.</summary>
public static class BacklogStatus
{
    public const string Pending = "pending";
    public const string InProgress = "in-progress";
    public const string Completed = "completed";

    public static string Normalise(string? raw) => raw?.Trim().ToUpperInvariant() switch
    {
        null or "" or "PENDING" or "NEW" or "OPEN" or "TODO" or "READY" => Pending,
        "IN-PROGRESS" or "IN_PROGRESS" or "INPROGRESS" or "IN PROGRESS" or "ACTIVE" => InProgress,
        "COMPLETED" or "DONE" or "CLOSED" or "RESOLVED" => Completed,
        _ => raw.Trim().ToLowerInvariant(),
    };
}
