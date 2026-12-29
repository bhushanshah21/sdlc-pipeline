using Factory.Orchestrator.Projects;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Projects;

/// <summary>Install, manifest, hash-based change detection and selective upgrade of the factory's files in a project.</summary>
public sealed class ProjectAssetServiceTests : IDisposable
{
    private readonly TempDirectory _factory = TestProjects.CreateFactoryRoot();
    private readonly TempDirectory _project = TestProjects.CreateProjectRepository(withBacklog: false);
    private readonly ProjectAssetService _service;

    public ProjectAssetServiceTests() =>
        _service = new ProjectAssetService(new FactoryAssetCatalog(_factory.Combine("templates", "project"), _factory.Combine(".sdlc", "schemas")));

    public void Dispose()
    {
        _factory.Dispose();
        _project.Dispose();
    }

    private string MasterAgent(string name) => _factory.Combine("templates", "project", ".claude", "agents", name + ".md");

    private string ProjectFile(string relative) => _project.Combine(relative.Split('/'));

    [Fact]
    public async Task Install_CopiesAgentsRulesClaudeMdAndSchemas_AndWritesAManifestWithVersionsAndHashes()
    {
        var result = await _service.InstallAsync(_project.Path, "sample-sales", overwriteConflicts: false, default);

        foreach (var agent in new[] { "intake", "planner", "developer", "qa", "reviewer-codebase", "reviewer-security", "reviewer-uiux", "curator" })
        {
            Assert.True(File.Exists(ProjectFile($".claude/agents/{agent}.md")), agent);
        }

        Assert.True(File.Exists(ProjectFile("CLAUDE.md")));
        Assert.True(File.Exists(ProjectFile(".claude/rules/data-access.md")));
        Assert.True(File.Exists(ProjectFile(".claude/rules/sqlserver.md"))); // default database when none is chosen
        Assert.False(File.Exists(ProjectFile(".claude/rules/postgres.md")));
        Assert.True(File.Exists(ProjectFile(".sdlc/schemas/02_plan.schema.json")));
        Assert.True(File.Exists(ProjectFile("backlog/README.md")));
        Assert.True(File.Exists(ProjectFile("PROJECT.md")));
        Assert.Contains(".sdlc/runs/", await File.ReadAllTextAsync(ProjectFile(".gitignore")), StringComparison.Ordinal);

        var manifest = await ProjectManifest.ReadAsync(_project.Path, default);
        Assert.NotNull(manifest);
        Assert.Equal(FactoryVersion.Current, manifest.FactoryVersion);
        Assert.Equal("sample-sales", manifest.ProjectKey);
        var developer = manifest.Find(".claude/agents/developer.md");
        Assert.NotNull(developer);
        Assert.Equal(AssetKind.Agent, developer.Kind);
        Assert.Equal("developer", developer.Name);
        Assert.Equal(TestProjects.AgentVersion("developer"), developer.Version);
        Assert.Equal(AssetFile.Hash(await File.ReadAllTextAsync(MasterAgent("developer"))), developer.Sha256);
        Assert.DoesNotContain(manifest.Files, f => f.Path == "PROJECT.md"); // project-owned, never tracked
        Assert.True(result.Written > 20);
    }

    [Fact]
    public async Task Install_IsIdempotent_AndKeepsTheGitignoreClean()
    {
        await _service.InstallAsync(_project.Path, "p", false, default);
        var gitignore = await File.ReadAllTextAsync(ProjectFile(".gitignore"));

        var again = await _service.InstallAsync(_project.Path, "p", false, default);

        Assert.Equal(0, again.Written);
        Assert.Equal(gitignore, await File.ReadAllTextAsync(ProjectFile(".gitignore")));
        Assert.All((await _service.InspectAsync(_project.Path, default)).Assets, a => Assert.Equal(AssetStatus.UpToDate, a.Status));
    }

