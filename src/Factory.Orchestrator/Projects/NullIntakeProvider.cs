using Factory.Contracts.Intake;

namespace Factory.Orchestrator.Projects;

/// <summary>An intake source with no items, for contexts that only need paths.</summary>
public sealed class NullIntakeProvider : IIntakeProvider
{
    public static NullIntakeProvider Instance { get; } = new();

    public string Name => "none";

    public Task<IReadOnlyList<BacklogItem>> GetPendingItemsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<BacklogItem>>([]);

    public Task<BacklogItem?> GetItemAsync(string itemId, CancellationToken cancellationToken = default) => Task.FromResult<BacklogItem?>(null);

    public Task MarkInProgressAsync(string itemId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task MarkCompletedAsync(string itemId, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
