using Factory.Contracts.Validation;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Intake;
using Factory.Orchestrator.Memory;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Workflow;
using Microsoft.EntityFrameworkCore;

namespace Factory.Tests.Infrastructure;

/// <summary>A real WorkflowEngine over SQLite, a temp backlog and a fake agent runner.</summary>
public sealed class EngineHarness : IDisposable
{
    private readonly TempDirectory _root = new();

    public EngineHarness(IWorkspaceVerifier? verifier = null, IMemoryRecall? recall = null, IMemoryCurationQueue? curations = null,
        FactoryOptions? options = null, Orchestrator.Design.IMockupCapture? mockupCapture = null)
    {
        File.Copy(RepoPaths.SampleBacklog("FEAT-001.md"), _root.Combine("backlog", "FEAT-001.md").EnsureDirectory());
        File.Copy(RepoPaths.SampleBacklog("BUG-001.md"), _root.Combine("backlog", "BUG-001.md"));
        File.Copy(RepoPaths.SampleBacklog("FEAT-002.md"), _root.Combine("backlog", "FEAT-002.md"));

        // The factory default tokens live in templates/design/ of the factory root (here: the harness root).
        File.Copy(Path.Combine(RepoPaths.Root, "templates", "design", "tokens.json"), _root.Combine("templates", "design", "tokens.json").EnsureDirectory());

        Paths = new FactoryPaths(_root.Path);
        Intake = new MarkdownIntakeProvider(Paths.BacklogDirectory);
        Db = new SqliteDbContextFactory();
        Engine = new WorkflowEngine(Db, Intake, Agents, new JsonSchemaArtifactValidator(), new FileArtifactStore(Paths), Queue,
            new RunNotifier(), Paths, verifier: verifier, memoryRecall: recall, curationQueue: curations,
            options: options is null ? null : Microsoft.Extensions.Options.Options.Create(options), mockupCapture: mockupCapture);
    }

    public string Root => _root.Path;

    public FactoryPaths Paths { get; }
    public MarkdownIntakeProvider Intake { get; }
    public SqliteDbContextFactory Db { get; }
    public FakeAgentRunner Agents { get; } = new();
    public RecordingRunQueue Queue { get; } = new();
    public WorkflowEngine Engine { get; }

    /// <summary>Starts FEAT-001, approves the plan and executes until the next gate or failure.</summary>
    public async Task<Guid> RunPastPlanApprovalAsync(string itemId = "FEAT-001")
    {
        var id = await StartAndRunToPlanApprovalAsync(itemId);
        await Engine.ApproveAsync(id, "lead");
        await Engine.ExecuteAsync(id);
        return id;
    }

    public async Task<WorkflowRun> GetRunAsync(Guid id)
    {
        await using var db = Db.CreateDbContext();
        return await db.Runs.AsNoTracking().Include(r => r.Steps.OrderBy(s => s.Sequence)).SingleAsync(r => r.Id == id);
    }

    /// <summary>Starts FEAT-001 and executes until the first gate (plan approval).</summary>
    public async Task<Guid> StartAndRunToPlanApprovalAsync(string itemId = "FEAT-001")
    {
        var id = await Engine.StartRunAsync(itemId, "tester");
        await Engine.ExecuteAsync(id);
        return id;
    }

    public void Dispose()
    {
        Intake.Dispose();
        Db.Dispose();
        _root.Dispose();
    }
}

internal static class PathExtensions
{
    public static string EnsureDirectory(this string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        return filePath;
    }
}
