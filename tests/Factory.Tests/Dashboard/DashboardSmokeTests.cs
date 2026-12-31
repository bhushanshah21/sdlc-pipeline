using System.Net;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Workflow;
using Factory.Tests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Factory.Tests.Dashboard;

/// <summary>
/// Boots the real Blazor dashboard (prerendered HTML) with SQLite instead of SQL Server and the
/// simulated agent runner, and checks each page renders with live data.
/// </summary>
public sealed class DashboardSmokeTests : IClassFixture<DashboardSmokeTests.DashboardFactory>
{
    private readonly DashboardFactory _factory;

    public DashboardSmokeTests(DashboardFactory factory) => _factory = factory;

    [Fact]
    public async Task BacklogPage_ListsPendingItems_WithStartRunButtons()
    {
        await _factory.ProjectIdAsync();
        using var client = _factory.CreateClient();

        var html = await client.GetStringAsync("/");

        Assert.Contains("Pending items", html, StringComparison.Ordinal);
        Assert.Contains("BUG-001", html, StringComparison.Ordinal);
        Assert.Contains("Start Run", html, StringComparison.Ordinal);
        Assert.Contains("Quick create", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PipelinePage_ShowsEveryStageColumn()
    {
        using var client = _factory.CreateClient();

        var html = await client.GetStringAsync("/pipeline");

        foreach (var stage in WorkflowStageExtensions.PipelineOrder.Append(WorkflowStage.Failed))
        {
            Assert.Contains(stage.ToDisplayName(), html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RunDetailPage_ShowsArtifactsStepLogAndApprovalControls()
    {
        var engine = _factory.Services.GetRequiredService<IWorkflowEngine>();
        var runId = await engine.StartRunAsync(await _factory.ProjectIdAsync(), "FEAT-001", "smoke-test");
        await engine.ExecuteAsync(runId);
        await WaitForStageAsync(runId, WorkflowStage.AwaitingPlanApproval);
        using var client = _factory.CreateClient();

        var html = await client.GetStringAsync($"/runs/{runId}");

        Assert.Contains("FEAT-001", html, StringComparison.Ordinal);
        Assert.Contains("Awaiting Plan Approval", html, StringComparison.Ordinal);
        Assert.Contains("02_plan.json", html, StringComparison.Ordinal);
        Assert.Contains("Reject with feedback", html, StringComparison.Ordinal);
        Assert.Contains("Resume", html, StringComparison.Ordinal);
        Assert.Contains("Step log", html, StringComparison.Ordinal);

        // The last agent's steps stay on the page after it finishes (simulated agents report a few).
        Assert.Contains("Live progress", html, StringComparison.Ordinal);
        Assert.Contains("planner", html, StringComparison.Ordinal);
        Assert.Contains("Read backlog/FEAT-001.md", html, StringComparison.Ordinal);
        Assert.Contains("Finished after", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunDetailPage_WhileAnAgentWorks_ShowsItsLatestStepToDoListAndEditedFiles()
    {
        var runId = Guid.NewGuid();
        var projectId = await _factory.ProjectIdAsync();
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<FactoryDbContext>>().CreateDbContextAsync())
        {
            db.Runs.Add(new WorkflowRun
            {
                Id = runId, ProjectId = projectId, ItemId = "FEAT-905", ItemTitle = "Live progress", Source = "markdown", CreatedBy = "t",
                CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow, Stage = WorkflowStage.Developing, IsExecuting = true, DevAttempts = 2,
            });
            await db.SaveChangesAsync();
        }

        var store = _factory.Services.GetRequiredService<Factory.Orchestrator.Agents.IAgentProgressStore>();
        using var session = store.Begin(new Factory.Orchestrator.Agents.AgentProgressStart(runId, "developer", WorkflowStage.Developing, 2));
        session.SetTodos([new("Add the region filter", "completed"), new("Write the tests", "in_progress"), new("Run the build", "pending")]);
        session.Report(new(DateTime.UtcNow, Factory.Orchestrator.Agents.AgentActivityKind.Tool, "Edit SampleApp/Components/Pages/Sales.razor", "Edit",
            "SampleApp/Components/Pages/Sales.razor"));
        session.Report(new(DateTime.UtcNow.AddMinutes(-4), Factory.Orchestrator.Agents.AgentActivityKind.Tool, "Run: dotnet test --nologo", "Bash",
            ToolUseId: "toolu_test"));
        using var client = _factory.CreateClient();

        var html = await client.GetStringAsync($"/runs/{runId}");

        Assert.Contains("Running for", html, StringComparison.Ordinal);
        Assert.Contains("attempt 2", html, StringComparison.Ordinal);
        Assert.Contains("Now: Run: dotnet test --nologo (running for 4m", html, StringComparison.Ordinal);
        Assert.Contains("step-running", html, StringComparison.Ordinal);
        Assert.Contains("1 of 3 done", html, StringComparison.Ordinal);
        Assert.Contains("2 tool calls", html, StringComparison.Ordinal);
        Assert.Contains("SampleApp/Components/Pages/Sales.razor", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunDetailPage_OffersStopWhileAnAgentStageRuns_AndResumeOncePaused_AndThePipelineShowsTheKillSwitch()
    {
        var projectId = await _factory.ProjectIdAsync();
        var running = Guid.NewGuid();
        var paused = Guid.NewGuid();
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<FactoryDbContext>>().CreateDbContextAsync())
        {
            db.Runs.Add(new WorkflowRun
            {
                Id = running, ProjectId = projectId, ItemId = "FEAT-906", ItemTitle = "Stop me", Source = "markdown", CreatedBy = "t",
                CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow, Stage = WorkflowStage.Developing, IsExecuting = true,
            });
            db.Runs.Add(new WorkflowRun
            {
                Id = paused, ProjectId = projectId, ItemId = "FEAT-907", ItemTitle = "Paused after restart", Source = "markdown", CreatedBy = "t",
                CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow, Stage = WorkflowStage.QaTesting, IsPaused = true, PausedBy = "system",
                PausedUtc = DateTime.UtcNow, PauseReason = "The factory restarted while this run was in QA Testing.",
            });
            await db.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();

        var runningHtml = await client.GetStringAsync($"/runs/{running}");
        Assert.Contains("Ends the running agent and its child processes", runningHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("data-testid=\"paused-banner\"", runningHtml, StringComparison.Ordinal);

        var pausedHtml = await client.GetStringAsync($"/runs/{paused}");
        Assert.Contains("Paused in QA Testing", pausedHtml, StringComparison.Ordinal);
        Assert.Contains("The factory restarted while this run was in QA Testing.", pausedHtml, StringComparison.Ordinal);
        Assert.Contains("Resume QA Testing", pausedHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("Ends the running agent", pausedHtml, StringComparison.Ordinal);

        var board = await client.GetStringAsync("/pipeline");
        Assert.Contains("Stop all runs", board, StringComparison.Ordinal);
        Assert.Contains("data-testid=\"resume-all\"", board, StringComparison.Ordinal);
        Assert.Matches(@"Resume \d+ paused", board);
        Assert.Contains(">Paused<", board, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunDetailPage_AtPrGate_ShowsFindingsSeverityBadgesCountersAndCompleteButton()
    {
        var engine = _factory.Services.GetRequiredService<IWorkflowEngine>();
        var runId = await engine.StartRunAsync(await _factory.ProjectIdAsync(), "FEAT-901", "smoke-test");
        await engine.ExecuteAsync(runId);
        await WaitForStageAsync(runId, WorkflowStage.AwaitingPlanApproval);
        await engine.ApproveAsync(runId, "smoke-test");
        await engine.ExecuteAsync(runId);
        await WaitForStageAsync(runId, WorkflowStage.AwaitingPrApproval);
        using var client = _factory.CreateClient();

        var html = await client.GetStringAsync($"/runs/{runId}");

        Assert.Contains("Approve &amp; Complete PR", html, StringComparison.Ordinal);
        Assert.Contains("Dev attempt", html, StringComparison.Ordinal);
        Assert.Contains("1/3", html, StringComparison.Ordinal);       // dev attempt in the second review cycle
        Assert.Contains("1/2", html, StringComparison.Ordinal);       // one review rework cycle used
        Assert.Contains("OWASP Security", html, StringComparison.Ordinal);
        Assert.Contains("UI/UX &amp; ADA", html, StringComparison.Ordinal);
        Assert.Contains("Severity: Suggestion", html, StringComparison.Ordinal);
        Assert.Contains("Device previews", html, StringComparison.Ordinal);
        Assert.Contains("Rework history (2)", html, StringComparison.Ordinal);
        Assert.Contains("feat/FEAT-901", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunDetailPage_ForAFailedRun_OffersResumeFromStageButtons()
    {
        var engine = _factory.Services.GetRequiredService<IWorkflowEngine>();
        var runId = await engine.StartRunAsync(await _factory.ProjectIdAsync(), "FEAT-902", "smoke-test");
        await engine.ExecuteAsync(runId);
        await WaitForStageAsync(runId, WorkflowStage.AwaitingPlanApproval);
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var run = await db.Runs.SingleAsync(r => r.Id == runId);
            run.Stage = WorkflowStage.Failed;
            run.FailedAtStage = WorkflowStage.Developing;
            run.LastError = "Development failed on attempt 3 of 3: The build failed.";
            await db.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();
        var html = await client.GetStringAsync($"/runs/{runId}");

        Assert.Contains("Resume from Developing", html, StringComparison.Ordinal);
        Assert.Contains("Resume from Planning", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Resume from QA Testing", html, StringComparison.Ordinal); // no 03_dev_result.json yet
        Assert.Contains("attempt 3 of 3", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScreenshotEndpoint_ServesPngsFromTheRunFolder_Only()
    {
        var runId = Guid.NewGuid();
        var projectId = await _factory.ProjectIdAsync();
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<FactoryDbContext>>().CreateDbContextAsync())
        {
            db.Runs.Add(new WorkflowRun
            {
                Id = runId, ProjectId = projectId, ItemId = "FEAT-950", ItemTitle = "Screenshots", Source = "markdown", CreatedBy = "t",
                CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        // Run files live in the project's own repository, not in the factory.
        var runDir = Path.Combine(_factory.ProjectRoot, ".sdlc", "runs", runId.ToString("D"));
        var shot = Path.Combine(runDir, "qa", "cycle-1-attempt-1", "screenshots", "mobile", "home.png");
        Directory.CreateDirectory(Path.GetDirectoryName(shot)!);
        await File.WriteAllBytesAsync(shot, Factory.Orchestrator.Agents.PlaceholderScreenshot.Create(Factory.Contracts.Artifacts.DeviceKind.Mobile));
        await File.WriteAllTextAsync(Path.Combine(runDir, "04_qa_report.json"), "{}");
        using var client = _factory.CreateClient();

        var ok = await client.GetAsync($"/run-files/{runId}/qa/cycle-1-attempt-1/screenshots/mobile/home.png");
        var json = await client.GetAsync($"/run-files/{runId}/04_qa_report.json");
        var traversal = await client.GetAsync($"/run-files/{runId}/..%2F..%2F..%2Fbacklog%2FFEAT-001.md");
        var missing = await client.GetAsync($"/run-files/{runId}/qa/nothing.png");
        var unknownRun = await client.GetAsync($"/run-files/{Guid.NewGuid()}/qa/cycle-1-attempt-1/screenshots/mobile/home.png");

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("image/png", ok.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", ok.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(HttpStatusCode.NotFound, json.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, traversal.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownRun.StatusCode);
    }

    [Fact]
    public async Task UiItem_StopsAtTheDesignGate_WithLiveMockupsScreenshotsSlotAndTheStyleSheet()
    {
        var engine = _factory.Services.GetRequiredService<IWorkflowEngine>();
        var runId = await engine.StartRunAsync(await _factory.ProjectIdAsync(), "FEAT-904", "smoke-test");
        await engine.ExecuteAsync(runId);
        await WaitForStageAsync(runId, WorkflowStage.AwaitingPlanApproval);
        await engine.ApproveAsync(runId, "smoke-test");
        await engine.ExecuteAsync(runId);
        await WaitForStageAsync(runId, WorkflowStage.AwaitingDesignApproval);
        using var client = _factory.CreateClient();

        var html = await client.GetStringAsync($"/runs/{runId}");

        Assert.Contains("Awaiting Design Approval", html, StringComparison.Ordinal);
        Assert.Contains("Approve design", html, StringComparison.Ordinal);
        Assert.Contains("Reject with feedback", html, StringComparison.Ordinal);
        Assert.Contains("Sales orders", html, StringComparison.Ordinal);
        Assert.Contains($"src=\"/design-files/{runId:D}/design/rev-1/screens/sales-orders.html\" sandbox=\"allow-scripts\"", html, StringComparison.Ordinal);
        Assert.Contains("Color and style sheet", html, StringComparison.Ordinal);
        Assert.Contains("Uses only design tokens", html, StringComparison.Ordinal);
        Assert.Contains("All 24 contrast pairs pass", html, StringComparison.Ordinal);
        Assert.Contains("Screenshots: Skipped", html, StringComparison.Ordinal); // Simulated mode takes none

        // The mockup is served from the project's run folder, in a sandbox without same-origin rights.
        var mockup = await client.GetAsync($"/design-files/{runId:D}/design/rev-1/screens/sales-orders.html");
        var css = await client.GetAsync($"/design-files/{runId:D}/design/rev-1/tokens.css");
        var sheet = await client.GetStringAsync($"/design-files/{runId:D}/design/rev-1/styles.html");
        var check = await client.GetAsync($"/design-files/{runId:D}/02_design_check.json");
        var traversal = await client.GetAsync($"/design-files/{runId:D}/design/..%2F..%2F..%2F..%2Fbacklog%2FFEAT-904.md");
        Assert.Equal(HttpStatusCode.OK, mockup.StatusCode);
        Assert.Equal("text/html", mockup.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Factory.Dashboard.Endpoints.DesignFileEndpoints.SandboxPolicy, mockup.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", mockup.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);
        Assert.Contains("--color-brand-primary", await css.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("Contrast (WCAG 2.1 AA)", sheet, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, check.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, traversal.StatusCode);

        await engine.ApproveAsync(runId, "smoke-test");
        await engine.ExecuteAsync(runId);
        await WaitForStageAsync(runId, WorkflowStage.AwaitingPrApproval);
    }

    [Fact]
    public async Task ProjectPage_ShowsTheDesignTokensPaletteAndContrast()
    {
        var projectId = await _factory.ProjectIdAsync();
        using var client = _factory.CreateClient();

        var detail = await client.GetStringAsync($"/projects/{projectId}?tab=tokens");

        Assert.Contains("Design tokens", detail, StringComparison.Ordinal);
        Assert.Contains("Regenerate tokens.css and styles.html", detail, StringComparison.Ordinal);
        Assert.Contains("--color-brand-primary", detail, StringComparison.Ordinal);
        Assert.Contains("background-color: #0b5cad", detail, StringComparison.Ordinal);
        Assert.Contains("all 24 contrast pairs meet WCAG 2.1 AA", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MemoryPage_ShowsStoreStatusSearchAndTheReviewTabs()
    {
        using var client = _factory.CreateClient();

        var html = await client.GetStringAsync("/memory");

        Assert.Contains("Memory &amp; Lessons Learned", html, StringComparison.Ordinal);
        Assert.Contains("Store reachable", html, StringComparison.Ordinal);
        Assert.Contains("local-hash-384", html, StringComparison.Ordinal);
        Assert.Contains("Search past runs and lessons", html, StringComparison.Ordinal);
        Assert.Contains("Rule suggestions (", html, StringComparison.Ordinal);
        Assert.Contains("Lessons learned (", html, StringComparison.Ordinal);
        Assert.Contains("Curations (", html, StringComparison.Ordinal);
        var suggestions = await client.GetStringAsync("/memory?tab=suggestions");
        Assert.Contains("Nothing edits CLAUDE.md or .claude/rules/ automatically", suggestions, StringComparison.Ordinal);
        Assert.Contains("href=\"memory\"", html, StringComparison.Ordinal); // nav link
    }

    [Fact]
    public async Task ApprovingAPr_CuratesTheRun_IntoMemory_AndTheNextRunRecallsIt()
    {
        var engine = _factory.Services.GetRequiredService<IWorkflowEngine>();
        var runId = await engine.StartRunAsync(await _factory.ProjectIdAsync(), "FEAT-903", "smoke-test");
        await engine.ExecuteAsync(runId);
        await WaitForStageAsync(runId, WorkflowStage.AwaitingPlanApproval);
        await engine.ApproveAsync(runId, "smoke-test");
        await engine.ExecuteAsync(runId);
        await WaitForStageAsync(runId, WorkflowStage.AwaitingPrApproval);

        await engine.ApproveAsync(runId, "smoke-test", "Approved in the smoke test");
        var curation = await WaitForCurationAsync(runId);

        Assert.Equal(CurationStatus.Succeeded, curation.Status);
        Assert.Equal(1, curation.IndexedRuns);
        Assert.True(curation.IndexedLessons >= 2, $"lessons: {curation.IndexedLessons}"); // build failure + OWASP critical
        using var client = _factory.CreateClient();
        var memory = await client.GetStringAsync("/memory?q=region+filter+sales+page");
        Assert.Contains("FEAT-903", memory, StringComparison.Ordinal);
        Assert.Contains("Similarity", memory, StringComparison.Ordinal);
        Assert.Contains("rule suggestion(s) from the Memory Curator are waiting", memory, StringComparison.Ordinal);
        var lessons = await client.GetStringAsync("/memory?tab=lessons&q=SQL+injection");
        Assert.Contains("SQL injection through FromSqlRaw interpolation", lessons, StringComparison.Ordinal);
        Assert.Contains("Owasp", lessons, StringComparison.Ordinal);
        var suggestions = await client.GetStringAsync("/memory?tab=suggestions");
        Assert.Contains(".claude/rules/data-access.md", suggestions, StringComparison.Ordinal);
        Assert.Contains("Accept", suggestions, StringComparison.Ordinal);
        var detail = await client.GetStringAsync($"/runs/{runId}");
        Assert.Contains("Memory (", detail, StringComparison.Ordinal);
        Assert.Contains("06_curated_memory.json", detail, StringComparison.Ordinal);

        // The same ticket again: pre-flight recall finds the approved run and flags a potential duplicate.
        var again = await engine.StartRunAsync(await _factory.ProjectIdAsync(), "FEAT-903", "smoke-test");
        await engine.ExecuteAsync(again);
        await WaitForStageAsync(again, WorkflowStage.AwaitingPlanApproval);
        var rerun = await client.GetStringAsync($"/runs/{again}");
        var notes = (await _factory.Services.GetRequiredService<WorkflowQueries>().GetRunAsync(again))!.Steps
            .Where(s => s.Actor == "memory").Select(s => s.Message).ToList();
        Assert.True(rerun.Contains("Potential duplicate", StringComparison.Ordinal), string.Join(" | ", notes));
    }

    [Fact]
    public async Task ProjectsPages_ListTheProject_AndShowItsInstalledAgentsWithVersions()
    {
        var projectId = await _factory.ProjectIdAsync();
        using var client = _factory.CreateClient();

        var list = await client.GetStringAsync("/projects");
        var detail = await client.GetStringAsync($"/projects/{projectId}");

        Assert.Contains("Sample Sales", list, StringComparison.Ordinal);
        Assert.Contains($"Factory {Factory.Orchestrator.Projects.FactoryVersion.Current}", list, StringComparison.Ordinal);
        Assert.Contains("Register a project", list, StringComparison.Ordinal);
        Assert.Contains("href=\"projects\"", list, StringComparison.Ordinal); // nav link
        Assert.Contains(".claude/agents/developer.md", detail, StringComparison.Ordinal);
        Assert.Contains("Up to date", detail, StringComparison.Ordinal);
        Assert.Contains("Upgrade selected", detail, StringComparison.Ordinal);
        Assert.Contains(_factory.ProjectRoot, detail, StringComparison.Ordinal);

        // No database packages in the fixture project: the default (SQL Server) rules are the ones installed.
        Assert.Contains("<td data-label=\"Database\" class=\"mud-table-cell\">SQL Server</td>", list, StringComparison.Ordinal);
        Assert.Contains("Database: SQL Server", detail, StringComparison.Ordinal);
        Assert.Contains(".claude/rules/sqlserver.md", detail, StringComparison.Ordinal);
        Assert.Contains(".claude/rules/data-access.md", detail, StringComparison.Ordinal);
        Assert.DoesNotContain(".claude/rules/postgres.md", detail, StringComparison.Ordinal);
        Assert.Contains("database from the clone", list, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunDetailPage_ShowsTheProjectAndTheAgentVersionsTheRunUsed()
    {
        var engine = _factory.Services.GetRequiredService<IWorkflowEngine>();
        var runId = await engine.StartRunAsync(await _factory.ProjectIdAsync(), "BUG-001", "smoke-test");
        using var client = _factory.CreateClient();

        var html = await client.GetStringAsync($"/runs/{runId}");
        var log = (await _factory.Services.GetRequiredService<WorkflowQueries>().GetRunAsync(runId))!;

        Assert.Contains("Sample Sales", html, StringComparison.Ordinal);
        Assert.Contains("Versions", html, StringComparison.Ordinal);
        Assert.NotNull(log.AgentVersionsJson);
        Assert.Contains($"reviewer-security {TestProjects.AgentVersion("reviewer-security")}", log.Steps[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownRun_ShowsANotFoundMessage()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync($"/runs/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("was not found", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private async Task WaitForStageAsync(Guid runId, WorkflowStage stage)
    {
        var queries = _factory.Services.GetRequiredService<WorkflowQueries>();
        for (var i = 0; i < 100; i++)
        {
            if ((await queries.GetRunAsync(runId))?.Stage == stage)
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"Run {runId} never reached {stage}.");
    }

    private async Task<MemoryCuration> WaitForCurationAsync(Guid runId)
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<FactoryDbContext>>();
        for (var i = 0; i < 200; i++)
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var curation = await db.MemoryCurations.AsNoTracking().FirstOrDefaultAsync(c => c.RunId == runId);
            if (curation is { Status: CurationStatus.Succeeded or CurationStatus.Failed })
            {
                return curation;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"Run {runId} was never curated.");
        return null!;
    }

    public sealed class DashboardFactory : WebApplicationFactory<Program>
    {
        private readonly TempDirectory _root = TestProjects.CreateFactoryRoot();
        private readonly TempDirectory _project = TestProjects.CreateProjectRepository();
        private readonly SqliteDbContextFactory _db = new();
        private readonly SemaphoreSlim _registerLock = new(1, 1);
        private Guid? _projectId;

        public DashboardFactory()
        {
            var feature = File.ReadAllText(RepoPaths.SampleBacklog("FEAT-001.md"));
            File.WriteAllText(_project.Combine("backlog", "FEAT-901.md"), feature.Replace("FEAT-001", "FEAT-901", StringComparison.Ordinal));
            File.WriteAllText(_project.Combine("backlog", "FEAT-902.md"), feature.Replace("FEAT-001", "FEAT-902", StringComparison.Ordinal));
            File.WriteAllText(_project.Combine("backlog", "FEAT-903.md"), feature.Replace("FEAT-001", "FEAT-903", StringComparison.Ordinal));
            var ui = File.ReadAllText(RepoPaths.SampleBacklog("FEAT-002.md"));
            File.WriteAllText(_project.Combine("backlog", "FEAT-904.md"), ui.Replace("FEAT-002", "FEAT-904", StringComparison.Ordinal));
        }

        /// <summary>The factory root (templates, schemas); no backlog or code of its own.</summary>
        public string RepositoryRoot => _root.Path;

        /// <summary>The registered project repository the runs work in.</summary>
        public string ProjectRoot => _project.Path;

        /// <summary>Registers the project and installs the factory's files into it, once.</summary>
        public async Task<Guid> ProjectIdAsync()
        {
            await _registerLock.WaitAsync();
            try
            {
                if (_projectId is null)
                {
                    var registry = Services.GetRequiredService<Factory.Orchestrator.Projects.ProjectRegistry>();
                    var project = await registry.RegisterAsync(new Factory.Orchestrator.Projects.ProjectRegistration
                    {
                        Name = "Sample Sales",
                        LocalPath = _project.Path,
                    }, "smoke-test");
                    await registry.InstallAsync(project.Id, overwriteConflicts: false);
                    _projectId = project.Id;
                }

                return _projectId.Value;
            }
            finally
            {
                _registerLock.Release();
            }
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Factory:RepositoryRoot", _root.Path);
            builder.UseSetting("Factory:WatchBacklog", "false");
            builder.UseSetting("Factory:ApplyMigrationsOnStartup", "false");
            builder.UseSetting("Factory:Claude:Mode", "Simulated");
            builder.UseSetting("Factory:Claude:SimulatedDelayMilliseconds", "0");
            builder.UseSetting("Factory:Memory:Store", "InMemory");

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<FactoryDbContext>>();
                services.RemoveAll<IDbContextFactory<FactoryDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<FactoryDbContext>>();
                services.AddSingleton<IDbContextFactory<FactoryDbContext>>(_db);
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _db.Dispose();
                _root.Dispose();
                _project.Dispose();
                _registerLock.Dispose();
            }
        }
    }
}
