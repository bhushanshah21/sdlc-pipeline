using Factory.Contracts.Artifacts;
using Factory.Orchestrator.Configuration;

namespace Factory.Orchestrator.Agents;

/// <summary>Writes validated artifacts to .sdlc/runs/&lt;runId&gt;/ so agents (and people) can read past work.</summary>
public interface IArtifactStore
{
    Task WriteAsync(Guid runId, ArtifactKind kind, string json, CancellationToken cancellationToken);

    /// <summary>Writes an extra JSON file (e.g. 05_review_security.json) to the run folder. No sub-folders.</summary>
    Task WriteFileAsync(Guid runId, string fileName, string json, CancellationToken cancellationToken);
}

public sealed class FileArtifactStore(FactoryPaths paths) : IArtifactStore
{
    public Task WriteAsync(Guid runId, ArtifactKind kind, string json, CancellationToken cancellationToken) =>
        WriteFileAsync(runId, kind.FileName(), json, cancellationToken);

    public async Task WriteFileAsync(Guid runId, string fileName, string json, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName != Path.GetFileName(fileName) || !fileName.EndsWith(".json", StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{fileName}' must be a plain .json file name.", nameof(fileName));
        }

        var dir = paths.RunDirectory(runId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, json, cancellationToken).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }
}
