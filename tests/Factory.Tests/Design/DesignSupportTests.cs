using Factory.Contracts.Artifacts;
using Factory.Contracts.Intake;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Design;
using Factory.Orchestrator.Projects;
using Factory.Tests.Infrastructure;
using Microsoft.Extensions.Options;

namespace Factory.Tests.Design;

public sealed class DesignDecisionTests
{
    private static BacklogItem Item(params (string Key, string Value)[] metadata) => new()
    {
        Id = "X-1", Title = "t", Type = "feature", Priority = "medium", Status = "pending", Description = "", Source = "markdown", SourceReference = "backlog/X-1.md",
        Metadata = metadata.ToDictionary(m => m.Key, m => m.Value),
    };

    [Theory]
    [InlineData("ui", "true", true)]
    [InlineData("ui", "Yes", true)]
    [InlineData("design", "required", true)]
    [InlineData("ui", "false", false)]
    [InlineData("ui", "skip", false)]
    public void Frontmatter_DecidesForTheItem(string key, string value, bool expected) =>
        Assert.Equal(expected, DesignDecision.For(Item((key, value)), null, new DesignOptions { AutoDetectUiWork = true }).Required);

    [Fact]
    public void UnmarkedItems_AreNotDesigned_UnlessAutoDetectFindsBlazor()
    {
        var plan = SampleArtifacts.Plan(Guid.NewGuid(), "X-1");

        Assert.False(DesignDecision.For(Item(), plan, new DesignOptions()).Required);
        Assert.True(DesignDecision.For(Item(), plan, new DesignOptions { AutoDetectUiWork = true }).Required);
        Assert.False(DesignDecision.For(Item(("ui", "false")), plan, new DesignOptions { AutoDetectUiWork = true }).Required);
        Assert.False(DesignDecision.For(Item(("ui", "true")), plan, new DesignOptions { Enabled = false }).Required);
    }
}

public sealed class MockupCaptureTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    private MockupCaptureRequest Request(string? script = null) => new(Guid.NewGuid(), _dir.Path, "design/rev-1",
        [new MockupScreen("orders", "screens/orders.html")], script ?? _dir.Write("audit.mjs", "// fake"));

    private const string Report = """
        {
          "results": [
            { "route": "/screens/orders.html", "device": "Desktop", "viewport": { "width": 1440, "height": 900 }, "screenshot": "screenshots/desktop/screens-orders-html.png",
              "horizontalOverflow": { "detected": false }, "accessibility": { "violations": [] } },
            { "route": "/screens/orders.html", "device": "Mobile", "viewport": { "width": 390, "height": 844 }, "screenshot": "screenshots/mobile/screens-orders-html.png",
              "horizontalOverflow": { "detected": true },
              "accessibility": { "violations": [ { "id": "color-contrast", "impact": "serious", "wcag": ["1.4.3"], "help": "Elements must meet minimum color contrast", "helpUrl": "https://dequeuniversity.com/rules/axe/4.10/color-contrast", "nodeCount": 2 } ] } },
            { "route": "/elsewhere.html", "device": "Desktop", "viewport": { "width": 1, "height": 1 }, "screenshot": "x.png", "horizontalOverflow": { "detected": false }, "accessibility": { "violations": [] } }
          ]
        }
        """;

    [Fact]
    public void Report_MapsBackToScreens()
    {
        var result = PlaywrightMockupCapture.Parse(Report, Request());

        Assert.Equal(MockupCaptureStatus.Captured, result.Status);
        Assert.Equal(2, result.Screenshots.Count);
        Assert.Equal("design/rev-1/audit/screenshots/mobile/screens-orders-html.png", result.Screenshots[1].Path);
        Assert.True(result.Screenshots[1].HorizontalOverflow);
        var finding = Assert.Single(result.Accessibility);
        Assert.Equal(AccessibilityImpact.Serious, finding.Impact);
        Assert.Equal(DeviceKind.Mobile, finding.Device);
    }

    [Fact]
    public async Task RunsTheAuditToolWithServe_AndReadsItsReport()
    {
        var processes = new ScriptedProcesses(spec =>
        {
            var output = spec.Arguments[spec.Arguments.ToList().IndexOf("--output-dir") + 1];
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "ui-audit-report.json"), Report);
            return new ProcessResult(0, "Audited", "", TimeSpan.FromSeconds(1), false);
        });
        var capture = new PlaywrightMockupCapture(processes, Options.Create(new FactoryOptions()));
        var request = Request();

        var result = await capture.CaptureAsync(request, CancellationToken.None);

        Assert.Equal(MockupCaptureStatus.Captured, result.Status);
        var spec = Assert.Single(processes.Specs);
        Assert.Equal("node", spec.FileName);
        Assert.Equal([request.AuditToolScript, "--serve", _dir.Path, "--routes", "/screens/orders.html", "--devices", "Desktop,Mobile",
            "--output-dir", Path.Combine(_dir.Path, "audit"), "--wait-until", "load"], spec.Arguments);
    }

    [Fact]
    public async Task FailuresAreReported_NotThrown()
    {
        var failing = new PlaywrightMockupCapture(new ScriptedProcesses(_ => new ProcessResult(2, "", "Executable doesn't exist at /opt/pw-browsers/chromium", TimeSpan.Zero, false)),
            Options.Create(new FactoryOptions()));
        var off = new PlaywrightMockupCapture(new ScriptedProcesses(_ => throw new InvalidOperationException()),
            Options.Create(new FactoryOptions { Design = { CaptureScreenshots = false } }));

        var failed = await failing.CaptureAsync(Request(), CancellationToken.None);
        var missing = await failing.CaptureAsync(Request(script: _dir.Combine("nope.mjs")), CancellationToken.None);
        var skipped = await off.CaptureAsync(Request(), CancellationToken.None);

        Assert.Equal(MockupCaptureStatus.Failed, failed.Status);
        Assert.Contains("Executable doesn't exist", failed.Message, StringComparison.Ordinal);
        Assert.Equal(MockupCaptureStatus.Failed, missing.Status);
        Assert.Equal(MockupCaptureStatus.Skipped, skipped.Status);
    }

    private sealed class ScriptedProcesses(Func<ProcessSpec, ProcessResult> run) : IProcessRunner
    {
        public List<ProcessSpec> Specs { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
        {
            Specs.Add(spec);
            return Task.FromResult(run(spec));
        }
    }
}

