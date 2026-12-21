using Factory.Contracts.Artifacts;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Projects;

namespace Factory.Orchestrator.Agents;

/// <summary>Writes validated artifacts to .sdlc/runs/&lt;runId&gt;/ so agents (and people) can read past work.</summary>
public interface IArtifactStore
{
    Task WriteAsync(Guid runId, ArtifactKind kind, string json, CancellationToken cancellationToken);

    /// <summary>Writes an extra JSON file (e.g. 05_review_security.json) to the run folder. No sub-folders.</summary>
    Task WriteFileAsync(Guid runId, string fileName, string json, CancellationToken cancellationToken);
}

/// <summary>
/// Writes into the run folder of the run's own project (&lt;project&gt;/.sdlc/runs/&lt;runId&gt;, git-ignored there),
/// so every project keeps its own run history and the agents read it relative to their working directory.
/// </summary>
public sealed class FileArtifactStore(IProjectContextProvider projects) : IArtifactStore
{
    /// <summary>A single fixed root (tests, legacy runs).</summary>
    public FileArtifactStore(FactoryPaths paths)
        : this(new FixedProjectContextProvider(paths, NullIntakeProvider.Instance))
    {
    }

    public Task WriteAsync(Guid runId, ArtifactKind kind, string json, CancellationToken cancellationToken) =>
        WriteFileAsync(runId, kind.FileName(), json, cancellationToken);

    public async Task WriteFileAsync(Guid runId, string fileName, string json, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName != Path.GetFileName(fileName) || !fileName.EndsWith(".json", StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{fileName}' must be a plain .json file name.", nameof(fileName));
        }

        var context = await projects.ForRunAsync(runId, cancellationToken).ConfigureAwait(false);
        var dir = context.Paths.RunDirectory(runId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, json, cancellationToken).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }
}
