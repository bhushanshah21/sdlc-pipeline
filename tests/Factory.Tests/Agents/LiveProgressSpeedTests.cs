using System.Text.Json.Nodes;
using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Tests.Infrastructure;
using Microsoft.Extensions.Options;

namespace Factory.Tests.Agents;

/// <summary>
/// Live progress that keeps up with the agent: a long command shows as running (with its start time) until its result
/// comes back, the CLI's own session log is read as a second source so steps arrive even when the CLI's output is held
/// back, a step read from both sources is kept once, and git reads are shared rather than repeated.
/// </summary>
public sealed class LiveProgressSpeedTests : IDisposable
{
    private static readonly Guid RunId = Guid.Parse("5d2e7c3f-3333-4d3e-9f40-23456789abcd");
    private static readonly DateTime Now = new(2026, 12, 29, 21, 0, 0, DateTimeKind.Utc);
    private const string SessionId = "8dc5157f-15b7-4187-9ab1-4ce59b651fcb";
    private readonly TempDirectory _root = new();
    private readonly FactoryOptions _options = new();
    private readonly FactoryPaths _paths;

    public LiveProgressSpeedTests()
    {
        _paths = new FactoryPaths(_root.Path, _options);
        _root.Write(".claude/agents/developer.md", "---\nname: developer\n---\n");
        _options.Claude.ConfigDirectory = _root.Combine("claude-config");
    }

    public void Dispose() => _root.Dispose();

    private string LogFolder => _root.Combine("claude-config", "projects", "C--Bhushan-Claude-Apps-trade-journal-v2");

    private static string Init() =>
        $$"""{"type":"system","subtype":"init","cwd":"/x","session_id":"{{SessionId}}","model":"claude-test"}""";