public sealed class DesignTokenStoreTests : IDisposable
{
    private readonly TempDirectory _project = new();

    public void Dispose() => _project.Dispose();

    private static string Default => Path.Combine(RepoPaths.Root, "templates", "design", "tokens.json");

    [Fact]
    public async Task Seed_CopiesTheDefaultOnce_AndGeneratesCssAndStyleSheet()
    {
        var first = await DesignTokenStore.SeedAsync(_project.Path, Default, CancellationToken.None);

        Assert.Equal(["design/tokens.json", "design/tokens.css", "design/styles.html"], first.Select(c => c.Path));
        Assert.Equal(File.ReadAllText(Default), File.ReadAllText(_project.Combine("design", "tokens.json")));
        Assert.Contains("--color-brand-primary: #0b5cad;", File.ReadAllText(_project.Combine("design", "tokens.css")), StringComparison.Ordinal);

        File.WriteAllText(_project.Combine("design", "tokens.json"), File.ReadAllText(Default).Replace("#0b5cad", "#00666b", StringComparison.Ordinal));
        var again = await DesignTokenStore.SeedAsync(_project.Path, Default, CancellationToken.None);

        Assert.Empty(again);
        Assert.Contains("#00666b", File.ReadAllText(_project.Combine("design", "tokens.json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Build_RegeneratesAfterAColorChange_AndInspectSeesWhetherCssIsCurrent()
    {
        await DesignTokenStore.SeedAsync(_project.Path, Default, CancellationToken.None);
        Assert.True((await DesignTokenStore.InspectAsync(_project.Path, RepoPaths.Root, CancellationToken.None)).CssUpToDate);

        File.WriteAllText(_project.Combine("design", "tokens.json"), File.ReadAllText(Default).Replace("#0b5cad", "#00666b", StringComparison.Ordinal));
        var stale = await DesignTokenStore.InspectAsync(_project.Path, RepoPaths.Root, CancellationToken.None);
        var changes = await DesignTokenStore.BuildAsync(_project.Path, CancellationToken.None);
        var fresh = await DesignTokenStore.InspectAsync(_project.Path, RepoPaths.Root, CancellationToken.None);

        Assert.False(stale.CssUpToDate);
        Assert.All(changes, c => Assert.Equal(AssetAction.Updated, c.Action));
        Assert.True(fresh.CssUpToDate);
        Assert.True(fresh.HasProjectFile);
        Assert.Contains("--color-brand-primary: #00666b;", File.ReadAllText(_project.Combine("design", "tokens.css")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Build_RefusesAnInvalidFile_AndWritesNothing()
    {
        _project.Write("design/tokens.json", """{ "color": { "$type": "color", "a": { "$value": "nope" } } }""");

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => DesignTokenStore.BuildAsync(_project.Path, CancellationToken.None));

        Assert.Contains("a color is a hex value", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(_project.Combine("design", "tokens.css")));
    }

    [Fact]
    public async Task Inspect_FallsBackToTheDefault_AndListsOtherTokenFiles()
    {
        _project.Write("ui/brand.tokens.json", "{}");
        _project.Write("node_modules/x/tokens.json", "{}");

        var status = await DesignTokenStore.InspectAsync(_project.Path, RepoPaths.Root, CancellationToken.None);

        Assert.False(status.HasProjectFile);
        Assert.Equal(DesignTokenStore.DefaultLabel, status.Source.Label);
        Assert.NotNull(status.Source.Tokens);
        Assert.Equal(["ui/brand.tokens.json"], status.OtherCandidates);
    }
}
