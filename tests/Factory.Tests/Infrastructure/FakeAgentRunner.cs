using System.Collections.Concurrent;
using Factory.Contracts.Artifacts;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Design;

namespace Factory.Tests.Infrastructure;

/// <summary>Scriptable agent runner. By default every agent succeeds with a valid sample artifact.</summary>
public sealed class FakeAgentRunner : IAgentRunner
{
    public ConcurrentQueue<AgentInvocation> Calls { get; } = new();

    /// <summary>Return a result to override the default for a call, or null to use the default.</summary>
    public Func<AgentInvocation, CancellationToken, Task<AgentRunResult?>>? Override { get; set; }

    public QaVerdict QaVerdict { get; set; } = QaVerdict.Pass;

    public ReviewVerdict ReviewVerdict { get; set; } = ReviewVerdict.Approved;

    public int CallsTo(string agent) => Calls.Count(c => c.AgentName == agent);

    public async Task<AgentRunResult> RunAsync(AgentInvocation invocation, CancellationToken cancellationToken)
    {
        Calls.Enqueue(invocation);
        if (Override is not null && await Override(invocation, cancellationToken) is { } custom)
        {
            return custom;
        }

        if (invocation.OutputKind == ArtifactKind.Design)
        {
            // Like the real designer: write the mockup files into the revision folder named in the prompt.
            var (revision, directory, sha) = SimulatedDesignPrompt.Values(invocation.Prompt);
            await SampleMockup.WriteAsync(Path.Combine(invocation.Paths!.RunDirectory(invocation.RunId), directory), cancellationToken);
            return Success(FactoryJson.Serialize(SampleMockup.Design(invocation.RunId, invocation.ItemId, revision, sha)));
        }

        object artifact = invocation.OutputKind switch
        {
            ArtifactKind.Intake => SampleArtifacts.Intake(invocation.RunId, invocation.ItemId),
            ArtifactKind.Plan => SampleArtifacts.Plan(invocation.RunId, invocation.ItemId),
            ArtifactKind.DevResult => SampleArtifacts.DevResult(invocation.RunId, invocation.Attempt),
            ArtifactKind.QaReport => SampleArtifacts.QaReport(invocation.RunId, invocation.Attempt, QaVerdict),
            ArtifactKind.Review => SampleArtifacts.Review(invocation.RunId, invocation.Attempt, CategoryOf(invocation.AgentName), ReviewVerdict),
            ArtifactKind.CuratedMemory => SampleArtifacts.CuratedMemory(invocation.RunId, invocation.ItemId),
            _ => throw new ArgumentOutOfRangeException(nameof(invocation)),
        };

        return Success(FactoryJson.Serialize(artifact));
    }

    public static AgentRunResult Success(string json) => new()
    {
        Succeeded = true,
        OutputJson = json,
        Duration = TimeSpan.FromMilliseconds(250),
        Usage = new AgentUsage(100, 50, 10, 0, 0.0015m),
        SessionId = "fake-session",
    };

    public static AgentRunResult Failure(string error) => new()
    {
        Succeeded = false,
        FailureKind = AgentFailureKind.ProcessFailed,
        Error = error,
        ExitCode = 1,
    };

    private static ReviewCategory CategoryOf(string agent) => agent switch
    {
        AgentCatalog.SecurityReviewer => ReviewCategory.Security,
        AgentCatalog.UiUxReviewer => ReviewCategory.UiUx,
        _ => ReviewCategory.Codebase,
    };
}
