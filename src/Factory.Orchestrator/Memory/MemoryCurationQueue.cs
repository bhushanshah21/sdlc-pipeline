using System.Threading.Channels;

namespace Factory.Orchestrator.Memory;

/// <summary>Hands curation ids (rows in factory.MemoryCurations) to the background curator.</summary>
public interface IMemoryCurationQueue
{
    void Enqueue(Guid curationId);

    IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken cancellationToken);
}

public sealed class ChannelMemoryCurationQueue : IMemoryCurationQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });

    public void Enqueue(Guid curationId) => _channel.Writer.TryWrite(curationId);

    public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken cancellationToken) => _channel.Reader.ReadAllAsync(cancellationToken);
}
