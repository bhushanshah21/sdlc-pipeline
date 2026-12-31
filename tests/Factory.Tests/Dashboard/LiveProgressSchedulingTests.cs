using Factory.Contracts.Workflow;
using Factory.Dashboard.Components.Shared;
using Factory.Orchestrator.Agents;

namespace Factory.Tests.Dashboard;

/// <summary>
/// How the run page keeps up: one render for a burst of steps, git on its own slower schedule that backs off when git is
/// slow, and a "Now" line that says what is running and for how long, or that the agent is thinking.
/// </summary>
public sealed class LiveProgressSchedulingTests
{
    private static readonly DateTime Now = new(2026, 12, 29, 21, 11, 0, DateTimeKind.Utc);

    private static AgentProgressSnapshot Session(bool active = true, string? folder = "/repo", IReadOnlyList<RunningStep>? running = null,
        DateTime? thinkingSince = null) => new()
    {
        SessionKey = Guid.NewGuid(),
        RunId = Guid.NewGuid(),
        AgentName = "qa",
        Stage = WorkflowStage.QaTesting,
        Attempt = 1,
        StartedUtc = Now.AddMinutes(-11),
        LastActivityUtc = Now.AddMinutes(-8),
        FinishedUtc = active ? null : Now,
        WorkingDirectory = folder,
        Running = running ?? [],
        ThinkingSinceUtc = thinkingSince ?? Now.AddMinutes(-11),
    };

    [Fact]
    public void NowLine_NamesTheRunningCommandAndHowLongItHasRun()
    {
        var test = new RunningStep("t1", "Run: dotnet test --nologo --no-build", Now.AddMinutes(-7).AddSeconds(-48), "Bash");
        var grep = new RunningStep("t2", "Search for \"ConnectionStrings\" in src", Now.AddSeconds(-2), "Grep");

        Assert.Equal("Run: dotnet test --nologo --no-build (running for 7m 48s)", LiveProgressScheduling.NowLine(Session(running: [test]), Now));
        Assert.Equal("Search for \"ConnectionStrings\" in src (running for 2s), and 1 more step running",
            LiveProgressScheduling.NowLine(Session(running: [test, grep]), Now));
        Assert.Equal("Thinking about the next step (45s)", LiveProgressScheduling.NowLine(Session(thinkingSince: Now.AddSeconds(-45)), Now));
    }

    [Fact]
    public void NextGitDelay_IsAtLeastFiveSeconds_AndBacksOffWhenGitIsSlow()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), LiveProgressScheduling.NextGitDelay(TimeSpan.FromMilliseconds(80)));
        Assert.Equal(TimeSpan.FromSeconds(12), LiveProgressScheduling.NextGitDelay(TimeSpan.FromSeconds(4)));
        Assert.Equal(TimeSpan.FromSeconds(60), LiveProgressScheduling.NextGitDelay(TimeSpan.FromSeconds(45)));
        Assert.Equal(TimeSpan.FromSeconds(5), LiveProgressScheduling.NextGitDelay(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void GitDue_ReadsRunningAgentsEachTime_AndAFinishedOneOnlyOnce()
    {
        var running = Session();
        var finished = Session(active: false);
        var readAlready = Session(active: false);
        var noFolder = Session(folder: null);

        var due = LiveProgressScheduling.GitDue([running, finished, readAlready, noFolder], new HashSet<Guid> { readAlready.SessionKey });

        Assert.Equal([running.SessionKey, finished.SessionKey], due.Select(s => s.SessionKey));
    }

    [Fact]
    public async Task CoalescingTrigger_RendersOnceForABurstOfSteps_AndAgainForStepsThatComeAfter()
    {
        var runs = 0;
        using var stop = new CancellationTokenSource();
        var trigger = new CoalescingTrigger(TimeSpan.FromMilliseconds(50), () => { Interlocked.Increment(ref runs); return Task.CompletedTask; }, stop.Token);

        var accepted = Enumerable.Range(0, 200).Count(_ => trigger.Request());
        await WaitUntilAsync(() => Volatile.Read(ref runs) == 1);
        await Task.Delay(100);
        Assert.Equal(1, accepted);
        Assert.Equal(1, Volatile.Read(ref runs));

        Assert.True(trigger.Request());
        await WaitUntilAsync(() => Volatile.Read(ref runs) == 2);

        await stop.CancelAsync();
        Assert.False(trigger.Request()); // the page closed
    }

    [Fact]
    public async Task CoalescingTrigger_KeepsWorking_AfterARenderThrows()
    {
        var runs = 0;
        var trigger = new CoalescingTrigger(TimeSpan.FromMilliseconds(10), () =>
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                throw new InvalidOperationException("one bad render");
            }

            return Task.CompletedTask;
        }, CancellationToken.None);

        trigger.Request();
        await WaitUntilAsync(() => Volatile.Read(ref runs) == 1);
        await Task.Delay(30);
        Assert.True(trigger.Request());
        await WaitUntilAsync(() => Volatile.Read(ref runs) == 2);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "timed out waiting");
    }
}
