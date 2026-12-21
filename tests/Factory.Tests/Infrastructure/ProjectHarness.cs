using Factory.Contracts.Validation;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Memory;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Projects;
using Factory.Orchestrator.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Factory.Tests.Infrastructure;

/// <summary>
/// The production wiring for projects: a factory root (real master templates), a separate project repository, the
/// registry-backed context provider, a real WorkflowEngine over SQLite, a fake agent runner and a fake PR publisher.
/// </summary>
public sealed class ProjectHarness : IDisposable
{
    private readonly TempDirectory _factory = TestProjects.CreateFactoryRoot();
    private readonly TempDirectory _project = TestProjects.CreateProjectRepository();

    public ProjectHarness(FactoryOptions? options = null, IMemoryRecall? recall = null)
    {
        Options = options ?? new FactoryOptions { WatchBacklog = false };
        FactoryPaths = new FactoryPaths(_factory.Path, Options);
        Contexts = new RegistryProjectContextProvider(Db, FactoryPaths, Microsoft.Extensions.Options.Options.Create(Options));
        Assets = new ProjectAssetService(new FactoryAssetCatalog(FactoryPaths, Options));
        Registry = new ProjectRegistry(Db, Assets, FactoryPaths, Contexts, Git);
        Engine = new WorkflowEngine(Db, NullIntakeProvider.Instance, Agents, new JsonSchemaArtifactValidator(), new FileArtifactStore(Contexts), Queue,
            new RunNotifier(), FactoryPaths, options: Microsoft.Extensions.Options.Options.Create(Options), memoryRecall: recall,
            curationQueue: Curations, projects: Contexts, pullRequests: PullRequests);
    }

    public FactoryOptions Options { get; }
    public FactoryPaths FactoryPaths { get; }
    public SqliteDbContextFactory Db { get; } = new();
    public RegistryProjectContextProvider Contexts { get; }
    public ProjectAssetService Assets { get; }
    public ScriptedProcessRunner Git { get; } = new();
    public ProjectRegistry Registry { get; }
    public FakeAgentRunner Agents { get; } = new();
    public FakePullRequestPublisher PullRequests { get; } = new();
    public RecordingRunQueue Queue { get; } = new();
    public RecordingCurationQueue Curations { get; } = new();
    public WorkflowEngine Engine { get; }

    public string FactoryRoot => _factory.Path;
    public string ProjectRoot => _project.Path;

    /// <summary>Registers the project repository (optionally with a GitHub repository) and installs the factory's files.</summary>
    public async Task<FactoryProject> RegisterAndInstallAsync(string? gitHub = "acme/sample-sales", bool install = true)
    {
        var project = await Registry.RegisterAsync(new ProjectRegistration
        {
            Name = "Sample Sales",
            LocalPath = ProjectRoot,
            GitHubRepository = gitHub,
            DefaultBranch = "develop",
        }, "tester");
        if (install)
        {
            await Registry.InstallAsync(project.Id, overwriteConflicts: false);
        }

        return (await Registry.GetAsync(project.Id))!;
    }

    /// <summary>Starts an item and executes until the PR gate (approving the plan on the way).</summary>
    public async Task<Guid> RunToPrGateAsync(Guid projectId, string itemId = "FEAT-001")
    {
        var id = await Engine.StartRunAsync(projectId, itemId, "tester");
        await Engine.ExecuteAsync(id);
        await Engine.ApproveAsync(id, "lead");
        await Engine.ExecuteAsync(id);
        return id;
    }

    public async Task<WorkflowRun> GetRunAsync(Guid id)
    {
        await using var db = Db.CreateDbContext();
        return await db.Runs.AsNoTracking().Include(r => r.Steps.OrderBy(s => s.Sequence)).SingleAsync(r => r.Id == id);
    }

    public void Dispose()
    {
        Contexts.Dispose();
        Db.Dispose();
        _factory.Dispose();
        _project.Dispose();
    }
}

/// <summary>Records pull request requests and answers from <see cref="Next"/> (success with a URL by default).</summary>
public sealed class FakePullRequestPublisher : IPullRequestPublisher
{
    public List<PullRequestRequest> Requests { get; } = [];

    public Func<PullRequestRequest, PullRequestResult>? Next { get; set; }

    public Task<PullRequestResult> PublishAsync(PullRequestRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Task.FromResult(Next?.Invoke(request)
            ?? new PullRequestResult(true, $"https://github.com/{request.GitHubRepository}/pull/{41 + Requests.Count}", 41 + Requests.Count,
                Created: Requests.Count == 1, null));
    }
}