    [Fact]
    public async Task Install_KeepsTheProjectsOwnFiles_UnlessToldToReplaceThem_AndAdoptsIdenticalOnes()
    {
        _project.Write("CLAUDE.md", "# Our own rules\n");
        _project.Write(".claude/agents/qa.md", (await File.ReadAllTextAsync(MasterAgent("qa"))).Replace("\n", "\r\n", StringComparison.Ordinal));
        _project.Write(".gitignore", "bin/\r\nobj/\r\n");

        var result = await _service.InstallAsync(_project.Path, "p", overwriteConflicts: false, default);

        Assert.Equal("# Our own rules\n", await File.ReadAllTextAsync(ProjectFile("CLAUDE.md")));
        Assert.Contains(result.Changes, c => c.Path == "CLAUDE.md" && c.Action == AssetAction.Skipped);
        Assert.Contains(result.Changes, c => c.Path == ".claude/agents/qa.md" && c.Action == AssetAction.Adopted);
        Assert.Equal("bin/\r\nobj/\r\n\r\n# Enterprise Software Factory: run artifacts and local settings\r\n.sdlc/runs/\r\n.claude/settings.local.json\r\n",
            await File.ReadAllTextAsync(ProjectFile(".gitignore")));
        var report = await _service.InspectAsync(_project.Path, default);
        Assert.Equal(AssetStatus.Conflict, report.Assets.Single(a => a.Path == "CLAUDE.md").Status);

        var replaced = await _service.InstallAsync(_project.Path, "p", overwriteConflicts: true, default);
        Assert.Contains(replaced.Changes, c => c.Path == "CLAUDE.md" && c.Action == AssetAction.Updated);
        Assert.StartsWith("<!-- factory-template", await File.ReadAllTextAsync(ProjectFile("CLAUDE.md")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Inspect_FlagsLocalEditsFactoryUpdatesBothDeletionsAndNewFiles_ByHash()
    {
        await _service.InstallAsync(_project.Path, "p", false, default);

        // The project edits its copies (allowed), the factory ships new versions, one file is deleted, one is new.
        await File.AppendAllTextAsync(ProjectFile(".claude/agents/developer.md"), "\nAlways run the linter.\n");
        await File.AppendAllTextAsync(ProjectFile(".claude/agents/qa.md"), "\nLocal note.\n");
        Bump(MasterAgent("planner"), "9.1.0");
        Bump(MasterAgent("qa"), "9.1.0");
        File.Delete(ProjectFile(".claude/rules/blazor.md"));
        _factory.Write("templates/project/.claude/agents/release-notes.md", "---\nname: release-notes\nversion: 1.0.0\n---\nNew agent.\n");
        // A Windows checkout (CRLF) of an untouched file is not a change.
        var intake = ProjectFile(".claude/agents/intake.md");
        await File.WriteAllTextAsync(intake, (await File.ReadAllTextAsync(intake)).Replace("\n", "\r\n", StringComparison.Ordinal));

        var report = await _service.InspectAsync(_project.Path, default);
        AssetStatus Status(string path) => report.Assets.Single(a => a.Path == path).Status;

        Assert.Equal(AssetStatus.ChangedLocally, Status(".claude/agents/developer.md"));
        Assert.Equal(AssetStatus.UpdateAvailable, Status(".claude/agents/planner.md"));
        Assert.Equal(AssetStatus.ChangedLocallyAndUpdateAvailable, Status(".claude/agents/qa.md"));
        Assert.Equal(AssetStatus.Missing, Status(".claude/rules/blazor.md"));
        Assert.Equal(AssetStatus.NotInstalled, Status(".claude/agents/release-notes.md"));
        Assert.Equal(AssetStatus.UpToDate, Status(".claude/agents/intake.md"));
        var planner = report.Assets.Single(a => a.Path == ".claude/agents/planner.md");
        Assert.Equal(TestProjects.AgentVersion("planner"), planner.InstalledVersion);
        Assert.Equal("9.1.0", planner.FactoryVersion);
        Assert.Equal(4, report.UpgradesAvailable);
        Assert.Equal(2, report.LocalChanges);
    }

    [Fact]
    public async Task Upgrade_UpdatesOnlyTheChosenFiles_AndSkipsLocalEditsUnlessTold()
    {
        await _service.InstallAsync(_project.Path, "p", false, default);
        await File.AppendAllTextAsync(ProjectFile(".claude/agents/qa.md"), "\nLocal note.\n");
        Bump(MasterAgent("planner"), "9.1.0");
        Bump(MasterAgent("reviewer-uiux"), "9.0.1");
        Bump(MasterAgent("qa"), "9.2.0");
        var uiuxBefore = await File.ReadAllTextAsync(ProjectFile(".claude/agents/reviewer-uiux.md"));

        var result = await _service.UpgradeAsync(_project.Path, [".claude/agents/planner.md", ".claude/agents/qa.md"], overwriteLocalChanges: false, default);

        Assert.Contains(result.Changes, c => c.Path == ".claude/agents/planner.md" && c.Action == AssetAction.Updated
            && c.Reason == $"{TestProjects.AgentVersion("planner")} → 9.1.0");
        Assert.Contains(result.Changes, c => c.Path == ".claude/agents/qa.md" && c.Action == AssetAction.Skipped);
        Assert.Contains("Local note.", await File.ReadAllTextAsync(ProjectFile(".claude/agents/qa.md")), StringComparison.Ordinal);
        Assert.Equal(uiuxBefore, await File.ReadAllTextAsync(ProjectFile(".claude/agents/reviewer-uiux.md"))); // not chosen
        var manifest = (await ProjectManifest.ReadAsync(_project.Path, default))!;
        Assert.Equal("9.1.0", manifest.Find(".claude/agents/planner.md")!.Version);
        Assert.Equal(TestProjects.AgentVersion("reviewer-uiux"), manifest.Find(".claude/agents/reviewer-uiux.md")!.Version);

        var forced = await _service.UpgradeAsync(_project.Path, [".claude/agents/qa.md"], overwriteLocalChanges: true, default);

        Assert.Contains(forced.Changes, c => c.Path == ".claude/agents/qa.md" && c.Action == AssetAction.Updated);
        Assert.DoesNotContain("Local note.", await File.ReadAllTextAsync(ProjectFile(".claude/agents/qa.md")), StringComparison.Ordinal);
        var report = await _service.InspectAsync(_project.Path, default);
        Assert.Equal(AssetStatus.UpToDate, report.Assets.Single(a => a.Path == ".claude/agents/qa.md").Status);
        Assert.Equal(AssetStatus.UpdateAvailable, report.Assets.Single(a => a.Path == ".claude/agents/reviewer-uiux.md").Status);
    }

    [Fact]
    public async Task Upgrade_OfAnUnchangedFileTheFactoryDropped_RemovesIt()
    {
        await _service.InstallAsync(_project.Path, "p", false, default);
        File.Delete(_factory.Combine("templates", "project", ".claude", "rules", "bi-reporting.md"));
        var report = await _service.InspectAsync(_project.Path, default);
        Assert.Equal(AssetStatus.RemovedFromFactory, report.Assets.Single(a => a.Path == ".claude/rules/bi-reporting.md").Status);
        Assert.Equal(1, report.Retired);

        var result = await _service.UpgradeAsync(_project.Path, [".claude/rules/bi-reporting.md"], false, default);

        Assert.Equal(AssetAction.Removed, Assert.Single(result.Changes).Action);
        Assert.Equal(1, result.Removed);
        Assert.False(File.Exists(ProjectFile(".claude/rules/bi-reporting.md")));
        Assert.Null((await ProjectManifest.ReadAsync(_project.Path, default))!.Find(".claude/rules/bi-reporting.md"));
    }

    [Fact]
    public async Task Upgrade_OfAnEditedFileTheFactoryDropped_KeepsItAndOnlyStopsTrackingIt()
    {
        await _service.InstallAsync(_project.Path, "p", false, default);
        await File.AppendAllTextAsync(ProjectFile(".claude/rules/bi-reporting.md"), "\n- Our own report rule.\n");
        File.Delete(_factory.Combine("templates", "project", ".claude", "rules", "bi-reporting.md"));

        var result = await _service.UpgradeAsync(_project.Path, [".claude/rules/bi-reporting.md"], overwriteLocalChanges: true, default);

        Assert.Equal(AssetAction.Untracked, Assert.Single(result.Changes).Action);
        Assert.Contains("Our own report rule", await File.ReadAllTextAsync(ProjectFile(".claude/rules/bi-reporting.md")), StringComparison.Ordinal);
        Assert.Null((await ProjectManifest.ReadAsync(_project.Path, default))!.Find(".claude/rules/bi-reporting.md"));
    }

    [Fact]
    public async Task Upgrade_BeforeInstall_IsRefused() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpgradeAsync(_project.Path, ["CLAUDE.md"], false, default));

    [Fact]
    public async Task AManifestPathThatEscapesTheProject_IsRefused()
    {
        Assert.Throws<InvalidDataException>(() => ProjectAssetService.Resolve(_project.Path, "../outside.md"));
        _project.Write(".factory/manifest.json", "not json");
        await Assert.ThrowsAsync<InvalidDataException>(() => _service.InspectAsync(_project.Path, default));
    }

    [Fact]
    public async Task SnapshotAgents_RecordsVersionHashAndLocalChanges_ForARun()
    {
        await _service.InstallAsync(_project.Path, "p", false, default);
        await File.AppendAllTextAsync(ProjectFile(".claude/agents/developer.md"), "\nProject tweak.\n");
        _project.Write(".claude/agents/our-own.md", "---\nname: our-own\n---\nNot from the factory.\n");

        var agents = await ProjectAssetService.SnapshotAgentsAsync(_project.Path, _project.Combine(".claude", "agents"), default);

        Assert.Equal(10, agents.Count);
        var developer = agents.Single(a => a.Name == "developer");
        Assert.True(developer.ChangedLocally);
        Assert.Equal(TestProjects.AgentVersion("developer"), developer.InstalledVersion);
        Assert.Equal(AssetFile.Hash(await File.ReadAllTextAsync(ProjectFile(".claude/agents/developer.md"))), developer.Sha256);
        var intake = agents.Single(a => a.Name == "intake");
        Assert.False(intake.ChangedLocally);
        Assert.True(intake.Tracked);
        var own = agents.Single(a => a.Name == "our-own");
        Assert.False(own.Tracked);
        Assert.Null(own.Version);
    }

    private static void Bump(string file, string version)
    {
        var text = File.ReadAllText(file);
        File.WriteAllText(file, System.Text.RegularExpressions.Regex.Replace(text, @"(?m)^version: .*$", $"version: {version}") + "\nChanged in the factory.\n");
    }
}
