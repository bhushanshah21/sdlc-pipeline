namespace Factory.Contracts.Intake;

/// <summary>
/// Source of work items for the factory. The pilot reads Markdown files from backlog/;
/// Jira and Freshdesk MCP-backed providers can replace it without touching agent contracts,
/// because agents only ever receive <see cref="BacklogItem"/> and the JSON artifacts.
/// </summary>
public interface IIntakeProvider
{
    /// <summary>Short provider name recorded on each run, e.g. "markdown", "jira".</summary>
    string Name { get; }

    /// <summary>Items that are ready to be picked up (status <see cref="BacklogStatus.Pending"/>).</summary>
    Task<IReadOnlyList<BacklogItem>> GetPendingItemsAsync(CancellationToken cancellationToken = default);

    /// <summary>Looks up one item by id, whatever its status. Returns null when it does not exist.</summary>
    Task<BacklogItem?> GetItemAsync(string itemId, CancellationToken cancellationToken = default);

    /// <summary>Tells the source that the factory has started work on the item.</summary>
    Task MarkInProgressAsync(string itemId, CancellationToken cancellationToken = default);

    /// <summary>Tells the source that the factory has finished the item.</summary>
    Task MarkCompletedAsync(string itemId, CancellationToken cancellationToken = default);
}
