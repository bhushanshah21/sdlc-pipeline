using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Tests.Infrastructure;
using Microsoft.Extensions.Options;

namespace Factory.Tests.Agents;

/// <summary>
/// Stop from the dashboard cancels the agent's token. With real processes that must end the CLI and everything it started
/// (a build, a test run, a dev server), not only the CLI itself.
/// </summary>
public sealed class StopProcessTreeTests : IDisposable
{
    private static readonly Guid RunId = Guid.Parse("8a0e3f61-3333-4b7c-9d1e-abcdefabcdef");
    private readonly TempDirectory _root = new();
    private readonly FactoryOptions _options = new();
    private readonly FactoryPaths _paths;

    public StopProcessTreeTests()
    {
        _paths = new FactoryPaths(_root.Path, _options);
        _root.Write(".claude/agents/developer.md", "---\nname: developer\n---\n");
    }

    public void Dispose() => _root.Dispose();

    [Fact]
    public async Task Cancelling_EndsTheStandInCliAndTheChildProcessItStarted()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // The stand-in CLI is a POSIX shell script; Process.Kill(entireProcessTree) is the same call on Windows.
        }

        // A stand-in for the Claude CLI that starts a long child (like `dotnet test`), records its pid and waits for it.
        var pidFile = _root.Combine("child.pid");
        var cli = _root.Write("fake-claude.sh", $"#!/bin/sh\ncat > /dev/null\nsleep 300 &\necho $! > '{pidFile}'\nwait\n");
        File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _options.Claude.ExecutablePath = cli;
        var store = new InMemoryAgentProgressStore();
        var runner = new ClaudeAgentRunner(new ProcessRunner(), new JsonSchemaArtifactValidator(), _paths, Options.Create(_options), progress: store);
        using var stop = new CancellationTokenSource();

        var running = runner.RunAsync(new AgentInvocation(RunId, "FEAT-001", WorkflowStage.Developing, "developer", ArtifactKind.DevResult, "Implement FEAT-001"),
            stop.Token);
        var childPid = await WaitForPidAsync(pidFile);
        Assert.True(IsAlive(childPid), "The stand-in's child did not start.");

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(20)));

        for (var i = 0; i < 100 && IsAlive(childPid); i++)
        {
            await Task.Delay(50);
        }

        Assert.False(IsAlive(childPid), $"Child process {childPid} is still running after the stop.");
        var session = Assert.Single(store.ForRun(RunId));
        Assert.False(session.IsActive);
        Assert.False(session.Succeeded);
        Assert.StartsWith("Stopped before it finished", session.Recent[^1].Summary, StringComparison.Ordinal);
    }

    private static async Task<int> WaitForPidAsync(string path)
    {
        for (var i = 0; i < 200; i++)
        {
            if (File.Exists(path) && int.TryParse((await File.ReadAllTextAsync(path)).Trim(), out var pid))
            {
                return pid;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The stand-in CLI never wrote its child's pid.");
    }

    /// <summary>Running and not a zombie (a killed orphan can linger as a zombie until its new parent reaps it).</summary>
    private static bool IsAlive(int pid)
    {
        var stat = $"/proc/{pid}/stat";
        if (File.Exists(stat))
        {
            try
            {
                var text = File.ReadAllText(stat);
                var state = text[(text.LastIndexOf(')') + 2)..].Split(' ')[0];
                return state != "Z" && state != "X";
            }
            catch (IOException)
            {
                return false; // Gone between the check and the read.
            }
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
