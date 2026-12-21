using Factory.Orchestrator.Projects;
using Factory.Tests.Infrastructure;

namespace Factory.Tests.Projects;

/// <summary>Project registration rules and how a project's paths are resolved.</summary>
public sealed class ProjectRegistryTests : IDisposable
{
    private readonly ProjectHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Register_NormalisesThePath_DerivesTheKey_AndParsesTheGitHubUrl()
    {
        var project = await _h.Registry.RegisterAsync(new ProjectRegistration
        {
            Name = "Sample Sales (EMEA)",
            LocalPath = _h.ProjectRoot + Path.DirectorySeparatorChar,
            GitHubRepository = "https://github.com/acme/sample-sales.git",
        }, "tester");

        Assert.Equal("sample-sales-emea", project.Key);
        Assert.Equal(_h.ProjectRoot, project.LocalPath);
        Assert.Equal("acme/sample-sales", project.GitHubRepository);
        Assert.Equal("main", project.DefaultBranch);
        Assert.Equal("origin", project.GitRemoteName);
        Assert.True(project.OpenPullRequests);
        Assert.Null(project.InstalledFactoryVersion);
    }

    [Fact]
    public async Task Register_RefusesFoldersThatAreNotASeparateGitRepository()
    {
        using var plain = new TempDirectory();
        using var nested = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(_h.FactoryRoot, "projects", "inside", ".git"));

