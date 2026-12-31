using Bunit;
using Factory.Contracts.Workflow;
using Factory.Dashboard.Components.Shared;
using Factory.Orchestrator.Agents;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace Factory.Tests.Dashboard;

/// <summary>
/// The live progress panel running interactively (as in a browser tab): a new step shows within a fraction of a second
/// even while git takes far longer, a running command counts up, and a slow git is not asked again and again.
/// </summary>
public sealed class LiveAgentProgressComponentTests : IAsyncDisposable
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(2);
    private readonly BunitContext _ctx = new();
    private readonly InMemoryAgentProgressStore _store = new();
    private readonly SlowWorkingTree _git = new(TimeSpan.FromSeconds(30));
    private readonly Guid _runId = Guid.NewGuid();

    public LiveAgentProgressComponentTests()
    {
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _ctx.Services.AddMudServices();
        _ctx.Services.AddSingleton<IAgentProgressStore>(_store);
        _ctx.Services.AddSingleton<IWorkingTreeChanges>(_git);
        _ctx.Services.AddSingleton(TimeProvider.System);
        _ctx.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
    }

    public async ValueTask DisposeAsync() => await _ctx.DisposeAsync();

    private IAgentProgressSession Begin() =>
        _store.Begin(new AgentProgressStart(_runId, "qa", WorkflowStage.QaTesting, 1, WorkingDirectory: "/repo", BaselineCommit: "e64c48fd301a95a3"));

    [Fact]
    public void ANewStep_ShowsWithinASecond_WhileGitIsStillRunning()
    {
        using var session = Begin();
        var cut = _ctx.Render<LiveAgentProgress>(p => p.Add(x => x.RunId, _runId).Add(x => x.IsExecuting, true));
        _git.WaitForFirstRead(Soon); // git has started its 30-second read

        var reported = DateTime.UtcNow;
        session.Report(new AgentActivity(reported, AgentActivityKind.Tool, "Run: dotnet test --nologo --no-build", "Bash", ToolUseId: "t1", Key: "tool:t1"));

        cut.WaitForAssertion(() => Assert.Contains("Now: Run: dotnet test --nologo --no-build (running for", cut.Markup, StringComparison.Ordinal),
            TimeSpan.FromSeconds(1));
        Assert.True(DateTime.UtcNow - reported < TimeSpan.FromSeconds(1));
        Assert.Equal(1, _git.Started); // still the first read: the step did not wait for it, nor start another
        Assert.Contains("Checking git...", cut.Markup, StringComparison.Ordinal);

        // The result comes back: the page says the agent is thinking, again without waiting for git.
        session.ToolsFinished(["t1"], DateTime.UtcNow);
        cut.WaitForAssertion(() => Assert.Contains("Thinking about the next step", cut.Markup, StringComparison.Ordinal), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void ARunningCommand_CountsUpEverySecond_WithoutNewSteps()
    {
        using var session = Begin();
        session.Report(new AgentActivity(DateTime.UtcNow.AddMinutes(-7).AddSeconds(-50), AgentActivityKind.Tool, "Run: dotnet test", "Bash", ToolUseId: "t1"));
        var cut = _ctx.Render<LiveAgentProgress>(p => p.Add(x => x.RunId, _runId).Add(x => x.IsExecuting, true));

        cut.WaitForAssertion(() => Assert.Contains("(running for 7m 5", cut.Markup, StringComparison.Ordinal), Soon);
        cut.WaitForAssertion(() => Assert.Contains("(running for 7m 5", cut.Markup, StringComparison.Ordinal), Soon);
        var first = Between(cut.Markup, "(running for ", ")");
        cut.WaitForAssertion(() => Assert.NotEqual(first, Between(cut.Markup, "(running for ", ")")), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void FilesChanged_AppearWhenGitAnswers_AndAFinishedAgentIsReadOnce()
    {
        _git.Delay = TimeSpan.FromMilliseconds(50);
        var session = Begin();
        session.Complete(true, "Returned a valid QaReport");
        var cut = _ctx.Render<LiveAgentProgress>(p => p.Add(x => x.RunId, _runId));

        cut.WaitForAssertion(() => Assert.Contains("src/TradeJournal.Web/Program.cs", cut.Markup, StringComparison.Ordinal), Soon);
        Thread.Sleep(300);
        Assert.Equal(1, _git.Started);
    }

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal) + start.Length;
        return text[from..text.IndexOf(end, from, StringComparison.Ordinal)];
    }

    /// <summary>Git that takes <paramref name="delay"/> per read, like a large repository during a test run on Windows.</summary>
    private sealed class SlowWorkingTree(TimeSpan delay) : IWorkingTreeChanges
    {
        public TimeSpan Delay { get; set; } = delay;

        private readonly ManualResetEventSlim _firstRead = new();
        private int _started;

        public int Started => Volatile.Read(ref _started);

        public void WaitForFirstRead(TimeSpan timeout) => Assert.True(_firstRead.Wait(timeout), "git was never asked");

        public Task<(string? Head, IReadOnlyCollection<string> Dirty)> CaptureBaselineAsync(string workingDirectory, CancellationToken cancellationToken) =>
            Task.FromResult<(string?, IReadOnlyCollection<string>)>(("e64c48fd301a95a3", []));

        public async Task<WorkingTreeReport> ReadAsync(string workingDirectory, string? baselineCommit, IReadOnlyCollection<string> dirtyAtStart,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _started);
            _firstRead.Set();
            await Task.Delay(Delay, cancellationToken);
            return new WorkingTreeReport(true, "feat/FEAT-001",
                [new WorkingTreeFile("src/TradeJournal.Web/Program.cs", FileChangeKind.Modified, 3, 1, false)], null);
        }
    }
}
