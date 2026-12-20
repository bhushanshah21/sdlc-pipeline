namespace Factory.Orchestrator.Intake;

/// <summary>Request from the dashboard's quick-create form.</summary>
public sealed record NewBacklogItem(string Type, string Priority, string Title, string Description, string? Id = null);

/// <summary>Optional capability: providers that can create items (the Markdown provider can; Jira would map this to an issue create).</summary>
public interface IBacklogAuthoring
{
    Task<string> CreateItemAsync(NewBacklogItem item, CancellationToken cancellationToken = default);
}

/// <summary>Optional capability: providers that can tell the dashboard their contents changed.</summary>
public interface IBacklogChangeSource
{
    event EventHandler? BacklogChanged;
}
