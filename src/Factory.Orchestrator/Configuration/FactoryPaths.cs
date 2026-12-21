namespace Factory.Orchestrator.Configuration;

/// <summary>
/// Absolute, resolved locations of every folder the factory reads or writes for one repository.
/// For a registered project <see cref="RepositoryRoot"/> is the project repository (see
/// <see cref="Projects.ProjectPaths.For"/>) and <see cref="FactoryRoot"/> stays the factory, where the tools live.
/// </summary>
public sealed class FactoryPaths
{
    public FactoryPaths(string repositoryRoot, FactoryOptions? options = null, string? factoryRoot = null)
    {
        options ??= new FactoryOptions();
        RepositoryRoot = Path.GetFullPath(repositoryRoot);
        FactoryRoot = Path.GetFullPath(factoryRoot ?? repositoryRoot);
        BacklogDirectory = Resolve(options.BacklogPath);
        WorkspaceDirectory = Resolve(options.WorkspacePath);
        RunsDirectory = Resolve(options.RunsPath);
        SchemasDirectory = Resolve(options.SchemasPath);
        AgentsDirectory = Resolve(options.AgentsPath);
    }

    public string RepositoryRoot { get; }

    /// <summary>The factory repository (tools/, templates/, .sdlc/schemas). Equals <see cref="RepositoryRoot"/> outside projects.</summary>
    public string FactoryRoot { get; }

    /// <summary>True when the agents work in a registered project repository rather than in the factory itself.</summary>
    public bool IsProjectRepository => !string.Equals(RepositoryRoot, FactoryRoot, StringComparison.OrdinalIgnoreCase);
    public string BacklogDirectory { get; }
    public string WorkspaceDirectory { get; }
    public string RunsDirectory { get; }
    public string SchemasDirectory { get; }
    public string AgentsDirectory { get; }

    public string RunDirectory(Guid runId) => Path.Combine(RunsDirectory, runId.ToString("D"));

    /// <summary>The QA audit folder for one attempt, relative to the run directory (forward slashes).</summary>
    public static string QaAuditRelativeDirectory(int reviewCycle, int devAttempt) =>
        $"qa/cycle-{reviewCycle + 1}-attempt-{Math.Max(1, devAttempt)}";

    /// <summary>Absolute QA audit folder: screenshots/ and ui-audit-report.json are written here.</summary>
    public string QaAuditDirectory(Guid runId, int reviewCycle, int devAttempt) =>
        Path.GetFullPath(Path.Combine(RunDirectory(runId), QaAuditRelativeDirectory(reviewCycle, devAttempt)));

    /// <summary>tools/playwright-audit/audit.mjs in the factory (never copied into projects).</summary>
    public string AuditToolScript => Path.Combine(FactoryRoot, "tools", "playwright-audit", "audit.mjs");

    /// <summary>Path relative to the repository root with forward slashes, for prompts and logs.</summary>
    public string Relative(string absolutePath) =>
        Path.GetRelativePath(RepositoryRoot, absolutePath).Replace('\\', '/');

    /// <summary>Relative to the repository root when inside it, otherwise the absolute path (e.g. factory tools).</summary>
    public string Display(string absolutePath)
    {
        var relative = Path.GetRelativePath(RepositoryRoot, absolutePath);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? Path.GetFullPath(absolutePath)
            : relative.Replace('\\', '/');
    }

    private string Resolve(string path) =>
        Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(RepositoryRoot, path));

    /// <summary>Builds paths from options, resolving or discovering the repository root.</summary>
    public static FactoryPaths FromOptions(FactoryOptions options, string contentRoot)
    {
        string root;
        if (!string.IsNullOrWhiteSpace(options.RepositoryRoot))
        {
            root = Path.IsPathRooted(options.RepositoryRoot)
                ? options.RepositoryRoot
                : Path.Combine(contentRoot, options.RepositoryRoot);
        }
        else
        {
            root = DiscoverRepositoryRoot(contentRoot)
                ?? throw new InvalidOperationException(
                    $"Could not find the factory repository root above '{contentRoot}'. Set Factory:RepositoryRoot.");
        }

        return new FactoryPaths(root, options);
    }

    public static string? DiscoverRepositoryRoot(string startDirectory)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(startDirectory)); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "EnterpriseFactory.sln")) ||
                Directory.Exists(Path.Combine(dir.FullName, ".sdlc")))
            {
                return dir.FullName;
            }
        }

        return null;
    }
}
