namespace Factory.Orchestrator.Configuration;

/// <summary>Absolute, resolved locations of every folder the factory reads or writes.</summary>
public sealed class FactoryPaths
{
    public FactoryPaths(string repositoryRoot, FactoryOptions? options = null)
    {
        options ??= new FactoryOptions();
        RepositoryRoot = Path.GetFullPath(repositoryRoot);
        BacklogDirectory = Resolve(options.BacklogPath);
        WorkspaceDirectory = Resolve(options.WorkspacePath);
        RunsDirectory = Resolve(options.RunsPath);
        SchemasDirectory = Resolve(options.SchemasPath);
        AgentsDirectory = Resolve(options.AgentsPath);
    }

    public string RepositoryRoot { get; }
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

    /// <summary>tools/playwright-audit/audit.mjs at the repository root.</summary>
    public string AuditToolScript => Path.Combine(RepositoryRoot, "tools", "playwright-audit", "audit.mjs");

    /// <summary>Path relative to the repository root with forward slashes, for prompts and logs.</summary>
    public string Relative(string absolutePath) =>
        Path.GetRelativePath(RepositoryRoot, absolutePath).Replace('\\', '/');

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
