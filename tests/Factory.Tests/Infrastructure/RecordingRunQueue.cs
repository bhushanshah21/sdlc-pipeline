using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Factory.Orchestrator.Workflow;

namespace Factory.Tests.Infrastructure;

public sealed class RecordingRunQueue : IRunQueue
{
    public ConcurrentQueue<Guid> Enqueued { get; } = new();

    public void Enqueue(Guid runId) => Enqueued.Enqueue(runId);

    public async IAsyncEnumerable<Guid> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        yield break;
    }
}
