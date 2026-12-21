using System.ComponentModel;
using Factory.Contracts.Artifacts;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Orchestrator.Persistence;
using Factory.Orchestrator.Projects;
using Factory.Tests.Infrastructure;
using Microsoft.Extensions.Options;

namespace Factory.Tests.Projects;

/// <summary>Pushing feat/&lt;ticket-id&gt; and opening the pull request in the project's own repository (git and gh faked).</summary>
public sealed class PullRequestTests : IDisposable
{
    private readonly ProjectHarness _h = new();
    private readonly ScriptedProcessRunner _process = new();

    public void Dispose() => _h.Dispose();

    private GhCliPullRequestPublisher Publisher() => new(_process, Options.Create(new FactoryOptions()));

    private static PullRequestRequest Request(bool draft = true) =>
        new("/repos/sample", "acme/sample-sales", "origin", "develop", "feat/FEAT-001", "FEAT-001: Region filter", "## Body\nwith `code`", draft);

    [Fact]
    public async Task Publish_PushesTheBranch_ThenCreatesADraftPullRequest_WithTheBodyOnStdin()
    {
        _process.Respond = spec => string.Join(' ', spec.Arguments.Take(2)) switch
        {
            "pr list" => ScriptedProcessRunner.Ok("[]"),
            "pr create" => ScriptedProcessRunner.Ok("Creating draft pull request for feat/FEAT-001 into develop\nhttps://github.com/acme/sample-sales/pull/7\n"),
            _ => null,
        };

        var result = await Publisher().PublishAsync(Request(), default);

        Assert.True(result.Succeeded, result.Error);
        Assert.True(result.Created);
        Assert.Equal("https://github.com/acme/sample-sales/pull/7", result.Url);
        Assert.Equal(7, result.Number);
        Assert.Equal(4, _process.Specs.Count);
        Assert.Equal(["rev-parse", "--verify", "--quiet", "refs/heads/feat/FEAT-001"], _process.Specs[0].Arguments);
        Assert.Equal("git", _process.Specs[1].FileName);
        Assert.Equal(["push", "--set-upstream", "origin", "refs/heads/feat/FEAT-001:refs/heads/feat/FEAT-001"], _process.Specs[1].Arguments);
        Assert.DoesNotContain(_process.Specs[1].Arguments, a => a.Contains("force", StringComparison.Ordinal));
        Assert.Equal("gh", _process.Specs[2].FileName);
        Assert.Contains("--head", _process.Specs[2].Arguments);
        var create = _process.Specs[3];
        Assert.Equal(["pr", "create", "--repo", "acme/sample-sales", "--base", "develop", "--head", "feat/FEAT-001", "--title", "FEAT-001: Region filter",
            "--body-file", "-", "--draft"], create.Arguments);
        Assert.Equal("## Body\nwith `code`", create.StandardInput);
        Assert.Equal("1", create.Environment!["GH_PROMPT_DISABLED"]);
        Assert.All(_process.Specs, s => Assert.Equal("/repos/sample", s.WorkingDirectory));
    }

    [Fact]
    public async Task Publish_WhenAPullRequestIsAlreadyOpen_UpdatesItInsteadOfOpeningAnother()
    {
        _process.Respond = spec => string.Join(' ', spec.Arguments.Take(2)) == "pr list"
            ? ScriptedProcessRunner.Ok("""[{"number":12,"url":"https://github.com/acme/sample-sales/pull/12"}]""")
            : null;

        var result = await Publisher().PublishAsync(Request(draft: false), default);

        Assert.True(result.Succeeded);
        Assert.False(result.Created);
        Assert.Equal(12, result.Number);
        var edit = _process.Specs.Last();
        Assert.Equal(["pr", "edit", "12", "--repo", "acme/sample-sales", "--title", "FEAT-001: Region filter", "--body-file", "-"], edit.Arguments);
        Assert.DoesNotContain(_process.Specs, s => s.Arguments.Contains("create"));
    }

