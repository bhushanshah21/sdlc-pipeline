using Factory.Contracts.Artifacts;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Projects;
using Factory.Orchestrator.Workflow;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Projects;

/// <summary>Runs work inside the project repository and record which factory and agent versions built them.</summary>
public sealed class ProjectRunTests : IDisposable
{
    private readonly ProjectHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task StartRun_RecordsTheFactoryVersionAndEveryAgentsVersionAndHash()
    {
        var project = await _h.RegisterAndInstallAsync();

        var id = await _h.Engine.StartRunAsync(project.Id, "FEAT-001", "tester");
        var run = await _h.GetRunAsync(id);

        Assert.Equal(project.Id, run.ProjectId);
        Assert.Equal(FactoryVersion.Build, run.FactoryVersion);
        var versions = FactoryJson.Deserialize<RunVersionSnapshot>(run.AgentVersionsJson!);
        Assert.Equal(FactoryVersion.Current, versions.ManifestFactoryVersion);
        Assert.Equal(project.Key, versions.ProjectKey);
        Assert.Equal(9, versions.Agents.Count);
        Assert.All(versions.Agents, a =>
        {
            Assert.Equal(TestProjects.AgentVersion(a.Name), a.Version);
            Assert.True(a.Tracked);
            Assert.False(a.ChangedLocally);
            Assert.Equal(64, a.Sha256.Length);
        });
        Assert.Contains($"agents: curator {TestProjects.AgentVersion("curator")}, designer {TestProjects.AgentVersion("designer")}, developer {TestProjects.AgentVersion("developer")}", run.Steps[0].Message,
            StringComparison.Ordinal);

        // The run's own copy lives in the project's (git-ignored) run folder, never in the factory.
        var file = Path.Combine(_h.ProjectRoot, ".sdlc", "runs", id.ToString("D"), WorkflowEngine.RunVersionsFileName);
        Assert.Equal(versions, FactoryJson.Deserialize<RunVersionSnapshot>(await File.ReadAllTextAsync(file)) with { Agents = versions.Agents });
        Assert.False(Directory.Exists(Path.Combine(_h.FactoryRoot, ".sdlc", "runs")));
    }

    [Fact]
    public async Task AnAgentEditedInTheProject_IsRecordedAsChangedLocally_InTheRunAndItsStepLog()
    {
        var project = await _h.RegisterAndInstallAsync();
        var intakeFile = Path.Combine(_h.ProjectRoot, ".claude", "agents", "intake.md");
        var intakeVersion = TestProjects.AgentVersion("intake");
        await File.WriteAllTextAsync(intakeFile,
            (await File.ReadAllTextAsync(intakeFile)).Replace($"version: {intakeVersion}", $"version: {intakeVersion}-local", StringComparison.Ordinal));

        var id = await _h.Engine.StartRunAsync(project.Id, "FEAT-001", "tester");
        await _h.Engine.ExecuteAsync(id);
        var run = await _h.GetRunAsync(id);

        var intake = FactoryJson.Deserialize<RunVersionSnapshot>(run.AgentVersionsJson!).Agents.Single(a => a.Name == "intake");
        Assert.True(intake.ChangedLocally);
        Assert.Equal($"{intakeVersion}-local", intake.Version);
        Assert.Equal(intakeVersion, intake.InstalledVersion);
        var step = run.Steps.Single(s => s.AgentName == AgentCatalog.Intake);
        Assert.Equal($"{intakeVersion}-local", step.AgentVersion);
        Assert.Equal(AssetFile.Hash(await File.ReadAllTextAsync(intakeFile)), step.AgentSha256);
        var planner = run.Steps.Single(s => s.AgentName == AgentCatalog.Planner);
        Assert.Equal(TestProjects.AgentVersion("planner"), planner.AgentVersion);
    }

