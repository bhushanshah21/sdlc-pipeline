using Factory.Contracts.Artifacts;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Design;
using Factory.Orchestrator.Persistence;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Design;

/// <summary>The Design stage end to end on the real engine (SQLite, fake agents): UI items only, the token check, the gate.</summary>
public sealed class DesignStageTests : IDisposable
{
    private readonly RecordingMockupCapture _capture = new();
    private readonly EngineHarness _h;

    public DesignStageTests() => _h = new EngineHarness(mockupCapture: _capture);

    public void Dispose() => _h.Dispose();

    private async Task<Guid> RunToDesignGateAsync()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync("FEAT-002");
        await _h.Engine.ApproveAsync(id, "lead");
        await _h.Engine.ExecuteAsync(id);
        return id;
    }

    [Fact]
    public async Task ItemNotMarkedAsUiWork_SkipsDesign()
    {
        var id = await _h.RunPastPlanApprovalAsync("FEAT-001");

        var run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Equal(0, _h.Agents.CallsTo(AgentCatalog.Designer));
        Assert.Null(run.DesignJson);
        Assert.Contains(run.Steps, s => s.Message!.StartsWith("No design stage: The item is not marked as UI work", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UiItem_IsDesignedFromTheTokens_AndWaitsForApproval()
    {
        var id = await RunToDesignGateAsync();

        var run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.AwaitingDesignApproval, run.Stage);
        Assert.Equal(["intake", "planner", "designer"], _h.Agents.Calls.Select(c => c.AgentName));
        Assert.Contains(run.Steps, s => s.Message == "Design first: The backlog item is marked as UI work (ui: true).");

        var design = FactoryJson.Deserialize<DesignArtifact>(run.DesignJson!);
        var tokens = DesignTokenParser.Parse(File.ReadAllText(Path.Combine(RepoPaths.Root, "templates", "design", "tokens.json"))).Tokens!;
        Assert.Equal(1, design.Revision);
        Assert.Equal("design/rev-1", design.Directory);
        Assert.Equal(tokens.Sha256, design.TokensSha256);
        Assert.Equal(id.ToString("D"), design.RunId);

        var rev = Path.Combine(_h.Paths.RunDirectory(id), "design", "rev-1");
        Assert.Equal(DesignTokenCss.Build(tokens), File.ReadAllText(Path.Combine(rev, "tokens.css")));
        Assert.Contains("Color and style sheet", File.ReadAllText(Path.Combine(rev, "index.html")), StringComparison.Ordinal);
        Assert.Contains("Contrast (WCAG 2.1 AA)", File.ReadAllText(Path.Combine(rev, "styles.html")), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_h.Paths.RunDirectory(id), "02_design.json")));

        var check = FactoryJson.Deserialize<DesignCheck>(run.DesignCheckJson!);
        Assert.Equal(DesignTokenStore.DefaultLabel, check.TokensSource);
        Assert.Empty(check.Violations);
        Assert.Equal(0, check.ContrastFailures);
        Assert.Equal(MockupCaptureStatus.Captured, check.Capture);
        Assert.Equal(2, check.Screenshots.Count);
        Assert.True(File.Exists(Path.Combine(_h.Paths.RunDirectory(id), DesignCheck.FileName)));

        var request = Assert.Single(_capture.Requests);
        Assert.Equal(rev, request.RevisionDirectory);
        Assert.Equal([new MockupScreen("sales-orders", "screens/sales-orders.html")], request.Screens);

        // The designer was told which tokens exist, their values and where to write.
        var prompt = _h.Agents.Calls.Single(c => c.AgentName == AgentCatalog.Designer).Prompt;
        Assert.Contains("- color.brand.primary -> --color-brand-primary = #0b5cad", prompt, StringComparison.Ordinal);
        Assert.Contains($"Mockup folder (absolute; write every file here): {rev}", prompt, StringComparison.Ordinal);
        Assert.Contains("color.text.primary on color.surface.base: 16.56:1, needs 4.5:1 for body text -> pass", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApprovedDesign_GoesToDevelopment_AndTheDeveloperQaAndUiReviewerSeeIt()
    {
        var id = await RunToDesignGateAsync();

        await _h.Engine.ApproveAsync(id, "designer-lead", "Looks right");
        await _h.Engine.ExecuteAsync(id);

        var run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Contains(run.Steps, s => s.Outcome == StepOutcome.Approved && s.Message == "Awaiting Design Approval approved: Looks right");
        var rev = Path.Combine(_h.Paths.RunDirectory(id), "design", "rev-1");
        foreach (var agent in new[] { AgentCatalog.Developer, AgentCatalog.Qa, AgentCatalog.UiUxReviewer })
        {
            var prompt = _h.Agents.Calls.First(c => c.AgentName == agent).Prompt;
            Assert.Contains($"Approved 02_design.json (mockups in {rev}):", prompt, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("Approved 02_design.json", _h.Agents.Calls.First(c => c.AgentName == AgentCatalog.SecurityReviewer).Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectedDesign_MakesANewRevision_WithTheFeedback()
    {
        var id = await RunToDesignGateAsync();

        await _h.Engine.RejectAsync(id, "lead", "Put the totals above the table.");
        await _h.Engine.ExecuteAsync(id);

        var run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.AwaitingDesignApproval, run.Stage);
        Assert.Equal(1, run.DesignRevisions);
        Assert.Equal(2, FactoryJson.Deserialize<DesignArtifact>(run.DesignJson!).Revision);
        Assert.True(File.Exists(Path.Combine(_h.Paths.RunDirectory(id), "design", "rev-2", "screens", "sales-orders.html")));
        Assert.True(File.Exists(Path.Combine(_h.Paths.RunDirectory(id), "design", "rev-1", "screens", "sales-orders.html")));
        var prompt = _h.Agents.Calls.Where(c => c.AgentName == AgentCatalog.Designer).Last().Prompt;
        Assert.Contains("A reviewer rejected the previous mockups", prompt, StringComparison.Ordinal);
        Assert.Contains("Put the totals above the table.", prompt, StringComparison.Ordinal);
        Assert.Contains("The previous 02_design.json (a reviewer rejected it):", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MockupWithALiteralColor_IsSentBackOnce_ThenFixed()
    {
        var calls = 0;
        _h.Agents.Override = async (inv, ct) =>
        {
            if (inv.OutputKind != ArtifactKind.Design || ++calls > 1)
            {
                return null;
            }

            var (revision, directory, sha) = SimulatedDesignPrompt.Values(inv.Prompt);
            var dir = Path.Combine(inv.Paths!.RunDirectory(inv.RunId), directory);
            await SampleMockup.WriteAsync(dir, ct);
            await File.AppendAllTextAsync(Path.Combine(dir, "mockup.css"), "\n.brand { color: #e4002b; }\n", ct);
            return FakeAgentRunner.Success(FactoryJson.Serialize(SampleMockup.Design(inv.RunId, inv.ItemId, revision, sha)));
        };

        var id = await RunToDesignGateAsync();

        var run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.AwaitingDesignApproval, run.Stage);
        Assert.Equal(2, _h.Agents.CallsTo(AgentCatalog.Designer));
        Assert.Contains(run.Steps, s => s.Outcome == StepOutcome.Failed && s.Message!.Contains("Design attempt 1 of 2: 1 mockup problem(s)", StringComparison.Ordinal));
        var retry = _h.Agents.Calls.Where(c => c.AgentName == AgentCatalog.Designer).Last().Prompt;
        Assert.Contains("Your previous attempt broke the mockup rules", retry, StringComparison.Ordinal);
        Assert.Contains("#e4002b is a literal color", retry, StringComparison.Ordinal);
        Assert.Null(run.PendingFeedback);
    }

    [Fact]
    public async Task MockupThatKeepsBreakingTheRules_FailsTheRunAtDesigning()
    {
        _h.Agents.Override = async (inv, ct) =>
        {
            if (inv.OutputKind != ArtifactKind.Design)
            {
                return null;
            }

            var (revision, directory, sha) = SimulatedDesignPrompt.Values(inv.Prompt);
            var dir = Path.Combine(inv.Paths!.RunDirectory(inv.RunId), directory, "screens");
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "sales-orders.html"),
                "<html><head><link rel=\"stylesheet\" href=\"https://cdn.example.com/bootstrap.css\"></head><body style=\"font-family: Arial\"></body></html>", ct);
            return FakeAgentRunner.Success(FactoryJson.Serialize(SampleMockup.Design(inv.RunId, inv.ItemId, revision, sha)));
        };

        var id = await RunToDesignGateAsync();

        var run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.Failed, run.Stage);
        Assert.Equal(WorkflowStage.Designing, run.FailedAtStage);
        Assert.StartsWith("The mockups still break the design rules after 2 attempts", run.LastError, StringComparison.Ordinal);
        Assert.Equal(2, _h.Agents.CallsTo(AgentCatalog.Designer));
        Assert.Empty(_capture.Requests);

        // A person can resume at Designing for a fresh pair of attempts.
        _h.Agents.Override = null;
        await _h.Engine.ResumeFromStepAsync(id, WorkflowStage.Designing, "lead");
        await _h.Engine.ExecuteAsync(id);
        Assert.Equal(WorkflowStage.AwaitingDesignApproval, (await _h.GetRunAsync(id)).Stage);
    }

    [Fact]
    public async Task ProjectTokens_AreUsed_AndInvalidOnesStopTheStage()
    {
        // A project file (here: the harness root is both factory and repository) wins over the factory default.
        Directory.CreateDirectory(Path.Combine(_h.Root, "design"));
        var custom = File.ReadAllText(Path.Combine(RepoPaths.Root, "templates", "design", "tokens.json")).Replace("#0b5cad", "#00666b", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(_h.Root, "design", "tokens.json"), custom);

        var id = await RunToDesignGateAsync();
        var run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.AwaitingDesignApproval, run.Stage);
        Assert.Equal("design/tokens.json", FactoryJson.Deserialize<DesignCheck>(run.DesignCheckJson!).TokensSource);
        Assert.Contains("--color-brand-primary: #00666b;", File.ReadAllText(Path.Combine(_h.Paths.RunDirectory(id), "design", "rev-1", "tokens.css")), StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(_h.Root, "design", "tokens.json"), """{ "color": { "$type": "color", "a": { "$value": "blue" } } }""");
        await _h.Engine.RejectAsync(id, "lead", "Try again");
        await _h.Engine.ExecuteAsync(id);
        run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.Failed, run.Stage);
        Assert.Equal(WorkflowStage.Designing, run.FailedAtStage);
        Assert.StartsWith("The design tokens in design/tokens.json cannot be used:", run.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ScreenshotFailure_IsRecorded_AndTheGateStillOpens()
    {
        _capture.Next = MockupCaptureResult.Failed("node was not found");

        var id = await RunToDesignGateAsync();

        var run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.AwaitingDesignApproval, run.Stage);
        var check = FactoryJson.Deserialize<DesignCheck>(run.DesignCheckJson!);
        Assert.Equal(MockupCaptureStatus.Failed, check.Capture);
        Assert.Equal("node was not found", check.CaptureMessage);
        Assert.Contains(run.Steps, s => s.Outcome == StepOutcome.Failed && s.Message!.Contains("Screenshots: Failed (node was not found)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DesignTurnedOff_SkipsTheStageEvenForUiItems()
    {
        using var h = new EngineHarness(options: new FactoryOptions { Design = { Enabled = false } });

        var id = await h.RunPastPlanApprovalAsync("FEAT-002");

        Assert.Equal(WorkflowStage.AwaitingPrApproval, (await h.GetRunAsync(id)).Stage);
        Assert.Equal(0, h.Agents.CallsTo(AgentCatalog.Designer));
    }

    [Fact]
    public async Task AutoDetect_DesignsAnUnmarkedItemWhosePlanChangesBlazor()
    {
        using var h = new EngineHarness(options: new FactoryOptions { Design = { AutoDetectUiWork = true } });

        var id = await h.StartAndRunToPlanApprovalAsync("FEAT-001");
        await h.Engine.ApproveAsync(id, "lead");
        await h.Engine.ExecuteAsync(id);

        var run = await h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.AwaitingDesignApproval, run.Stage);
        Assert.Contains(run.Steps, s => s.Message == "Design first: The approved plan changes the Blazor layer (Factory:Design:AutoDetectUiWork).");
    }

    [Fact]
    public async Task RunInterruptedWhileDesigning_IsPausedAtItsCheckpoint_ThenResumes()
    {
        var id = await _h.StartAndRunToPlanApprovalAsync("FEAT-002");
        await _h.Engine.ApproveAsync(id, "lead");
        _h.Queue.Enqueued.Clear();

        Assert.Equal(1, await _h.Engine.RecoverInterruptedRunsAsync());
        Assert.Empty(_h.Queue.Enqueued);
        var paused = await _h.GetRunAsync(id);
        Assert.True(paused.IsPaused);
        Assert.Equal(WorkflowStage.Designing, paused.Stage);

        await _h.Engine.ResumeAsync(id, "lead");
        Assert.Contains(id, _h.Queue.Enqueued);
    }

    private sealed class RecordingMockupCapture : IMockupCapture
    {
        public List<MockupCaptureRequest> Requests { get; } = [];

        public MockupCaptureResult? Next { get; set; }

        public Task<MockupCaptureResult> CaptureAsync(MockupCaptureRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(Next ?? new MockupCaptureResult(MockupCaptureStatus.Captured, "2 screenshot(s), 0 WCAG 2.1 AA violation(s).",
                [
                    new MockupScreenshot { ScreenId = "sales-orders", Device = DeviceKind.Desktop, Width = 1440, Height = 900, Path = $"{request.RevisionRelative}/audit/screenshots/desktop/screens-sales-orders-html.png" },
                    new MockupScreenshot { ScreenId = "sales-orders", Device = DeviceKind.Mobile, Width = 390, Height = 844, Path = $"{request.RevisionRelative}/audit/screenshots/mobile/screens-sales-orders-html.png" },
                ], []));
        }
    }
}