    [Fact]
    public async Task Publish_StopsWhenThePushFails_AndSaysWhy()
    {
        _process.Respond = spec => spec.Arguments[0] == "push" ? ScriptedProcessRunner.Fail(128, "fatal: Authentication failed for 'https://github.com/acme/sample-sales.git/'") : null;

        var result = await Publisher().PublishAsync(Request(), default);

        Assert.False(result.Succeeded);
        Assert.Contains("Authentication failed", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(_process.Specs, s => s.FileName == "gh");
    }

    [Fact]
    public async Task Publish_RefusesAMissingBranch_OddNames_AndAMissingGhCli()
    {
        _process.Respond = spec => spec.Arguments[0] == "rev-parse" ? ScriptedProcessRunner.Fail(1, "") : null;
        var missing = await Publisher().PublishAsync(Request(), default);
        Assert.Contains("does not exist", missing.Error, StringComparison.Ordinal);

        var odd = await Publisher().PublishAsync(Request() with { HeadBranch = "--upload-pack=evil" }, default);
        Assert.Contains("Refusing", odd.Error, StringComparison.Ordinal);

        var noGh = new GhCliPullRequestPublisher(new ThrowingRunner(), Options.Create(new FactoryOptions()));
        var result = await noGh.PublishAsync(Request(), default);
        Assert.Contains("Is it installed and on PATH", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReachingThePrGate_OpensThePullRequestInTheProjectsRepository_WithTheAgentVersionsInItsDescription()
    {
        var project = await _h.RegisterAndInstallAsync();
        var developer = Path.Combine(_h.ProjectRoot, ".claude", "agents", "developer.md");
        await File.AppendAllTextAsync(developer, "\nProject tweak.\n");

        var id = await _h.RunToPrGateAsync(project.Id);
        var run = await _h.GetRunAsync(id);

        var request = Assert.Single(_h.PullRequests.Requests);
        Assert.Equal(_h.ProjectRoot, request.WorkingDirectory);
        Assert.Equal("acme/sample-sales", request.GitHubRepository);
        Assert.Equal("develop", request.BaseBranch);
        Assert.Equal("feat/FEAT-001", request.HeadBranch);
        Assert.True(request.Draft);
        Assert.StartsWith("FEAT-001: ", request.Title, StringComparison.Ordinal);
        Assert.Contains($"Enterprise Software Factory **{FactoryVersion.Build}**", request.Body, StringComparison.Ordinal);
        Assert.Contains($"| intake | {TestProjects.AgentVersion("intake")} |", request.Body, StringComparison.Ordinal);
        Assert.Contains($"| developer | {TestProjects.AgentVersion("developer")} |", request.Body, StringComparison.Ordinal);
        Assert.Contains($"changed locally (installed {TestProjects.AgentVersion("developer")})", request.Body, StringComparison.Ordinal);
        Assert.Contains("never merges", request.Body, StringComparison.Ordinal);
        Assert.Equal(WorkflowStage.AwaitingPrApproval, run.Stage);
        Assert.Equal("https://github.com/acme/sample-sales/pull/42", run.PullRequestUrl);
        Assert.Equal(42, run.PullRequestNumber);
        Assert.Null(run.PullRequestError);
        Assert.Contains(run.Steps, s => s.Actor == "github" && s.Message!.StartsWith("Opened pull request", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailedPush_IsRecorded_TheRunStillWaitsAtThePrGate_AndCanBeRetried()
    {
        var project = await _h.RegisterAndInstallAsync();
        _h.PullRequests.Next = _ => PullRequestResult.Failed("git push failed: permission denied");

        var id = await _h.RunToPrGateAsync(project.Id);
        var failed = await _h.GetRunAsync(id);

        Assert.Equal(WorkflowStage.AwaitingPrApproval, failed.Stage);
        Assert.Null(failed.PullRequestUrl);
        Assert.Equal("git push failed: permission denied", failed.PullRequestError);
        Assert.Contains(failed.Steps, s => s.Outcome == StepOutcome.Failed && s.Actor == "github");

        _h.PullRequests.Next = null;
        var retry = await _h.Engine.PublishPullRequestAsync(id, "lead");
        var fixedRun = await _h.GetRunAsync(id);

        Assert.True(retry.Succeeded);
        Assert.Equal(retry.Url, fixedRun.PullRequestUrl);
        Assert.Null(fixedRun.PullRequestError);
        Assert.Contains(fixedRun.Steps, s => s.Actor == "lead" && s.Message!.Contains("pull request", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AProjectWithoutAGitHubRepository_GetsNoPushOrPullRequest_AndTheStepLogSaysSo()
    {
        var project = await _h.RegisterAndInstallAsync(gitHub: null);

        var id = await _h.RunToPrGateAsync(project.Id);
        var run = await _h.GetRunAsync(id);

        Assert.Empty(_h.PullRequests.Requests);
        Assert.Contains(run.Steps, s => s.Message!.Contains("has no GitHub repository set", StringComparison.Ordinal));
        var retry = await _h.Engine.PublishPullRequestAsync(id, "lead");
        Assert.False(retry.Succeeded);
    }

    [Fact]
    public async Task ApprovingTheGate_NeverMerges()
    {
        var project = await _h.RegisterAndInstallAsync();
        var id = await _h.RunToPrGateAsync(project.Id);

        await _h.Engine.ApproveAsync(id, "lead");

        Assert.Equal(WorkflowStage.Completed, (await _h.GetRunAsync(id)).Stage);
        Assert.Single(_h.PullRequests.Requests); // opened once; approval does not touch GitHub
        Assert.DoesNotContain(_h.Git.Specs, s => s.Arguments.Contains("merge"));
    }

    [Fact]
    public void Body_EscapesAgentTextAndSaysWhenVersionsAreMissing()
    {
        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(), ItemId = "BUG-9", ItemTitle = "<script>", Source = "markdown", CreatedBy = "t",
            IntakeJson = FactoryJson.Serialize(SampleArtifacts.Intake(Guid.NewGuid(), "BUG-9") with { Summary = "Ping @octocat <b>now</b>\nsecond line" }),
        };

        var body = PullRequestBodyBuilder.Build(run, null);

        Assert.Contains("&lt;script>", body, StringComparison.Ordinal);
        Assert.Contains("@\u200boctocat", body, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", body, StringComparison.Ordinal);
        Assert.Contains("Agent versions were not recorded", body, StringComparison.Ordinal);
    }

    private sealed class ThrowingRunner : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken) =>
            spec.FileName == "gh" ? throw new Win32Exception(2, "No such file or directory") : Task.FromResult(ScriptedProcessRunner.Ok("[]"));
    }
}
