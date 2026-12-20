using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Intake;
using Factory.Orchestrator.Workflow;
using Factory.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Factory.Tests.Agents;

/// <summary>Simulated mode drives the real engine through both rework loops with no Claude CLI.</summary>
public sealed class SimulatedScenarioTests : IDisposable
{
    private readonly TempDirectory _root = new();
    private readonly SqliteDbContextFactory _db = new();

    public SimulatedScenarioTests()
    {
        Directory.CreateDirectory(_root.Combine("backlog"));
        File.Copy(RepoPaths.SampleBacklog("FEAT-001.md"), _root.Combine("backlog", "FEAT-001.md"));
    }

    public void Dispose()
    {
        _db.Dispose();
        _root.Dispose();
    }

    private async Task<(Factory.Orchestrator.Persistence.WorkflowRun Run, FactoryPaths Paths)> RunToPrGateAsync(SimulatedScenario scenario)
    {
        var options = new FactoryOptions { Claude = { Mode = AgentRunnerMode.Simulated, SimulatedDelayMilliseconds = 0, SimulatedScenario = scenario } };
        var paths = new FactoryPaths(_root.Path, options);
        using var intake = new MarkdownIntakeProvider(paths.BacklogDirectory);
        var validator = new JsonSchemaArtifactValidator();
        var engine = new WorkflowEngine(_db, intake, new SimulatedAgentRunner(validator, Options.Create(options), paths), validator,
            new FileArtifactStore(paths), new RecordingRunQueue(), new RunNotifier(), paths);

        var id = await engine.StartRunAsync("FEAT-001", "demo");
        await engine.ExecuteAsync(id);
        await engine.ApproveAsync(id, "demo");
        await engine.ExecuteAsync(id);
        await using var db = _db.CreateDbContext();
        return (await db.Runs.AsNoTracking().SingleAsync(r => r.Id == id), paths);
    }

    [Fact]
    public async Task ReworkLoops_ShowsAFailedBuildRetry_AndOneReviewReworkCycle()
    {
        var (run, paths) = await RunToPrGateAsync(SimulatedScenario.ReworkLoops);

        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Equal(1, run.ReviewCycles);
        Assert.Equal(1, run.DevAttempts);
        var rework = FactoryJson.Deserialize<ReworkInstructionsArtifact>(run.ReworkJson!);
        Assert.Equal([ReworkTrigger.DevFailure, ReworkTrigger.ReviewCritical], rework.History.Append(rework.Current).Select(e => e.Trigger));
        var review = FactoryJson.Deserialize<ReviewReportArtifact>(run.ReviewJson!);
        Assert.Equal(0, ReviewAggregator.Tally(review).Critical);
        Assert.Equal(2, review.Cycle);
    }

    [Fact]
    public async Task HappyPath_PassesEveryStageFirstTime()
    {
        var (run, _) = await RunToPrGateAsync(SimulatedScenario.HappyPath);

        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Equal(0, run.ReviewCycles);
        Assert.Equal(1, run.DevAttempts);
        Assert.Null(run.ReworkJson);
    }

    [Fact]
    public async Task SimulatedQa_WritesRealPngsForEveryDevice_AndAUiAuditReport()
    {
        var (run, paths) = await RunToPrGateAsync(SimulatedScenario.HappyPath);
        var qa = FactoryJson.Deserialize<QaReportArtifact>(run.QaReportJson!);

        Assert.Equal(6, qa.Screenshots.Count); // 2 routes x 3 devices
        Assert.Equal(Enum.GetValues<DeviceKind>(), qa.Screenshots.Select(s => s.Device).Distinct().Order());
        foreach (var shot in qa.Screenshots)
        {
            var file = Path.Combine(paths.RunDirectory(run.Id), shot.Path);
            var bytes = await File.ReadAllBytesAsync(file);
            Assert.Equal([0x89, 0x50, 0x4E, 0x47], bytes[..4]);
        }

        Assert.True(File.Exists(Path.Combine(paths.RunDirectory(run.Id), qa.AuditDirectory, "ui-audit-report.json")));
        Assert.Equal((1440, 900), (qa.Screenshots[0].Width, qa.Screenshots[0].Height));
    }

    [Theory]
    [InlineData(DeviceKind.Desktop, 480, 300)]
    [InlineData(DeviceKind.Tablet, 256, 341)]
    [InlineData(DeviceKind.Mobile, 130, 281)]
    public void PlaceholderScreenshot_IsAValidPngOfTheScaledViewport(DeviceKind device, int width, int height)
    {
        var png = PlaceholderScreenshot.Create(device);

        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
        Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(png, 12, 4));
        Assert.Equal(width, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
        Assert.Equal(height, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
        Assert.Equal("IEND", System.Text.Encoding.ASCII.GetString(png, png.Length - 8, 4));
    }
}
