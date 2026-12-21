namespace Factory.Orchestrator.Projects;

/// <summary>
/// A registered project: a separate git repository the factory builds. The factory copies its agents, rules,
/// CLAUDE.md template and schemas into the repository (see <see cref="ProjectAssetService"/>), runs the agents with
/// the repository as working directory, and opens pull requests in <see cref="GitHubRepository"/>.
/// </summary>
public sealed class FactoryProject
{
    public Guid Id { get; set; }

    /// <summary>Short, unique, URL-safe name (e.g. "sample-sales"); also used as the memory scope.</summary>
    public required string Key { get; set; }

    public required string Name { get; set; }

    /// <summary>Absolute path of the local clone on the machine that runs the factory.</summary>
    public required string LocalPath { get; set; }

    /// <summary>"owner/repo" on GitHub. Pull requests are opened only when this is set.</summary>
    public string? GitHubRepository { get; set; }

    /// <summary>Git remote the feature branch is pushed to.</summary>
    public string GitRemoteName { get; set; } = "origin";

    /// <summary>Branch feature branches start from and pull requests target.</summary>
    public string DefaultBranch { get; set; } = "main";

    /// <summary>Push feat/&lt;ticket-id&gt; and open or update a pull request when a run reaches the PR gate.</summary>
    public bool OpenPullRequests { get; set; } = true;

    /// <summary>Open pull requests as drafts.</summary>
    public bool DraftPullRequests { get; set; } = true;

    /// <summary>Also recall general lessons learned in other projects (see Memory:SharedLessonCategories).</summary>
    public bool IncludeSharedLessons { get; set; } = true;

    /// <summary>Build and test commands for this repository, one per line. Empty uses Factory:Verification:Commands.</summary>
    public string? BuildCommands { get; set; }

    /// <summary>App project the QA agent starts (relative to the repository root). Empty uses Factory:QaAudit:AppProject.</summary>
    public string? QaAppProject { get; set; }

    /// <summary>
    /// Database engines the project uses: which engine-specific rules (SQL Server, PostgreSQL) the factory installs.
    /// Suggested from the package references at registration; existing projects default to SQL Server.
    /// </summary>
    public ProjectDatabases Databases { get; set; } = ProjectDatabasesText.Default;

    /// <summary>Factory version that last installed or upgraded the copied files (from .factory/manifest.json).</summary>
    public string? InstalledFactoryVersion { get; set; }

    public DateTime? LastInstalledUtc { get; set; }

    public bool IsArchived { get; set; }

    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public required string CreatedBy { get; set; }

    /// <summary>The build commands as a list, or null to use the factory default.</summary>
    public IReadOnlyList<string>? BuildCommandList() =>
        string.IsNullOrWhiteSpace(BuildCommands)
            ? null
            : BuildCommands.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