    [Fact]
    public async Task EveryAgent_RunsInTheProjectRepository_AndArtifactsLandThere()
    {
        var project = await _h.RegisterAndInstallAsync();

        var id = await _h.RunToPrGateAsync(project.Id);

        Assert.Equal(WorkflowStage.AwaitingPrApproval, (await _h.GetRunAsync(id)).Stage);
        Assert.All(_h.Agents.Calls, call =>
        {
            Assert.NotNull(call.Paths);
            Assert.Equal(_h.ProjectRoot, call.Paths.RepositoryRoot);
            Assert.Equal(_h.ProjectRoot, call.Paths.WorkspaceDirectory);
        });
        var runDir = Path.Combine(_h.ProjectRoot, ".sdlc", "runs", id.ToString("D"));
        Assert.True(File.Exists(Path.Combine(runDir, "01_intake.json")));
        Assert.True(File.Exists(Path.Combine(runDir, "05_combined_review.json")));
        var dev = _h.Agents.Calls.First(c => c.AgentName == AgentCatalog.Developer);
        Assert.Contains("Base branch: develop", dev.Prompt, StringComparison.Ordinal);
        Assert.Contains("Working directory: the project repository root", dev.Prompt, StringComparison.Ordinal);
        Assert.Contains("dotnet build --nologo ; dotnet test --nologo --no-build", dev.Prompt, StringComparison.Ordinal);
        var qa = _h.Agents.Calls.First(c => c.AgentName == AgentCatalog.Qa);
        Assert.Contains($"Audit tool: {Path.Combine(_h.FactoryRoot, "tools", "playwright-audit", "audit.mjs")}", qa.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartRun_NeedsAProject_AndTheFactoryFilesInstalledInIt()
    {
        var project = await _h.RegisterAndInstallAsync(install: false);

        var noProject = await Assert.ThrowsAsync<InvalidOperationException>(() => _h.Engine.StartRunAsync(null, "FEAT-001", "t"));
        var notInstalled = await Assert.ThrowsAsync<InvalidOperationException>(() => _h.Engine.StartRunAsync(project.Id, "FEAT-001", "t"));

        Assert.Contains("Choose a project", noProject.Message, StringComparison.Ordinal);
        Assert.Contains("not installed", notInstalled.Message, StringComparison.Ordinal);
        await _h.Registry.SetArchivedAsync(project.Id, true);
        await _h.Registry.InstallAsync(project.Id, false);
        Assert.Contains("archived", (await Assert.ThrowsAsync<InvalidOperationException>(() => _h.Engine.StartRunAsync(project.Id, "FEAT-001", "t"))).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSameTicketId_CanRunInTwoProjectsAtOnce()
    {
        var first = await _h.RegisterAndInstallAsync();
        using var other = TestProjects.CreateProjectRepository();
        var second = await _h.Registry.RegisterAsync(new ProjectRegistration { Name = "Other", LocalPath = other.Path }, "t");
        await _h.Registry.InstallAsync(second.Id, false);

        var a = await _h.Engine.StartRunAsync(first.Id, "FEAT-001", "t");
        var b = await _h.Engine.StartRunAsync(second.Id, "FEAT-001", "t");

        Assert.NotEqual(a, b);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _h.Engine.StartRunAsync(first.Id, "FEAT-001", "t"));
        Assert.Contains("status: in-progress", await File.ReadAllTextAsync(Path.Combine(other.Path, "backlog", "FEAT-001.md")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProjectBuildCommands_AreUsedForTheOrchestratorsOwnVerification()
    {
        var verifier = new RecordingVerifier();
        var project = await _h.RegisterAndInstallAsync();
        await _h.Registry.UpdateAsync(project.Id, new ProjectRegistration
        {
            Name = project.Name, Key = project.Key, LocalPath = project.LocalPath, BuildCommands = "dotnet build Sales.sln\ndotnet test Sales.sln",
        });
        var engine = new WorkflowEngine(_h.Db, NullIntakeProvider.Instance, _h.Agents, new Factory.Contracts.Validation.JsonSchemaArtifactValidator(),
            new FileArtifactStore(_h.Contexts), _h.Queue, new RunNotifier(), _h.FactoryPaths, verifier: verifier, projects: _h.Contexts);

        var id = await engine.StartRunAsync(project.Id, "FEAT-001", "t");
        await engine.ExecuteAsync(id);
        await engine.ApproveAsync(id, "lead");
        await engine.ExecuteAsync(id);

        var target = Assert.Single(verifier.Targets);
        Assert.Equal(_h.ProjectRoot, target.WorkingDirectory);
        Assert.Equal(["dotnet build Sales.sln", "dotnet test Sales.sln"], target.Commands);
    }

    private sealed class RecordingVerifier : IWorkspaceVerifier
    {
        public List<WorkspaceTarget> Targets { get; } = [];

        public Task<WorkspaceVerification> VerifyAsync(Guid runId, WorkspaceTarget target, CancellationToken cancellationToken)
        {
            Targets.Add(target);
            return Task.FromResult(WorkspaceVerification.Skipped);
        }
    }
}
