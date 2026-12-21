using System.Collections.Concurrent;
using Factory.Contracts.Intake;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Intake;
using Factory.Orchestrator.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Projects;

/// <summary>
/// Everything the engine needs to work on one project: its paths (repository root = the project's clone), its backlog
/// and its settings. <see cref="Project"/> is null for the factory's own root (tests and runs from before Step 4).
/// </summary>
public sealed record ProjectContext(FactoryProject? Project, FactoryPaths Paths, IIntakeProvider Intake)
{
    public Guid? ProjectId => Project?.Id;

    public string DisplayName => Project?.Name ?? "Factory root (legacy)";

    /// <summary>The backlog as Markdown files, when the intake provider is the Markdown one (scan, create items).</summary>
    public MarkdownIntakeProvider? Backlog => Intake as MarkdownIntakeProvider;
}

/// <summary>Resolves the project a run belongs to. One registry-backed implementation; a fixed one for tests and legacy roots.</summary>
public interface IProjectContextProvider
{
    /// <summary>True when runs may be started without choosing a project (the factory root is itself the target).</summary>
    bool AllowsRunsWithoutProject { get; }

    /// <summary>The context for <paramref name="projectId"/>; null means the factory root (legacy).</summary>
    Task<ProjectContext> ForProjectAsync(Guid? projectId, CancellationToken cancellationToken);

    /// <summary>The context of the project <paramref name="runId"/> belongs to.</summary>
    Task<ProjectContext> ForRunAsync(Guid runId, CancellationToken cancellationToken);

    /// <summary>Drops cached state for a project after its settings changed.</summary>
    void Invalidate(Guid projectId);
}

/// <summary>One fixed root and intake provider for every run: the pre-Step-4 behaviour, used by tests.</summary>
public sealed class FixedProjectContextProvider(FactoryPaths paths, IIntakeProvider intake, FactoryProject? project = null) : IProjectContextProvider
{
    private readonly ProjectContext _context = new(project, paths, intake);

    public bool AllowsRunsWithoutProject => true;

    public Task<ProjectContext> ForProjectAsync(Guid? projectId, CancellationToken cancellationToken) => Task.FromResult(_context);

    public Task<ProjectContext> ForRunAsync(Guid runId, CancellationToken cancellationToken) => Task.FromResult(_context);

    public void Invalidate(Guid projectId)
    {
    }
}

/// <summary>
/// Projects from the factory.Projects table. Each project gets its own <see cref="MarkdownIntakeProvider"/> over
/// &lt;project&gt;/backlog (cached, with a file watcher when Factory:WatchBacklog is on). Runs without a project
/// (created before projects existed) resolve to the factory root so their artifacts stay readable.
/// </summary>
public sealed class RegistryProjectContextProvider : IProjectContextProvider, IDisposable
{
    private readonly IDbContextFactory<FactoryDbContext> _dbFactory;
    private readonly FactoryPaths _factoryPaths;
    private readonly FactoryOptions _options;
    private readonly ILoggerFactory _loggers;
    private readonly ConcurrentDictionary<Guid, Guid?> _runProjects = new();
    private readonly ConcurrentDictionary<Guid, ProjectContext> _contexts = new();
    private readonly Lazy<ProjectContext> _legacy;

    public RegistryProjectContextProvider(IDbContextFactory<FactoryDbContext> dbFactory, FactoryPaths factoryPaths, IOptions<FactoryOptions> options,
        ILoggerFactory? loggers = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _dbFactory = dbFactory;
        _factoryPaths = factoryPaths;
        _options = options.Value;
        _loggers = loggers ?? NullLoggerFactory.Instance;
        _legacy = new Lazy<ProjectContext>(() => new ProjectContext(null, _factoryPaths, new MarkdownIntakeProvider(
            _factoryPaths.BacklogDirectory, watch: false, _loggers.CreateLogger<MarkdownIntakeProvider>())));
    }

    /// <summary>Raised when any project's backlog folder changes (for the dashboard).</summary>
    public event EventHandler<Guid>? BacklogChanged;

    public bool AllowsRunsWithoutProject => false;

    public async Task<ProjectContext> ForProjectAsync(Guid? projectId, CancellationToken cancellationToken)
    {
        if (projectId is not { } id)
        {
            return _legacy.Value;
        }

        if (_contexts.TryGetValue(id, out var cached))
        {
            return cached;
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Project {id:D} is not registered.");
        if (!Directory.Exists(project.LocalPath))
        {
            throw new DirectoryNotFoundException($"The folder of project '{project.Name}' ({project.LocalPath}) does not exist on this machine.");
        }

        var paths = ProjectPaths.For(project.LocalPath, _factoryPaths.FactoryRoot);
        var intake = new MarkdownIntakeProvider(paths.BacklogDirectory, _options.WatchBacklog, _loggers.CreateLogger<MarkdownIntakeProvider>());
        intake.BacklogChanged += (_, _) => BacklogChanged?.Invoke(this, id);
        var context = new ProjectContext(project, paths, intake);
        if (!_contexts.TryAdd(id, context))
        {
            intake.Dispose();
            return _contexts[id];
        }

        return context;
    }

    public async Task<ProjectContext> ForRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        if (!_runProjects.TryGetValue(runId, out var projectId))
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var row = await db.Runs.AsNoTracking().Where(r => r.Id == runId).Select(r => new { r.ProjectId }).FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false) ?? throw new KeyNotFoundException($"Run {runId:D} was not found.");
            projectId = row.ProjectId;
            _runProjects[runId] = projectId; // A run never moves between projects.
        }

        return await ForProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
    }

    public void Invalidate(Guid projectId)
    {
        if (_contexts.TryRemove(projectId, out var context))
        {
            (context.Intake as IDisposable)?.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var context in _contexts.Values)
        {
            (context.Intake as IDisposable)?.Dispose();
        }

        _contexts.Clear();
        if (_legacy.IsValueCreated)
        {
            (_legacy.Value.Intake as IDisposable)?.Dispose();
        }
    }
}