        await Refused("relative/path", "full path");
        await Refused(Path.Combine(Path.GetTempPath(), "factory-tests", "does-not-exist-" + Guid.NewGuid().ToString("N")), "does not exist");
        await Refused(plain.Path, "not the root of a git repository");
        await Refused(Path.Combine(_h.FactoryRoot, "projects", "inside"), "outside the factory");
        await Refused(_h.FactoryRoot, "outside the factory");
        await Refused(Path.GetDirectoryName(_h.FactoryRoot)!, "must not contain the factory");
        await Refused(_h.ProjectRoot, "owner/repo", gitHub: "not a repo url");
        await Refused(_h.ProjectRoot, "lower-case", key: "Bad Key");
    }

    [Fact]
    public async Task Register_RefusesASecondProjectOnTheSameOrANestedFolder_OrTheSameKey()
    {
        await _h.Registry.RegisterAsync(new ProjectRegistration { Name = "One", LocalPath = _h.ProjectRoot }, "t");
        Directory.CreateDirectory(Path.Combine(_h.ProjectRoot, "sub", ".git"));
        using var other = TestProjects.CreateProjectRepository();

        await Refused(_h.ProjectRoot, "overlaps", name: "Two");
        await Refused(Path.Combine(_h.ProjectRoot, "sub"), "overlaps", name: "Three");
        await Refused(other.Path, "already uses the key", name: "One");
    }

    [Fact]
    public async Task Update_ChangesSettings_AndTheNextContextUsesThem()
    {
        var project = await _h.RegisterAndInstallAsync(gitHub: null);
        var before = await _h.Contexts.ForProjectAsync(project.Id, default);
        Assert.Null(before.Project!.GitHubRepository);

        await _h.Registry.UpdateAsync(project.Id, new ProjectRegistration
        {
            Name = project.Name,
            Key = project.Key,
            LocalPath = project.LocalPath,
            GitHubRepository = "git@github.com:acme/sample-sales.git",
            DefaultBranch = "release",
            BuildCommands = "dotnet build Sample.sln\r\ndotnet test Sample.sln --no-build",
        });
        var after = await _h.Contexts.ForProjectAsync(project.Id, default);

        Assert.Equal("acme/sample-sales", after.Project!.GitHubRepository);
        Assert.Equal("release", after.Project.DefaultBranch);
        Assert.Equal(["dotnet build Sample.sln", "dotnet test Sample.sln --no-build"], after.Project.BuildCommandList());
    }

    [Fact]
    public async Task Install_RecordsTheFactoryVersionOnTheProject()
    {
        var project = await _h.RegisterAndInstallAsync();

        Assert.Equal(FactoryVersion.Current, project.InstalledFactoryVersion);
        Assert.NotNull(project.LastInstalledUtc);
        Assert.True(File.Exists(Path.Combine(_h.ProjectRoot, ".factory", "manifest.json")));
    }

    [Fact]
    public async Task ProjectContext_PointsEverythingAtTheProjectRepository_AndToolsAtTheFactory()
    {
        var project = await _h.RegisterAndInstallAsync();

        var ctx = await _h.Contexts.ForProjectAsync(project.Id, default);

        Assert.Equal(_h.ProjectRoot, ctx.Paths.RepositoryRoot);
        Assert.Equal(_h.ProjectRoot, ctx.Paths.WorkspaceDirectory);
        Assert.Equal(Path.Combine(_h.ProjectRoot, "backlog"), ctx.Paths.BacklogDirectory);
        Assert.Equal(Path.Combine(_h.ProjectRoot, ".claude", "agents"), ctx.Paths.AgentsDirectory);
        Assert.Equal(Path.Combine(_h.ProjectRoot, ".sdlc", "runs"), ctx.Paths.RunsDirectory);
        Assert.Equal(Path.Combine(_h.FactoryRoot, "tools", "playwright-audit", "audit.mjs"), ctx.Paths.AuditToolScript);
        Assert.True(ctx.Paths.IsProjectRepository);
        Assert.Equal(Path.Combine(_h.FactoryRoot, "tools", "playwright-audit", "audit.mjs"), ctx.Paths.Display(ctx.Paths.AuditToolScript));
        Assert.Equal(".sdlc/runs", ctx.Paths.Display(ctx.Paths.RunsDirectory));
        Assert.Equal(2, (await ctx.Intake.GetPendingItemsAsync()).Count);
        Assert.Same(ctx, await _h.Contexts.ForProjectAsync(project.Id, default)); // cached
    }

    [Fact]
    public async Task ProjectContext_ForARun_FollowsTheRunsProject_AndLegacyRunsUseTheFactoryRoot()
    {
        var project = await _h.RegisterAndInstallAsync();
        var runId = await _h.Engine.StartRunAsync(project.Id, "FEAT-001", "t");

        Assert.Equal(_h.ProjectRoot, (await _h.Contexts.ForRunAsync(runId, default)).Paths.RepositoryRoot);
        Assert.Equal(_h.FactoryRoot, (await _h.Contexts.ForProjectAsync(null, default)).Paths.RepositoryRoot);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _h.Contexts.ForRunAsync(Guid.NewGuid(), default));
    }

    [Fact]
    public async Task ProjectContext_ForAProjectWhoseFolderIsGone_SaysSo()
    {
        var project = await _h.RegisterAndInstallAsync();
        Directory.Move(_h.ProjectRoot, _h.ProjectRoot + "-moved");
        try
        {
            var ex = await Assert.ThrowsAsync<DirectoryNotFoundException>(() => _h.Contexts.ForProjectAsync(project.Id, default));
            Assert.Contains(project.Name, ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Move(_h.ProjectRoot + "-moved", _h.ProjectRoot);
        }
    }

    [Fact]
    public async Task DetectGit_ReadsTheGitHubRemoteAndDefaultBranch()
    {
        _h.Git.Respond = spec => string.Join(' ', spec.Arguments) switch
        {
            "rev-parse --is-inside-work-tree" => ScriptedProcessRunner.Ok("true\n"),
            "remote get-url origin" => ScriptedProcessRunner.Ok("https://github.com/acme/sample-sales.git\n"),
            "symbolic-ref --short refs/remotes/origin/HEAD" => ScriptedProcessRunner.Ok("origin/develop\n"),
            _ => ScriptedProcessRunner.Fail(1, "unexpected"),
        };

        var info = await _h.Registry.DetectGitAsync(_h.ProjectRoot);

        Assert.True(info.IsRepository);
        Assert.Equal("acme/sample-sales", info.GitHubRepository);
        Assert.Equal("develop", info.DefaultBranch);
        Assert.All(_h.Git.Specs, s => Assert.Equal(_h.ProjectRoot, s.WorkingDirectory));
    }

    [Theory]
    [InlineData("acme/sample-sales", "acme/sample-sales")]
    [InlineData("https://github.com/acme/sample.sales.git", "acme/sample.sales")]
    [InlineData("git@github.com:acme/sales.git", "acme/sales")]
    [InlineData("ssh://git@github.com/acme/sales", "acme/sales")]
    [InlineData("https://gitlab.com/acme/sales", null)]
    [InlineData("acme", null)]
    [InlineData("", null)]
    public void ParseGitHubRepository_AcceptsTheUsualForms(string input, string? expected) =>
        Assert.Equal(expected, ProjectPaths.ParseGitHubRepository(input));

    [Fact]
    public void PathHelpers_TreatTrailingSeparatorsAndSiblingPrefixesCorrectly()
    {
        var root = Path.Combine(Path.GetTempPath(), "factory-tests", "abc");

        Assert.True(ProjectPaths.IsSameOrInside(root + Path.DirectorySeparatorChar, root));
        Assert.True(ProjectPaths.IsSameOrInside(Path.Combine(root, "x"), root));
        Assert.False(ProjectPaths.IsSameOrInside(root + "-other", root)); // a sibling that shares the prefix
        Assert.Equal("my-project-2", ProjectPaths.ToKey("  My Project #2 "));
        Assert.True(ProjectPaths.IsValidKey("sample-sales"));
        Assert.False(ProjectPaths.IsValidKey("sample--sales"));
    }

    private async Task Refused(string path, string because, string? gitHub = null, string? key = null, string name = "Sample")
    {
        var ex = await Assert.ThrowsAsync<ProjectValidationException>(() => _h.Registry.RegisterAsync(new ProjectRegistration
        {
            Name = name,
            Key = key,
            LocalPath = path,
            GitHubRepository = gitHub,
        }, "t"));
        Assert.Contains(because, ex.Message, StringComparison.Ordinal);
    }
}
