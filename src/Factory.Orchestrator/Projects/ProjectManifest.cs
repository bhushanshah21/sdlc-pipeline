using System.Text.Json;
using Factory.Contracts.Artifacts;

namespace Factory.Orchestrator.Projects;

/// <summary>
/// .factory/manifest.json in a project repository: which factory version installed which files, with each file's
/// declared version and the SHA-256 of the content as installed. Committed with the project, so the repository's
/// history shows which agent versions built it.
/// </summary>
public sealed record ProjectManifest
{
    /// <summary>2 added <see cref="Databases"/>. Version 1 manifests still read; they install the default (SQL Server) rules.</summary>
    public const int CurrentManifestVersion = 2;

    public int ManifestVersion { get; init; } = CurrentManifestVersion;

    /// <summary>Factory version of the last install or upgrade.</summary>
    public required string FactoryVersion { get; init; }

    public string? ProjectKey { get; init; }

    /// <summary>
    /// The project's database engines when the files were last installed or upgraded: which engine-specific rules are
    /// installed. Null in manifests written before the factory knew about databases.
    /// </summary>
    public ProjectDatabases? Databases { get; init; }

    public required DateTime InstalledUtc { get; init; }

    public required DateTime UpdatedUtc { get; init; }

    public IReadOnlyList<ManifestEntry> Files { get; init; } = [];

    public ManifestEntry? Find(string relativePath) =>
        Files.FirstOrDefault(f => string.Equals(f.Path, relativePath, StringComparison.Ordinal));

    public static async Task<ProjectManifest?> ReadAsync(string projectRoot, CancellationToken cancellationToken)
    {
        var path = ProjectPaths.ManifestPath(projectRoot);
        if (!File.Exists(path))
        {
            return null;
        }

        var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        try
        {
            return FactoryJson.Deserialize<ProjectManifest>(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{ProjectPaths.ManifestRelativePath} is not a readable factory manifest: {ex.Message}", ex);
        }
    }

    public async Task WriteAsync(string projectRoot, CancellationToken cancellationToken)
    {
        var path = ProjectPaths.ManifestPath(projectRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var ordered = this with { Files = Files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList() };
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, FactoryJson.Serialize(ordered) + "\n", cancellationToken).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>One installed file. <see cref="Sha256"/> is the content as the factory wrote it (LF-normalised).</summary>
public sealed record ManifestEntry
{
    /// <summary>Path relative to the project root, forward slashes (e.g. ".claude/agents/developer.md").</summary>
    public required string Path { get; init; }

    public required AssetKind Kind { get; init; }

    /// <summary>Agent name for agents; null otherwise.</summary>
    public string? Name { get; init; }

    /// <summary>The file's own semantic version (frontmatter), or null when it declares none (schemas).</summary>
    public string? Version { get; init; }

    public required string Sha256 { get; init; }

    /// <summary>Factory version that installed this content.</summary>
    public required string FactoryVersion { get; init; }

    public required DateTime UpdatedUtc { get; init; }
}
