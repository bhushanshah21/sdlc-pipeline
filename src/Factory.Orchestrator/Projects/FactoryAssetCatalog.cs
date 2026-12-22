using Factory.Orchestrator.Configuration;

namespace Factory.Orchestrator.Projects;

/// <summary>
/// A master copy in the factory that is installed into projects. <see cref="Databases"/> is the database engines a rule
/// is for (from its <c>database:</c> frontmatter); null means every project gets it.
/// </summary>
public sealed record MasterAsset(string RelativePath, string SourcePath, AssetKind Kind, string? Name, string? Version, string Sha256,
    ProjectDatabases? Databases = null)
{
    /// <summary>Whether a project using <paramref name="selection"/> gets this file.</summary>
    public bool AppliesTo(ProjectDatabases selection) => Databases is not { } required || (required & selection) != 0;
}

/// <summary>
/// The master copies: everything under templates/project/ (CLAUDE.md, .claude/agents, .claude/rules, backlog/README.md)
/// plus the hand-off schemas from .sdlc/schemas/ (one source of truth with the validator).
/// </summary>
public sealed class FactoryAssetCatalog(string templatesDirectory, string schemasDirectory)
{
    public const string DefaultTemplatesPath = "templates/project";

    public FactoryAssetCatalog(FactoryPaths factoryPaths, FactoryOptions options)
        : this(Path.Combine(factoryPaths?.FactoryRoot ?? throw new ArgumentNullException(nameof(factoryPaths)), options?.TemplatesPath ?? DefaultTemplatesPath),
            Path.Combine(factoryPaths.FactoryRoot, ".sdlc", "schemas"))
    {
    }

    public string TemplatesDirectory { get; } = Path.GetFullPath(templatesDirectory);

    public string SchemasDirectory { get; } = Path.GetFullPath(schemasDirectory);

    /// <summary>
    /// templates/design/tokens.json: the default design tokens copied into a project that has none. Kept outside
    /// templates/project/ because the project owns its copy: it is never tracked, upgraded or overwritten.
    /// </summary>
    public string DesignTokensTemplate => Path.GetFullPath(Path.Combine(TemplatesDirectory, "..", "design", "tokens.json"));

    public async Task<IReadOnlyList<MasterAsset>> ListAsync(CancellationToken cancellationToken)
    {
        var assets = new List<MasterAsset>();
        if (Directory.Exists(TemplatesDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(TemplatesDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(TemplatesDirectory, file).Replace('\\', '/');
                assets.Add(await DescribeAsync(relative, file, cancellationToken).ConfigureAwait(false));
            }
        }

        if (Directory.Exists(SchemasDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(SchemasDirectory, "*.schema.json", SearchOption.TopDirectoryOnly))
            {
                var relative = $"{ProjectPaths.SchemasRelativePath}/{Path.GetFileName(file)}";
                assets.Add(await DescribeAsync(relative, file, cancellationToken).ConfigureAwait(false));
            }
        }

        return assets.OrderBy(a => a.RelativePath, StringComparer.Ordinal).ToList();
    }

    private static async Task<MasterAsset> DescribeAsync(string relative, string file, CancellationToken ct)
    {
        var text = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
        var kind = AssetFile.KindOf(relative);
        var name = kind == AssetKind.Agent ? AssetFile.ReadName(text) ?? Path.GetFileNameWithoutExtension(file) : null;
        ProjectDatabases? databases;
        try
        {
            databases = AssetFile.ReadDatabases(text);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"{relative}: {ex.Message}", ex);
        }

        return new MasterAsset(relative, file, kind, name, AssetFile.ReadVersion(text), AssetFile.Hash(text), databases);
    }
}
