using Factory.Contracts.Artifacts;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Design;
using Factory.Orchestrator.Projects;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Design;

/// <summary>Design tokens in a registered project repository, separate from the factory.</summary>
public sealed class ProjectDesignTests : IDisposable
{
    private readonly ProjectHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Install_SeedsTheDefaultTokensOnce_AndNeverTracksOrOverwritesThem()
    {
        var project = await _h.RegisterAndInstallAsync();
        var tokens = Path.Combine(_h.ProjectRoot, "design", "tokens.json");

        Assert.True(File.Exists(tokens));
        Assert.True(File.Exists(Path.Combine(_h.ProjectRoot, "design", "tokens.css")));
        Assert.True(File.Exists(Path.Combine(_h.ProjectRoot, "design", "styles.html")));
        Assert.True(File.Exists(Path.Combine(_h.ProjectRoot, "design", "README.md")));
        var manifest = await ProjectManifest.ReadAsync(_h.ProjectRoot, default);
        Assert.DoesNotContain(manifest!.Files, f => f.Path.StartsWith("design/tokens", StringComparison.Ordinal));
        Assert.Contains(manifest.Files, f => f.Path == "design/README.md");

        await File.WriteAllTextAsync(tokens, (await File.ReadAllTextAsync(tokens)).Replace("#0b5cad", "#00666b", StringComparison.Ordinal));
        await _h.Registry.InstallAsync(project.Id, overwriteConflicts: true);

        Assert.Contains("#00666b", await File.ReadAllTextAsync(tokens), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UiItemInAProject_IsDesignedWithTheProjectsTokens_AndMockupsStayInTheProjectsRunFolder()
    {
        var project = await _h.RegisterAndInstallAsync();
        File.Copy(RepoPaths.SampleBacklog("FEAT-002.md"), Path.Combine(_h.ProjectRoot, "backlog", "FEAT-002.md"));
        var tokens = Path.Combine(_h.ProjectRoot, "design", "tokens.json");
        await File.WriteAllTextAsync(tokens, (await File.ReadAllTextAsync(tokens)).Replace("#0b5cad", "#00666b", StringComparison.Ordinal));

        var id = await _h.RunToPrGateAsync(project.Id, "FEAT-002");

        var run = await _h.GetRunAsync(id);
        Assert.Equal(WorkflowStage.AwaitingDesignApproval, run.Stage);
        var check = FactoryJson.Deserialize<DesignCheck>(run.DesignCheckJson!);
        Assert.Equal(DesignTokenStore.TokensRelativePath, check.TokensSource);
        var rev = Path.Combine(_h.ProjectRoot, ".sdlc", "runs", id.ToString("D"), "design", "rev-1");
        Assert.Contains("--color-brand-primary: #00666b;", await File.ReadAllTextAsync(Path.Combine(rev, "tokens.css")), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(rev, "screens", "sales-orders.html")));
        Assert.False(Directory.Exists(Path.Combine(_h.FactoryRoot, ".sdlc", "runs", id.ToString("D"))));
    }
}