    /// <summary>An assistant tool call; with <paramref name="at"/> it is shaped like a session log entry (timestamp, isSidechain).</summary>
    private static string ToolUse(string id, string name, JsonObject input, DateTime? at = null, string messageId = "msg_1")
    {
        var line = new JsonObject
        {
            ["type"] = "assistant",
            ["message"] = new JsonObject
            {
                ["id"] = messageId,
                ["role"] = "assistant",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = name, ["input"] = input }),
            },
        };
        if (at is { } time)
        {
            line["isSidechain"] = false;
            line["timestamp"] = time.ToString("O");
            line["sessionId"] = SessionId;
        }
        else
        {
            line["parent_tool_use_id"] = null;
            line["session_id"] = SessionId;
        }

        return line.ToJsonString();
    }

    private static string ToolResult(string id, bool error = false, DateTime? at = null, string content = "ok")
    {
        var line = new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id, ["is_error"] = error, ["content"] = content }),
            },
        };
        if (at is { } time)
        {
            line["timestamp"] = time.ToString("O");
        }

        return line.ToJsonString();
    }

    private static string Result() => new JsonObject
    {
        ["type"] = "result",
        ["subtype"] = "success",
        ["is_error"] = false,
        ["session_id"] = SessionId,
        ["result"] = "",
        ["structured_output"] = JsonNode.Parse(FactoryJson.Serialize(SampleArtifacts.DevResult(RunId, 1, "FEAT-001", 0))),
        ["usage"] = new JsonObject { ["input_tokens"] = 10, ["output_tokens"] = 5 },
    }.ToJsonString();

    private static AgentInvocation Dev() =>
        new(RunId, "FEAT-001", WorkflowStage.Developing, "developer", ArtifactKind.DevResult, "Implement FEAT-001");

    // ---------- Parser ----------

    [Fact]
    public void Parser_GivesToolCallsAnIdAndAKey_AndToolResultsSayWhichCallsFinished()
    {
        var call = ClaudeStreamParser.Parse(ToolUse("toolu_1", "Bash", new JsonObject { ["command"] = "dotnet test" }), null, Now);
        var ok = ClaudeStreamParser.Parse(ToolResult("toolu_1", at: Now.AddMinutes(5)), null, Now);
        var failed = ClaudeStreamParser.Parse(ToolResult("toolu_2", error: true, content: "Exit code 1"), null, Now);

        var step = Assert.Single(call.Activities);
        Assert.Equal("toolu_1", step.ToolUseId);
        Assert.Equal("tool:toolu_1", step.Key);
        Assert.Equal(Now, step.AtUtc); // a stream line has no time of its own: when it was read
        Assert.Empty(ok.Activities);
        Assert.Equal(["toolu_1"], ok.FinishedToolUseIds);
        Assert.Equal(Now.AddMinutes(5), ok.AtUtc); // a session log entry carries its own time
        Assert.Equal(["toolu_2"], failed.FinishedToolUseIds);
        Assert.Equal("error:toolu_2", Assert.Single(failed.Activities).Key);
    }

    [Fact]
    public void Parser_ReadsSessionLogEntries_WithTheirRealTime_AndSidechainsAsSubagents()
    {
        var at = new DateTime(2026, 12, 30, 5, 15, 10, 432, DateTimeKind.Utc);
        var entry = ClaudeStreamParser.Parse(
            ToolUse("toolu_012c", "Bash", new JsonObject { ["command"] = "docker ps --format \"{{.Names}}\"" }, at), null, Now);
        var sidechain = JsonNode.Parse(ToolUse("toolu_s", "Read", new JsonObject { ["file_path"] = "/x/a.cs" }, at))!.AsObject();
        sidechain["isSidechain"] = true;
        var snapshot = ClaudeStreamParser.Parse("""{"type":"file-history-snapshot","messageId":"m"}""", null, Now);

        var step = Assert.Single(entry.Activities);
        Assert.Equal(at, step.AtUtc);
        Assert.Equal("Run: docker ps --format \"{{.Names}}\"", step.Summary);
        Assert.StartsWith("(subagent) Read", Assert.Single(ClaudeStreamParser.Parse(sidechain.ToJsonString(), null, Now).Activities).Summary,
            StringComparison.Ordinal);
        Assert.True(snapshot.IsJson);
        Assert.Empty(snapshot.Activities);
    }

    // ---------- Store ----------

    [Fact]
    public void Store_ShowsACommandAsRunningUntilItsResult_ThenThinkingFromThatMoment()
    {
        var store = new InMemoryAgentProgressStore(new FixedTime(Now));
        using var session = store.Begin(new AgentProgressStart(RunId, "qa", WorkflowStage.QaTesting, 1));
        session.Report(new AgentActivity(Now.AddSeconds(1), AgentActivityKind.Started, "Session started"));
        session.Report(new AgentActivity(Now.AddSeconds(9), AgentActivityKind.Tool, "Run: dotnet test", "Bash", ToolUseId: "t1", Key: "tool:t1"));
        session.Report(new AgentActivity(Now.AddSeconds(10), AgentActivityKind.Tool, "Run: git archive", "Bash", ToolUseId: "t2", Key: "tool:t2"));

        var both = Assert.Single(store.ForRun(RunId));
        Assert.Equal(["Run: dotnet test", "Run: git archive"], both.Running.Select(r => r.Summary));
        Assert.Equal(Now.AddSeconds(9), both.Running[0].StartedUtc);

        session.ToolsFinished(["t2"], Now.AddSeconds(11));
        var one = Assert.Single(store.ForRun(RunId));
        Assert.Equal("t1", Assert.Single(one.Running).ToolUseId);

        session.ToolsFinished(["t1"], Now.AddMinutes(5));
        var none = Assert.Single(store.ForRun(RunId));
        Assert.Empty(none.Running);
        Assert.Equal(Now.AddMinutes(5), none.ThinkingSinceUtc);
        Assert.Equal(Now.AddMinutes(5), none.LastActivityUtc); // a result is activity too

        session.Report(new AgentActivity(Now.AddMinutes(6), AgentActivityKind.Tool, "Run: dotnet test --filter Flaky", "Bash", ToolUseId: "t3"));
        session.Complete(true, "done");
        Assert.Empty(Assert.Single(store.ForRun(RunId)).Running); // nothing shows as running once the agent has finished
    }

    [Fact]
    public void Store_KeepsAStepOnce_WhenItArrivesFromTheOutputAndFromTheSessionLog()
    {
        var store = new InMemoryAgentProgressStore(new FixedTime(Now));
        var events = 0;
        store.ProgressChanged += (_, _) => events++;
        using var session = store.Begin(new AgentProgressStart(RunId, "developer", WorkflowStage.Developing, 1));
        var fromLog = new AgentActivity(Now.AddSeconds(5), AgentActivityKind.Tool, "Edit a.cs", "Edit", "a.cs", "t1", "tool:t1");
        var fromOutput = fromLog with { AtUtc = Now.AddSeconds(40) }; // the same step, read late from the CLI's output
        var later = new AgentActivity(Now.AddSeconds(20), AgentActivityKind.Message, "Next, the tests.", Key: "text:m2:Next, the tests.");

        session.Report(fromLog);
        session.Report(later);
        session.Report(fromOutput);
        session.ToolsFinished(["t1"], Now.AddSeconds(6));
        session.ToolsFinished(["t1"], Now.AddSeconds(41)); // its result, read a second time
        var before = events;
        session.ToolsFinished(["t1"], Now.AddSeconds(42));

        var snapshot = Assert.Single(store.ForRun(RunId));
        Assert.Equal(1, snapshot.ToolCalls);
        Assert.Equal(2, snapshot.TotalActivities);
        Assert.Equal(Now.AddSeconds(5), snapshot.Recent[0].AtUtc); // the first copy, with the real time, is the one kept
        Assert.Equal(["Edit a.cs", "Next, the tests."], snapshot.Recent.Select(a => a.Summary));
        Assert.Equal(Now.AddSeconds(6), snapshot.ThinkingSinceUtc);
        Assert.Equal(before, events); // a duplicate result does not make every open page render again
    }

    [Fact]
    public void Store_ListsStepsInTimeOrder_WhenTheSessionLogDeliversAnEarlierOneLate()
    {
        var store = new InMemoryAgentProgressStore(new FixedTime(Now));
        using var session = store.Begin(new AgentProgressStart(RunId, "developer", WorkflowStage.Developing, 1));
        session.Report(new AgentActivity(Now.AddSeconds(30), AgentActivityKind.Tool, "second", Key: "b"));
        session.Report(new AgentActivity(Now.AddSeconds(10), AgentActivityKind.Tool, "first", Key: "a"));

        Assert.Equal(["first", "second"], Assert.Single(store.ForRun(RunId)).Recent.Select(a => a.Summary));
    }

    // ---------- Session log tail ----------

    [Fact]
    public async Task SessionLogTail_FindsTheLogOnceTheSessionIdIsKnown_AndHandsOverEachCompleteLineOnce()
    {
        string? id = null;
        var lines = new List<string>();
        string? found = null;
        await using var tail = new ClaudeSessionLogTail(_root.Combine("claude-config", "projects"), () => Volatile.Read(ref id),
            line => { lock (lines) { lines.Add(line); } }, path => found = path, TimeSpan.FromMilliseconds(20));
        tail.Start();

        await Task.Delay(100);
        Directory.CreateDirectory(LogFolder);
        Directory.CreateDirectory(_root.Combine("claude-config", "projects", "another-project"));
        var log = Path.Combine(LogFolder, SessionId + ".jsonl");
        await File.WriteAllTextAsync(log, "{\"n\":1}\n{\"n\":2");    // the second line is still being written
        Volatile.Write(ref id, SessionId);
        await WaitUntilAsync(() => Count(lines) >= 1);
        await File.AppendAllTextAsync(log, "}\n\n{\"n\":3}\n");
        await WaitUntilAsync(() => Count(lines) >= 3);
        await tail.StopAsync();

        Assert.Equal(log, found);
        Assert.Equal(log, tail.Path);
        Assert.Equal(["{\"n\":1}", "{\"n\":2}", "{\"n\":3}"], lines);
    }

    [Fact]
    public async Task SessionLogTail_NeverLooksOutsideTheProjectsFolder_ForAnOddSessionId()
    {
        Directory.CreateDirectory(LogFolder);
        _root.Write("claude-config/secret.jsonl", "{\"n\":1}\n");
        var lines = new List<string>();
        await using var tail = new ClaudeSessionLogTail(_root.Combine("claude-config", "projects"), () => "../secret",
            line => lines.Add(line), pollInterval: TimeSpan.FromMilliseconds(10));
        tail.Start();
        await Task.Delay(150);
        await tail.StopAsync();

        Assert.Null(tail.Path);
        Assert.Empty(lines);
    }

    [Fact]
    public void SessionLogTail_UsesTheConfiguredFolder_ThenTheAgentsClaudeConfigDir_ThenTheUsersHome()
    {
        Assert.Equal(Path.Combine("/cfg", "projects"), ClaudeSessionLogTail.ProjectsDirectoryFor("/cfg", new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = "/env" }));
        Assert.Equal(Path.Combine("/env", "projects"), ClaudeSessionLogTail.ProjectsDirectoryFor(null, new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = "/env" }));
        if (Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is null)
        {
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects"),
                ClaudeSessionLogTail.ProjectsDirectoryFor(null, null));
        }
    }

    // ---------- Runner ----------

    [Fact]
    public async Task Runner_ShowsStepsFromTheSessionLog_WhileTheClisOutputIsHeldBack()
    {
        var store = new InMemoryAgentProgressStore();
        var started = default(DateTime);
        AgentProgressSnapshot? beforeOutput = null;
        var process = new HeldBackOutputRunner(async spec =>
        {
            spec.OnStandardOutputLine!(Init()); // the first line arrives: the session id is known
            started = DateTime.UtcNow.AddMilliseconds(5);

            // The CLI writes its session log as it works, but its output to the factory is held back (a buffered pipe).
            Directory.CreateDirectory(LogFolder);
            var log = Path.Combine(LogFolder, SessionId + ".jsonl");
            await File.WriteAllTextAsync(log,
                ToolUse("toolu_test", "Bash", new JsonObject { ["command"] = "dotnet test --nologo --no-build" }, started) + "\n" +
                ToolUse("toolu_arch", "Bash", new JsonObject { ["command"] = "git archive -o src.tar HEAD" }, started.AddSeconds(1), "msg_1") + "\n" +
                ToolResult("toolu_arch", at: started.AddSeconds(2)) + "\n");
            await WaitUntilAsync(() => store.ForRun(RunId).Single().ToolCalls == 2 && store.ForRun(RunId).Single().Running.Count == 1);
            beforeOutput = store.ForRun(RunId).Single();

            // Later the held-back output arrives in one burst: the same steps, which must not be counted twice.
            spec.OnStandardOutputLine(ToolUse("toolu_test", "Bash", new JsonObject { ["command"] = "dotnet test --nologo --no-build" }));
            spec.OnStandardOutputLine(ToolUse("toolu_arch", "Bash", new JsonObject { ["command"] = "git archive -o src.tar HEAD" }));
            spec.OnStandardOutputLine(ToolResult("toolu_arch"));
            spec.OnStandardOutputLine(ToolResult("toolu_test"));
            return Result();
        });
        var runner = new ClaudeAgentRunner(process, new JsonSchemaArtifactValidator(), _paths, Options.Create(_options), progress: store)
        {
            SessionLogPollInterval = TimeSpan.FromMilliseconds(20),
        };

        var result = await runner.RunAsync(Dev(), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.NotNull(beforeOutput);
        Assert.True(beforeOutput.ReadingSessionLog);
        var running = Assert.Single(beforeOutput.Running);
        Assert.Equal("Run: dotnet test --nologo --no-build", running.Summary);
        Assert.Equal(started, running.StartedUtc); // the session log's own time, not when the factory read it
        Assert.Equal(started.AddSeconds(2), beforeOutput.ThinkingSinceUtc);

        var after = Assert.Single(store.ForRun(RunId));
        Assert.Equal(2, after.ToolCalls);
        Assert.Equal(2, after.Recent.Count(a => a.Kind == AgentActivityKind.Tool));
        Assert.Empty(after.Running);
    }

    [Fact]
    public async Task Runner_WithTheSessionLogOff_StillShowsTheOutputsSteps_AndDoesNotLookForALog()
    {
        _options.Claude.ReadSessionLog = false;
        var store = new InMemoryAgentProgressStore();
        var process = new HeldBackOutputRunner(spec =>
        {
            spec.OnStandardOutputLine!(Init());
            spec.OnStandardOutputLine(ToolUse("toolu_1", "Bash", new JsonObject { ["command"] = "dotnet build" }));
            return Task.FromResult(Result());
        });
        var runner = new ClaudeAgentRunner(process, new JsonSchemaArtifactValidator(), _paths, Options.Create(_options), progress: store);

        var result = await runner.RunAsync(Dev(), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        var snapshot = Assert.Single(store.ForRun(RunId));
        Assert.False(snapshot.ReadingSessionLog);
        Assert.Equal(1, snapshot.ToolCalls);
    }

    // ---------- Git ----------

    [Fact]
    public async Task Git_SharesOneReadBetweenCallers_AndOneCallerLeavingDoesNotStopIt()
    {
        var git = new SlowGit(TimeSpan.FromMilliseconds(300));
        var changes = new GitWorkingTreeChanges(git, Options.Create(new FactoryOptions()));
        using var leaving = new CancellationTokenSource();

        var first = changes.ReadAsync("/repo", "abc123", [], leaving.Token);
        var second = changes.ReadAsync("/repo", "abc123", [], default);
        await leaving.CancelAsync();
        var report = await second;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.True(report.Available, report.Error);
        Assert.Equal("feat/FEAT-001", report.Branch);
        Assert.Equal(["src/a.cs"], report.Files.Select(f => f.Path));
        Assert.Equal(2, git.Calls); // status (with the branch) and one diff, for both callers together

        await changes.ReadAsync("/repo", "abc123", [], default); // within the cache time: no new git calls
        Assert.Equal(2, git.Calls);
    }

    [Fact]
    public async Task Git_ThatTimesOut_SaysSoInsteadOfShowingAnEmptyList()
    {
        var git = new SlowGit(TimeSpan.Zero) { TimeOut = true };
        var report = await new GitWorkingTreeChanges(git, Options.Create(new FactoryOptions())).ReadAsync("/repo", "abc123", [], default);

        Assert.False(report.Available);
        Assert.Contains("took longer than", report.Error, StringComparison.Ordinal);
    }

    private static int Count(List<string> lines)
    {
        lock (lines)
        {
            return lines.Count;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        Assert.True(condition(), "timed out waiting");
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc);
    }

    /// <summary>Calls the spec's line callback itself (as the CLI's output would arrive), then returns the result line as kept output.</summary>
    private sealed class HeldBackOutputRunner(Func<ProcessSpec, Task<string>> script) : IProcessRunner
    {
        public async Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
        {
            var result = await script(spec);
            return new ProcessResult(0, result + "\n", "", TimeSpan.FromSeconds(1), false);
        }
    }

    private sealed class SlowGit(TimeSpan delay) : IProcessRunner
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);
        public bool TimeOut { get; init; }

        public async Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            await Task.Delay(delay, cancellationToken);
            if (TimeOut)
            {
                return new ProcessResult(-1, "", "", TimeSpan.FromSeconds(15), true);
            }

            return spec.Arguments[0] switch
            {
                "status" => new ProcessResult(0, "## feat/FEAT-001...origin/feat/FEAT-001\0", "", delay, false),
                "diff" => new ProcessResult(0, ":100644 100644 aaa 000 M\0src/a.cs\0" + "2\t1\tsrc/a.cs\0", "", delay, false),
                _ => new ProcessResult(1, "", "unexpected", delay, false),
            };
        }
    }
}
