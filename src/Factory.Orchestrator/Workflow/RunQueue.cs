using System.Threading.Channels;

namespace Factory.Orchestrator.Workflow;

/// <summary>Hands run ids to the background worker.</summary>
public interface IRunQueue
{
    void Enqueue(Guid runId);

    IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken cancellationToken);
}

public sealed class ChannelRunQueue : IRunQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });

    public void Enqueue(Guid runId) => _channel.Writer.TryWrite(runId);

    public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken cancellationToken) => _channel.Reader.ReadAllAsync(cancellationToken);
}

/// <summary>Lets dashboard components re-render the moment a run changes.</summary>
public interface IRunNotifier
{
    event EventHandler<Guid>? RunChanged;

    void Notify(Guid runId);
}

public sealed class RunNotifier : IRunNotifier
{
    public event EventHandler<Guid>? RunChanged;

    public void Notify(Guid runId) => RunChanged?.Invoke(this, runId);
}
