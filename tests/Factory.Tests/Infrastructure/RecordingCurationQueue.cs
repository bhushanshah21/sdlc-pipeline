using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Factory.Orchestrator.Memory;

namespace Factory.Tests.Infrastructure;

public sealed class RecordingCurationQueue : IMemoryCurationQueue
{
    public ConcurrentQueue<Guid> Enqueued { get; } = new();

    public void Enqueue(Guid curationId) => Enqueued.Enqueue(curationId);

    public async IAsyncEnumerable<Guid> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        yield break;
    }
}
