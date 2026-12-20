using Factory.Contracts.Artifacts;
using Factory.Orchestrator.Configuration;

namespace Factory.Orchestrator.Agents;

/// <summary>Writes validated artifacts to .sdlc/runs/&lt;runId&gt;/ so agents (and people) can read past work.</summary>
public interface IArtifactStore
{
    Task WriteAsync(Guid runId, ArtifactKind kind, string json, CancellationToken cancellationToken);
}

public sealed class FileArtifactStore(FactoryPaths paths) : IArtifactStore
{
    public async Task WriteAsync(Guid runId, ArtifactKind kind, string json, CancellationToken cancellationToken)
    {
        var dir = paths.RunDirectory(runId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, kind.FileName());
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, json, cancellationToken).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }
}
