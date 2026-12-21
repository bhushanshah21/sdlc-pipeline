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
        var runId = await engine.StartRunAsync("FEAT-001", "smoke-test");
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
    }

    [Fact]
    public async Task RunDetailPage_AtPrGate_ShowsFindingsSeverityBadgesCountersAndCompleteButton()
    {
        var engine = _factory.Services.GetRequiredService<IWorkflowEngine>();
        var runId = await engine.StartRunAsync("FEAT-901", "smoke-test");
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
        var runId = await engine.StartRunAsync("FEAT-902", "smoke-test");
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
        var runDir = Path.Combine(_factory.RepositoryRoot, ".sdlc", "runs", runId.ToString("D"));
        var shot = Path.Combine(runDir, "qa", "cycle-1-attempt-1", "screenshots", "mobile", "home.png");
        Directory.CreateDirectory(Path.GetDirectoryName(shot)!);
        await File.WriteAllBytesAsync(shot, Factory.Orchestrator.Agents.PlaceholderScreenshot.Create(Factory.Contracts.Artifacts.DeviceKind.Mobile));
        await File.WriteAllTextAsync(Path.Combine(runDir, "04_qa_report.json"), "{}");
        using var client = _factory.CreateClient();

        var ok = await client.GetAsync($"/run-files/{runId}/qa/cycle-1-attempt-1/screenshots/mobile/home.png");
        var json = await client.GetAsync($"/run-files/{runId}/04_qa_report.json");
        var traversal = await client.GetAsync($"/run-files/{runId}/..%2F..%2F..%2Fbacklog%2FFEAT-001.md");
        var missing = await client.GetAsync($"/run-files/{runId}/qa/nothing.png");

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("image/png", ok.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", ok.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(HttpStatusCode.NotFound, json.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, traversal.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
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

    public sealed class DashboardFactory : WebApplicationFactory<Program>
    {
        private readonly TempDirectory _root = new();
        private readonly SqliteDbContextFactory _db = new();

        public DashboardFactory()
        {
            Directory.CreateDirectory(_root.Combine("backlog"));
            File.Copy(RepoPaths.SampleBacklog("FEAT-001.md"), _root.Combine("backlog", "FEAT-001.md"));
            File.Copy(RepoPaths.SampleBacklog("BUG-001.md"), _root.Combine("backlog", "BUG-001.md"));
            var feature = File.ReadAllText(RepoPaths.SampleBacklog("FEAT-001.md"));
            File.WriteAllText(_root.Combine("backlog", "FEAT-901.md"), feature.Replace("FEAT-001", "FEAT-901", StringComparison.Ordinal));
            File.WriteAllText(_root.Combine("backlog", "FEAT-902.md"), feature.Replace("FEAT-001", "FEAT-902", StringComparison.Ordinal));
        }

        public string RepositoryRoot => _root.Path;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Factory:RepositoryRoot", _root.Path);
            builder.UseSetting("Factory:WatchBacklog", "false");
            builder.UseSetting("Factory:ApplyMigrationsOnStartup", "false");
            builder.UseSetting("Factory:Claude:Mode", "Simulated");
            builder.UseSetting("Factory:Claude:SimulatedDelayMilliseconds", "0");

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
            }
        }
    }
}
