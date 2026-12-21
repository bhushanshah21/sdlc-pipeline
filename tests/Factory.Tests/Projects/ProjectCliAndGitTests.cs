using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Projects;
using Factory.Tests.Infrastructure;
using Microsoft.Extensions.Options;

namespace Factory.Tests.Projects;

/// <summary>How the Claude CLI and git are started for a project, plus opt-in checks against the real tools.</summary>
public sealed class ProjectCliAndGitTests : IDisposable
{
    private static readonly string? Cli = Environment.GetEnvironmentVariable("FACTORY_TEST_CLAUDE_CLI");

    private readonly TempDirectory _factory = TestProjects.CreateFactoryRoot();
    private readonly TempDirectory _project = TestProjects.CreateProjectRepository(withBacklog: false);

    public void Dispose()
    {
        _factory.Dispose();
        _project.Dispose();
    }

    private FactoryPaths ProjectPathsFor() => ProjectPaths.For(_project.Path, _factory.Path);

    [Fact]
    public void Arguments_ForAProject_DoNotAddTheFactory_AndOnlyQaGetsTheAuditToolFolder()
    {
        var options = new ClaudeOptions();

        var planner = ClaudeAgentRunner.BuildArguments("planner", "{}", ProjectPathsFor(), options);
        var qa = ClaudeAgentRunner.BuildArguments("qa", "{}", ProjectPathsFor(), options);
        var legacy = ClaudeAgentRunner.BuildArguments("planner", "{}", new FactoryPaths(_factory.Path), options);

        Assert.DoesNotContain("--add-dir", planner);
        var addDir = qa.ToList().IndexOf("--add-dir");
        Assert.Equal(Path.Combine(_factory.Path, "tools", "playwright-audit"), qa[addDir + 1]);
        Assert.Contains(_factory.Path, legacy);
    }

    [Fact]
    public async Task Runner_StartsTheCliInTheProjectRoot_WithTheProjectsOwnAgentFile()
    {
        await new ProjectAssetService(new FactoryAssetCatalog(_factory.Combine("templates", "project"), _factory.Combine(".sdlc", "schemas")))
            .InstallAsync(_project.Path, "p", false, default);
        var process = new ScriptedProcessRunner { Respond = _ => ScriptedProcessRunner.Ok("not json") };
        var runner = new ClaudeAgentRunner(process, new JsonSchemaArtifactValidator(), new FactoryPaths(_factory.Path), Options.Create(new FactoryOptions()));

        await runner.RunAsync(new AgentInvocation(Guid.NewGuid(), "FEAT-1", WorkflowStage.Planning, "planner", ArtifactKind.Plan, "p") { Paths = ProjectPathsFor() },
            default);
        var missing = await runner.RunAsync(
            new AgentInvocation(Guid.NewGuid(), "FEAT-1", WorkflowStage.Planning, "release-notes", ArtifactKind.Plan, "p") { Paths = ProjectPathsFor() }, default);

        Assert.Equal(_project.Path, Assert.Single(process.Specs).WorkingDirectory);
        Assert.Equal(AgentFailureKind.AgentNotDefined, missing.FailureKind);
        Assert.Contains(".claude/agents/release-notes.md", missing.Error, StringComparison.Ordinal);
        Assert.Contains("install or upgrade", missing.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheRealCli_FindsEveryInstalledAgent_InTheProjectRepository()
    {
        if (string.IsNullOrWhiteSpace(Cli))
        {
            return; // Opt-in: FACTORY_TEST_CLAUDE_CLI=claude. Free: an empty prompt stops the CLI before any model call.
        }

        await new ProjectAssetService(new FactoryAssetCatalog(_factory.Combine("templates", "project"), _factory.Combine(".sdlc", "schemas")))
            .InstallAsync(_project.Path, "p", false, default);
        var runner = new ProcessRunner();

        foreach (var agent in Directory.GetFiles(_project.Combine(".claude", "agents"), "*.md").Select(Path.GetFileNameWithoutExtension))
        {
            var output = await StartAsync(runner, agent!);
            Assert.DoesNotContain("not found", output, StringComparison.Ordinal);
            Assert.Contains("Input must be provided", output, StringComparison.Ordinal);
        }

        Assert.Contains("--agent 'release-notes' not found", await StartAsync(runner, "release-notes"), StringComparison.Ordinal); // control
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RealGit_PushesTheFeatureBranchToTheProjectsRemote_ThenAsksGhForThePullRequest()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/sh"))
        {
            return; // The fake gh below is a POSIX shell script.
        }

        using var remote = new TempDirectory();
        var git = new ProcessRunner();
        await Git(git, remote.Path, "init", "--bare", "--quiet", "--initial-branch=main");
        await Git(git, _project.Path, "init", "--quiet", "--initial-branch=main");
        await Git(git, _project.Path, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "--allow-empty", "-m", "init", "--quiet");
        await Git(git, _project.Path, "remote", "add", "origin", remote.Path);
        await Git(git, _project.Path, "checkout", "--quiet", "-b", "feat/FEAT-001");
        await File.WriteAllTextAsync(_project.Combine("change.txt"), "change");
        await Git(git, _project.Path, "add", "change.txt");
        await Git(git, _project.Path, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-m", "FEAT-001: change", "--quiet");
        var gh = _factory.Write("fake-gh.sh",
            "#!/bin/sh\ncat > /dev/null\nif [ \"$2\" = \"list\" ]; then echo '[]'; else echo 'https://github.com/acme/sample-sales/pull/3'; fi\n");
        File.SetUnixFileMode(gh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var options = new FactoryOptions();
        options.PullRequests.GhExecutablePath = gh;

        var result = await new GhCliPullRequestPublisher(git, Options.Create(options)).PublishAsync(
            new PullRequestRequest(_project.Path, "acme/sample-sales", "origin", "main", "feat/FEAT-001", "FEAT-001: change", "body", Draft: true), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(3, result.Number);
        var pushed = await git.RunAsync(new ProcessSpec("git", ["rev-parse", "refs/heads/feat/FEAT-001"], remote.Path, null, TimeSpan.FromSeconds(30)), default);
        var local = await git.RunAsync(new ProcessSpec("git", ["rev-parse", "HEAD"], _project.Path, null, TimeSpan.FromSeconds(30)), default);
        Assert.Equal(local.StandardOutput.Trim(), pushed.StandardOutput.Trim());
    }

    private async Task<string> StartAsync(ProcessRunner runner, string agent)
    {
        var result = await runner.RunAsync(new ProcessSpec(Cli!, ["-p", "--agent", agent, "--output-format", "json", "--json-schema", "{\"type\":\"object\"}"],
            _project.Path, "", TimeSpan.FromSeconds(60)), default);
        return result.StandardOutput + result.StandardError;
    }

    private static async Task Git(ProcessRunner runner, string directory, params string[] args)
    {
        var result = await runner.RunAsync(new ProcessSpec("git", args, directory, null, TimeSpan.FromSeconds(30)), default);
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', args)}: {result.StandardError}");
    }
}
