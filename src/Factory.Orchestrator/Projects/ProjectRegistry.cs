using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Factory.Orchestrator.Projects;

/// <summary>What a person enters to register or edit a project.</summary>
public sealed record ProjectRegistration
{
    public required string Name { get; init; }
    public string? Key { get; init; }
    public required string LocalPath { get; init; }
    public string? GitHubRepository { get; init; }
    public string GitRemoteName { get; init; } = "origin";
    public string DefaultBranch { get; init; } = "main";
    public bool OpenPullRequests { get; init; } = true;
    public bool DraftPullRequests { get; init; } = true;
    public bool IncludeSharedLessons { get; init; } = true;
    public string? BuildCommands { get; init; }
    public string? QaAppProject { get; init; }

    /// <summary>The project's database engines. Null when registering: detected from the package references.</summary>
    public ProjectDatabases? Databases { get; init; }
}

/// <summary>What git says about a folder: whether it is a repository, its GitHub remote and default branch.</summary>
public sealed record GitRepositoryInfo(bool IsRepository, string? GitHubRepository, string? DefaultBranch, string? RemoteUrl);

public sealed class ProjectValidationException(string message) : Exception(message);

/// <summary>
/// The project registry (factory.Projects). Keeps every project outside the factory repository, one project per
/// folder, and installs or upgrades the factory's files in it through <see cref="ProjectAssetService"/>.
/// </summary>
public sealed class ProjectRegistry(
    IDbContextFactory<FactoryDbContext> dbFactory,
    ProjectAssetService assets,
    FactoryPaths factoryPaths,
    IProjectContextProvider contexts,
    IProcessRunner processRunner,
    TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public ProjectAssetService Assets => assets;

    public async Task<IReadOnlyList<FactoryProject>> ListAsync(bool includeArchived = false, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Projects.AsNoTracking()
            .Where(p => includeArchived || !p.IsArchived)
            .OrderBy(p => p.Name)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<FactoryProject?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FactoryProject?> FindByKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Key == key, cancellationToken).ConfigureAwait(false);
    }

    public async Task<FactoryProject> RegisterAsync(ProjectRegistration registration, string actor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var normalized = await ValidateAsync(registration, null, cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow().UtcDateTime;
        var databases = normalized.Databases;
        if (databases is null)
        {
            var detected = await DatabaseDetector.DetectAsync(normalized.LocalPath, cancellationToken).ConfigureAwait(false);
            databases = detected.Found ? detected.Databases : ProjectDatabasesText.Default;
        }

        var project = new FactoryProject
        {
            Id = Guid.NewGuid(),
            Databases = databases.Value,
            Key = normalized.Key!,
            Name = normalized.Name,
            LocalPath = normalized.LocalPath,
            CreatedBy = Clip(actor, 128),
            CreatedUtc = now,
            UpdatedUtc = now,
        };
        Apply(project, normalized);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        db.Projects.Add(project);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return project;
    }

    public async Task<FactoryProject> UpdateAsync(Guid id, ProjectRegistration registration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var normalized = await ValidateAsync(registration, id, cancellationToken).ConfigureAwait(false);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Project {id:D} is not registered.");
        project.Name = normalized.Name;
        project.Key = normalized.Key!;
        project.LocalPath = normalized.LocalPath;
        project.Databases = normalized.Databases ?? project.Databases;
        Apply(project, normalized);
        project.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        contexts.Invalidate(id);
        return project;
    }

    public async Task SetArchivedAsync(Guid id, bool archived, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Project {id:D} is not registered.");
        project.IsArchived = archived;
        project.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        contexts.Invalidate(id);
    }

    public async Task<ProjectAssetReport> InspectAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var project = await GetRequiredAsync(id, cancellationToken).ConfigureAwait(false);
        return await assets.InspectAsync(project.LocalPath, project.Databases, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies the factory's agents, rules, CLAUDE.md and schemas into the project and writes the manifest. Only the
    /// database rules for <see cref="FactoryProject.Databases"/> are installed.
    /// </summary>
    public async Task<AssetOperationResult> InstallAsync(Guid id, bool overwriteConflicts, CancellationToken cancellationToken = default)
    {
        var project = await GetRequiredAsync(id, cancellationToken).ConfigureAwait(false);
        var result = await assets.InstallAsync(project.LocalPath, project.Key, project.Databases, overwriteConflicts, cancellationToken).ConfigureAwait(false);
        await RecordInstallAsync(id, result.Manifest, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>Upgrades only the chosen files, for the project's current database choice.</summary>
    public async Task<AssetOperationResult> UpgradeAsync(Guid id, IReadOnlyCollection<string> paths, bool overwriteLocalChanges,
        CancellationToken cancellationToken = default)
    {
        var project = await GetRequiredAsync(id, cancellationToken).ConfigureAwait(false);
        var result = await assets.UpgradeAsync(project.LocalPath, paths, project.Databases, overwriteLocalChanges, cancellationToken).ConfigureAwait(false);
        await RecordInstallAsync(id, result.Manifest, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>Suggests the project's database engines from the package references in a local clone (reads files only).</summary>
    public Task<DatabaseDetection> DetectDatabasesAsync(string localPath, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(localPath) || !Path.IsPathFullyQualified(localPath.Trim())
            ? Task.FromResult(new DatabaseDetection(ProjectDatabases.None, []))
            : DatabaseDetector.DetectAsync(ProjectPaths.Normalize(localPath), cancellationToken);

    /// <summary>Reads the GitHub remote and default branch of a local clone with git (no network).</summary>
    public async Task<GitRepositoryInfo> DetectGitAsync(string localPath, string remoteName = "origin", CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !Directory.Exists(localPath))
        {
            return new GitRepositoryInfo(false, null, null, null);
        }

        var root = ProjectPaths.Normalize(localPath);
        var inside = await GitAsync(root, cancellationToken, "rev-parse", "--is-inside-work-tree").ConfigureAwait(false);
        if (inside?.Trim() != "true")
        {
            return new GitRepositoryInfo(false, null, null, null);
        }

        var url = (await GitAsync(root, cancellationToken, "remote", "get-url", remoteName).ConfigureAwait(false))?.Trim();
        var head = (await GitAsync(root, cancellationToken, "symbolic-ref", "--short", $"refs/remotes/{remoteName}/HEAD").ConfigureAwait(false))?.Trim();
        var branch = !string.IsNullOrEmpty(head) && head.StartsWith(remoteName + "/", StringComparison.Ordinal)
            ? head[(remoteName.Length + 1)..]
            : (await GitAsync(root, cancellationToken, "branch", "--show-current").ConfigureAwait(false))?.Trim();
        return new GitRepositoryInfo(true, ProjectPaths.ParseGitHubRepository(url), string.IsNullOrEmpty(branch) ? null : branch,
            string.IsNullOrEmpty(url) ? null : url);
    }

    /// <summary>
    /// Checks a registration: absolute existing folder, a git repository, not the factory repository nor inside or around
    /// it, not already registered, a valid key and GitHub "owner/repo". Returns the normalised values.
    /// </summary>
    internal async Task<ProjectRegistration> ValidateAsync(ProjectRegistration registration, Guid? existingId, CancellationToken cancellationToken)
    {
        var name = registration.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 128)
        {
            throw new ProjectValidationException("Give the project a name (at most 128 characters).");
        }

        var key = string.IsNullOrWhiteSpace(registration.Key) ? ProjectPaths.ToKey(name) : registration.Key.Trim();
        if (!ProjectPaths.IsValidKey(key))
        {
            throw new ProjectValidationException("The key may only use lower-case letters, digits and single dashes (e.g. sample-sales).");
        }

        if (string.IsNullOrWhiteSpace(registration.LocalPath) || !Path.IsPathFullyQualified(registration.LocalPath.Trim()))
        {
            throw new ProjectValidationException(@"Enter the full path of the project's local clone, e.g. C:\src\sample-sales.");
        }

        var path = ProjectPaths.Normalize(registration.LocalPath);
        if (!Directory.Exists(path))
        {
            throw new ProjectValidationException($"The folder '{path}' does not exist.");
        }

        var factory = factoryPaths.FactoryRoot;
        if (ProjectPaths.IsSameOrInside(path, factory) || ProjectPaths.IsSameOrInside(factory, path))
        {
            throw new ProjectValidationException("A project must be its own repository outside the factory folder, and must not contain the factory.");
        }

        if (!Directory.Exists(Path.Combine(path, ".git")) && !File.Exists(Path.Combine(path, ".git")))
        {
            throw new ProjectValidationException($"'{path}' is not the root of a git repository (no .git). Run 'git init' or clone it first.");
        }

        string? github = null;
        if (!string.IsNullOrWhiteSpace(registration.GitHubRepository))
        {
            github = ProjectPaths.ParseGitHubRepository(registration.GitHubRepository)
                ?? throw new ProjectValidationException("GitHub repository must look like owner/repo or https://github.com/owner/repo.");
        }

        var remote = string.IsNullOrWhiteSpace(registration.GitRemoteName) ? "origin" : registration.GitRemoteName.Trim();
        var branch = string.IsNullOrWhiteSpace(registration.DefaultBranch) ? "main" : registration.DefaultBranch.Trim();
        if (remote.StartsWith('-') || remote.Any(char.IsWhiteSpace) || branch.StartsWith('-') || branch.Any(char.IsWhiteSpace))
        {
            throw new ProjectValidationException("Remote and branch names cannot contain spaces or start with '-'.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var others = await db.Projects.AsNoTracking().Where(p => p.Id != existingId).Select(p => new { p.Key, p.LocalPath, p.Name })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (others.Any(o => o.Key == key))
        {
            throw new ProjectValidationException($"Another project already uses the key '{key}'.");
        }

        var clash = others.FirstOrDefault(o => ProjectPaths.IsSameOrInside(path, o.LocalPath) || ProjectPaths.IsSameOrInside(o.LocalPath, path));
        if (clash is not null)
        {
            throw new ProjectValidationException($"'{path}' overlaps the folder of project '{clash.Name}' ({clash.LocalPath}). Each project needs its own repository.");
        }

        if (registration.Databases is { } chosen && (chosen & ~(ProjectDatabases.SqlServer | ProjectDatabases.Postgres)) != 0)
        {
            throw new ProjectValidationException("Choose SQL Server, PostgreSQL, both, or no database.");
        }

        return registration with
        {
            Name = name,
            Key = key,
            LocalPath = path,
            GitHubRepository = github,
            GitRemoteName = remote,
            DefaultBranch = branch,
            BuildCommands = string.IsNullOrWhiteSpace(registration.BuildCommands) ? null : registration.BuildCommands.Replace("\r\n", "\n", StringComparison.Ordinal).Trim(),
            QaAppProject = string.IsNullOrWhiteSpace(registration.QaAppProject) ? null : registration.QaAppProject.Trim(),
        };
    }

    private static void Apply(FactoryProject project, ProjectRegistration r)
    {
        project.GitHubRepository = r.GitHubRepository;
        project.GitRemoteName = r.GitRemoteName;
        project.DefaultBranch = r.DefaultBranch;
        project.OpenPullRequests = r.OpenPullRequests;
        project.DraftPullRequests = r.DraftPullRequests;
        project.IncludeSharedLessons = r.IncludeSharedLessons;
        project.BuildCommands = r.BuildCommands;
        project.QaAppProject = r.QaAppProject;
    }

    private async Task<FactoryProject> GetRequiredAsync(Guid id, CancellationToken ct) =>
        await GetAsync(id, ct).ConfigureAwait(false) ?? throw new KeyNotFoundException($"Project {id:D} is not registered.");

    private async Task RecordInstallAsync(Guid id, ProjectManifest manifest, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var project = await db.Projects.FirstAsync(p => p.Id == id, ct).ConfigureAwait(false);
        project.InstalledFactoryVersion = manifest.FactoryVersion;
        project.LastInstalledUtc = manifest.UpdatedUtc;
        project.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task<string?> GitAsync(string workingDirectory, CancellationToken ct, params string[] args)
    {
        try
        {
            var result = await processRunner.RunAsync(new ProcessSpec("git", args, workingDirectory, null, TimeSpan.FromSeconds(15)), ct).ConfigureAwait(false);
            return result.ExitCode == 0 && !result.TimedOut ? result.StandardOutput : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null; // git is not installed or not on PATH.
        }
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
