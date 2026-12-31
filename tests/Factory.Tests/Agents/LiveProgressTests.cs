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
/// Live progress: the CLI's stream-json lines become steps on the run page, the result line is still parsed and
/// schema-validated as before, and git reports what changed since the agent started.
/// Stream lines below follow the shapes the Claude CLI prints (system/init, assistant tool_use, user tool_result, result).
/// </summary>
public sealed class LiveProgressTests : IDisposable
{
    private static readonly Guid RunId = Guid.Parse("4c1d6b2e-2222-4c2d-8e3f-123456789abc");
    private static readonly DateTime Now = new(2026, 12, 29, 7, 0, 0, DateTimeKind.Utc);
    private readonly TempDirectory _root = new();
    private readonly FactoryOptions _options = new();
    private readonly FactoryPaths _paths;

    public LiveProgressTests()
    {
        _paths = new FactoryPaths(_root.Path, _options);
        _options.Claude.ConfigDirectory = _root.Combine("claude-config"); // never this machine's real ~/.claude
        _root.Write(".claude/agents/developer.md", "---\nname: developer\n---\n");
    }

    public void Dispose() => _root.Dispose();

    private string Ws(params string[] parts) => Path.Combine([_paths.WorkspaceDirectory, .. parts]);

    private static string Init() =>
        """{"type":"system","subtype":"init","cwd":"/x","session_id":"sess-9","model":"claude-test","tools":["Read","Edit"]}""";

    private static string ToolUse(string name, JsonObject input, string? parent = null) => new JsonObject
    {
        ["type"] = "assistant",
        ["parent_tool_use_id"] = parent,
        ["message"] = new JsonObject
        {
            ["role"] = "assistant",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = "toolu_" + name, ["name"] = name, ["input"] = input }),
        },
    }.ToJsonString();

    private static string Text(string text) => new JsonObject
    {
        ["type"] = "assistant",
        ["message"] = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) },
    }.ToJsonString();

    private static string ToolError(string message) => new JsonObject
    {
        ["type"] = "user",
        ["message"] = new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = "toolu_Bash", ["is_error"] = true, ["content"] = message }),
        },
    }.ToJsonString();

    private static string Result(string? structured) => new JsonObject
    {
        ["type"] = "result",
        ["subtype"] = "success",
        ["is_error"] = false,
        ["duration_ms"] = 60000,
        ["session_id"] = "sess-9",
        ["total_cost_usd"] = 0.5,
        ["result"] = "",
        ["structured_output"] = structured is null ? null : JsonNode.Parse(structured),
        ["usage"] = new JsonObject { ["input_tokens"] = 9000, ["output_tokens"] = 900 },
    }.ToJsonString();

    private static string DevJson() => FactoryJson.Serialize(SampleArtifacts.DevResult(RunId, 1, "FEAT-001", 0));

    private static AgentInvocation Dev() =>
        new(RunId, "FEAT-001", WorkflowStage.Developing, "developer", ArtifactKind.DevResult, "Implement FEAT-001");

    // ---------- Parser ----------

    [Fact]
    public void Parser_SummarisesToolCalls_WithPathsRelativeToTheWorkingDirectory()
    {
        var file = Ws("SampleApp", "Pages", "Sales.razor");

        var edit = ClaudeStreamParser.Parse(ToolUse("Edit", new JsonObject { ["file_path"] = file, ["old_string"] = "secret-ish", ["new_string"] = "x" }),
            _paths.WorkspaceDirectory, Now);
        var bash = ClaudeStreamParser.Parse(ToolUse("Bash", new JsonObject { ["command"] = "dotnet build --nologo\necho done" }), _paths.WorkspaceDirectory, Now);
        var read = ClaudeStreamParser.Parse(ToolUse("Read", new JsonObject { ["file_path"] = "/elsewhere/notes.md" }), _paths.WorkspaceDirectory, Now);

        var editStep = Assert.Single(edit.Activities);
        Assert.Equal(AgentActivityKind.Tool, editStep.Kind);
        Assert.Equal("Edit SampleApp/Pages/Sales.razor", editStep.Summary);
        Assert.Equal("SampleApp/Pages/Sales.razor", editStep.FilePath);
        Assert.DoesNotContain("secret-ish", editStep.Summary, StringComparison.Ordinal); // tool inputs other than the path are not shown
        Assert.Equal("Run: dotnet build --nologo", Assert.Single(bash.Activities).Summary);
        Assert.Null(bash.Activities[0].FilePath);
        Assert.Equal("Read /elsewhere/notes.md", Assert.Single(read.Activities).Summary);
        Assert.False(edit.IsResult);
        Assert.True(edit.IsJson);
    }

    [Fact]
    public void Parser_ReadsInitTodosStructuredOutputErrorsAndSubagents()
    {
        var init = ClaudeStreamParser.Parse(Init(), null, Now);
        var todos = ClaudeStreamParser.Parse(ToolUse("TodoWrite", new JsonObject
        {
            ["todos"] = new JsonArray(
                new JsonObject { ["content"] = "Add the filter", ["status"] = "completed" },
                new JsonObject { ["content"] = "Write tests", ["status"] = "in_progress" },
                new JsonObject { ["content"] = "Run the build", ["status"] = "pending" }),
        }), null, Now);
        var structured = ClaudeStreamParser.Parse(ToolUse("StructuredOutput", new JsonObject { ["status"] = "Success" }), null, Now);
        var error = ClaudeStreamParser.Parse(ToolError("Exit code 1\nerror CS1002: ; expected"), null, Now);
        var sub = ClaudeStreamParser.Parse(ToolUse("Write", new JsonObject { ["file_path"] = "/tmp/x.cs" }, parent: "toolu_Task"), null, Now);
        var text = ClaudeStreamParser.Parse(Text("I'll start with the data layer.\nThen the page."), null, Now);

        Assert.Equal("claude-test", init.Model);
        Assert.Equal("sess-9", init.SessionId);
        Assert.Equal(AgentActivityKind.Started, Assert.Single(init.Activities).Kind);
        Assert.Equal(3, todos.Todos!.Count);
        Assert.True(todos.Todos[0].IsDone);
        Assert.True(todos.Todos[1].IsInProgress);
        Assert.Equal("Update the to-do list (1 of 3 done)", todos.Activities[0].Summary);
        Assert.Equal("""{"status":"Success"}""", structured.StructuredOutputJson);
        Assert.Equal("Tool error: Exit code 1", Assert.Single(error.Activities).Summary);
        Assert.Equal(AgentActivityKind.ToolFailed, error.Activities[0].Kind);
        Assert.StartsWith("(subagent) Write", Assert.Single(sub.Activities).Summary, StringComparison.Ordinal);
        Assert.Null(sub.Activities[0].FilePath); // a subagent's edits show up through git, not as the agent's own
        Assert.Equal("I'll start with the data layer.", Assert.Single(text.Activities).Summary);
    }

    [Fact]
    public void Parser_KeepsResultAndNonJsonLines_AndClipsLongSummaries()
    {
        Assert.True(ClaudeStreamParser.Parse(Result(null), null, Now).IsResult);
        Assert.False(ClaudeStreamParser.Parse("Error: When using --print, --output-format=stream-json requires --verbose", null, Now).IsJson);
        Assert.False(ClaudeStreamParser.Parse("{not json", null, Now).IsJson);
        Assert.Empty(ClaudeStreamParser.Parse("""{"type":"stream_event","event":{}}""", null, Now).Activities);

        var longCommand = ClaudeStreamParser.Parse(ToolUse("Bash", new JsonObject { ["command"] = new string('x', 1000) }), null, Now);
        Assert.Equal(ClaudeStreamParser.MaxSummaryChars, longCommand.Activities[0].Summary.Length);
    }

    // ---------- Store ----------

    [Fact]
    public void Store_KeepsTheNewestStepsCountsToolCallsAndRemembersEditedFiles()
    {
        var store = new InMemoryAgentProgressStore(new FixedTime(Now));
        var session = store.Begin(new AgentProgressStart(RunId, "developer", WorkflowStage.Developing, 2));

        for (var i = 0; i < InMemoryAgentProgressStore.MaxActivitiesPerSession + 50; i++)
        {
            session.Report(new AgentActivity(Now.AddSeconds(i), AgentActivityKind.Tool, $"Edit f{i % 3}.cs", "Edit", $"f{i % 3}.cs"));
        }

        var snapshot = Assert.Single(store.ForRun(RunId));
        Assert.True(snapshot.IsActive);
        Assert.Equal(InMemoryAgentProgressStore.MaxActivitiesPerSession, snapshot.Recent.Count);
        Assert.Equal(InMemoryAgentProgressStore.MaxActivitiesPerSession + 50, snapshot.TotalActivities);
        Assert.Equal(InMemoryAgentProgressStore.MaxActivitiesPerSession + 50, snapshot.ToolCalls);
        Assert.Equal(["f0.cs", "f1.cs", "f2.cs"], snapshot.FilesEdited);
        Assert.Equal(Now.AddSeconds(249), snapshot.LastActivityUtc);
        Assert.Equal(2, snapshot.Attempt);
    }

    [Fact]
    public void Store_CompletesOnce_ListsActiveSessionsFirst_AndSurvivesAThrowingListener()
    {
        var store = new InMemoryAgentProgressStore();
        var events = 0;
        store.ProgressChanged += (_, _) => throw new InvalidOperationException("a broken tab");
        store.ProgressChanged += (_, id) => { if (id == RunId) { events++; } };

        var first = store.Begin(new AgentProgressStart(RunId, "reviewer-security", WorkflowStage.ParallelReview, 1));
        first.Complete(true, "Returned a valid Review");
        first.Report(new AgentActivity(Now, AgentActivityKind.Tool, "ignored after completion"));
        first.Dispose(); // already completed: stays a success
        using (store.Begin(new AgentProgressStart(RunId, "reviewer-sql", WorkflowStage.ParallelReview, 1)))
        {
            // disposed without Complete: the agent was stopped
        }

        var running = store.Begin(new AgentProgressStart(RunId, "developer", WorkflowStage.Developing, 1));

        var sessions = store.ForRun(RunId);
        Assert.Equal("developer", sessions[0].AgentName);
        Assert.True(sessions[0].IsActive);
        var security = sessions.Single(s => s.AgentName == "reviewer-security");
        Assert.True(security.Succeeded);
        Assert.Equal(AgentActivityKind.Finished, security.Recent[^1].Kind);
        Assert.DoesNotContain(security.Recent, a => a.Summary == "ignored after completion");
        Assert.False(sessions.Single(s => s.AgentName == "reviewer-sql").Succeeded);
        Assert.True(events >= 4);
        Assert.Empty(store.ForRun(Guid.NewGuid()));
        running.Dispose();
    }

    [Fact]
    public void Store_DropsTheOldestFinishedSessions_ButNeverARunningOne()
    {
        var store = new InMemoryAgentProgressStore();
        var running = store.Begin(new AgentProgressStart(RunId, "developer", WorkflowStage.Developing, 1));
        for (var i = 0; i < InMemoryAgentProgressStore.MaxSessionsPerRun + 5; i++)
        {
            store.Begin(new AgentProgressStart(RunId, $"agent-{i}", WorkflowStage.Intake, 1)).Complete(true, "done");
        }

        var sessions = store.ForRun(RunId);
        Assert.Equal(InMemoryAgentProgressStore.MaxSessionsPerRun, sessions.Count);
        Assert.Contains(sessions, s => s.AgentName == "developer" && s.IsActive);
        Assert.DoesNotContain(sessions, s => s.AgentName == "agent-0");
        running.Dispose();
    }

    // ---------- Runner ----------

    [Fact]
    public async Task Runner_StreamsStepsIntoTheStore_WhileStillValidatingTheResultLine()
    {
        var store = new InMemoryAgentProgressStore();
        var tree = new FakeWorkingTree("abc1234567890", ["already-dirty.txt"]);
        var observed = new List<int>();
        var process = new StreamingProcessRunner(
        [
            Init(),
            ToolUse("TodoWrite", new JsonObject { ["todos"] = new JsonArray(new JsonObject { ["content"] = "Build it", ["status"] = "in_progress" }) }),
            ToolUse("Edit", new JsonObject { ["file_path"] = Ws("SampleApp", "Program.cs") }),
            ToolUse("Bash", new JsonObject { ["command"] = "dotnet test" }),
            ToolError("1 test failed"),
            Result(DevJson()),
        ])
        {
            // What the run page would see between lines: steps arrive while the process is still running.
            AfterEachLine = () => observed.Add(store.ForRun(RunId).Single().TotalActivities),
        };
        var runner = new ClaudeAgentRunner(process, new JsonSchemaArtifactValidator(), _paths, Options.Create(_options), progress: store, workingTree: tree);

        var result = await runner.RunAsync(Dev(), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(9000, result.Usage.InputTokens);
        Assert.Equal("sess-9", result.SessionId);
        Assert.Equal([1, 2, 3, 4, 5, 5], observed);

        var snapshot = Assert.Single(store.ForRun(RunId));
        Assert.False(snapshot.IsActive);
        Assert.True(snapshot.Succeeded);
        Assert.Equal("claude-test", snapshot.Model);
        Assert.Equal(["SampleApp/Program.cs"], snapshot.FilesEdited);
        Assert.Equal("Build it", Assert.Single(snapshot.Todos).Content);
        Assert.Equal(3, snapshot.ToolCalls);
        Assert.Contains(snapshot.Recent, a => a.Kind == AgentActivityKind.ToolFailed && a.Summary == "Tool error: 1 test failed");
        Assert.Equal("abc1234567890", snapshot.BaselineCommit);
        Assert.Equal(["already-dirty.txt"], snapshot.DirtyAtStart);
        Assert.Equal(_paths.WorkspaceDirectory, snapshot.WorkingDirectory);
        Assert.Equal([_paths.WorkspaceDirectory], tree.BaselineCalls);

        // Only the result line is held for parsing (the stream itself can run to megabytes).
        var call = Assert.Single(process.Calls);
        Assert.Contains("stream-json", call.Arguments);
        Assert.Contains("--verbose", call.Arguments);
        Assert.Single(process.Kept);
        Assert.Contains("\"type\":\"result\"", process.Kept[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Runner_UsesTheStructuredOutputToolCall_WhenTheResultLineHasNoStructuredOutput()
    {
        var process = new StreamingProcessRunner([Init(), ToolUse("StructuredOutput", JsonNode.Parse(DevJson())!.AsObject()), Result(null)]);
        var runner = new ClaudeAgentRunner(process, new JsonSchemaArtifactValidator(), _paths, Options.Create(_options));

        var result = await runner.RunAsync(Dev(), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(DevJson()), JsonNode.Parse(result.OutputJson!)));
    }

    [Fact]
    public async Task Runner_StillRetriesSchemaViolations_AndShowsTheRetryAsAStep()
    {
        var bad = JsonNode.Parse(DevJson())!.AsObject();
        bad.Remove("status");
        var store = new InMemoryAgentProgressStore();
        var process = new StreamingProcessRunner([Init(), Result(bad.ToJsonString())], [Init(), Result(DevJson())]);
        var runner = new ClaudeAgentRunner(process, new JsonSchemaArtifactValidator(), _paths, Options.Create(_options), progress: store);

        var result = await runner.RunAsync(Dev(), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, result.Attempts);
        Assert.Contains("did not match the required JSON Schema", process.Calls[1].StandardInput, StringComparison.Ordinal);
        var snapshot = Assert.Single(store.ForRun(RunId));
        Assert.Contains(snapshot.Recent, a => a.Kind == AgentActivityKind.Retry);
        Assert.Equal(2, snapshot.Recent.Count(a => a.Kind == AgentActivityKind.Started));
    }

    [Fact]
    public async Task Runner_NamesTheLastStepWhenTheAgentTimesOut()
    {
        var store = new InMemoryAgentProgressStore();
        var process = new StreamingProcessRunner([Init(), ToolUse("Bash", new JsonObject { ["command"] = "dotnet test" })]) { TimedOut = true };
        var runner = new ClaudeAgentRunner(process, new JsonSchemaArtifactValidator(), _paths, Options.Create(_options), progress: store);

        var result = await runner.RunAsync(Dev(), CancellationToken.None);

        Assert.Equal(AgentFailureKind.TimedOut, result.FailureKind);
        Assert.EndsWith("Last step: Run: dotnet test", result.Error, StringComparison.Ordinal);
        var snapshot = Assert.Single(store.ForRun(RunId));
        Assert.False(snapshot.Succeeded);
        Assert.False(snapshot.IsActive);
    }

    [Fact]
    public async Task Runner_WithLiveProgressOff_ReadsTheWholeJsonOutputAsBefore()
    {
        _options.Claude.LiveProgress = false;
        var process = new StreamingProcessRunner([Result(DevJson())]);
        var runner = new ClaudeAgentRunner(process, new JsonSchemaArtifactValidator(), _paths, Options.Create(_options));

        var result = await runner.RunAsync(Dev(), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.Null(Assert.Single(process.Calls).OnStandardOutputLine);
        Assert.Contains("json", process.Calls[0].Arguments);
        Assert.DoesNotContain("stream-json", process.Calls[0].Arguments);
    }

    // ---------- Real processes ----------

    [Fact]
    public async Task ProcessRunner_HandsEachLineToTheCallbackAsItArrives_AndKeepsOnlyTheLinesItReturnsTrueFor()
    {
        var spec = OperatingSystem.IsWindows()
            ? new ProcessSpec("cmd.exe", ["/c", "echo keep-1& echo drop-2& echo keep-3"], _root.Path, null, TimeSpan.FromSeconds(20))
            : new ProcessSpec("/bin/sh", ["-c", "echo keep-1; echo drop-2; echo keep-3"], _root.Path, null, TimeSpan.FromSeconds(20));
        var seen = new List<string>();
        var withCallback = spec with
        {
            OnStandardOutputLine = line =>
            {
                lock (seen)
                {
                    seen.Add(line.Trim());
                }

                if (line.Contains("keep-3", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("a failing callback keeps the line");
                }

                return line.StartsWith("keep", StringComparison.Ordinal);
            },
        };

        var result = await new ProcessRunner().RunAsync(withCallback, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["keep-1", "drop-2", "keep-3"], seen);
        Assert.Contains("keep-1", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("keep-3", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("drop-2", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealProcess_StepsReachTheStoreWhileTheCliIsStillRunning()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // The stand-in CLI is a POSIX shell script; the parsing is covered above on every OS.
        }

        // A stand-in for the Claude CLI: prints two stream lines, pauses like a long build, then prints the result line.
        _root.Write("stream/1.jsonl", Init() + "\n" + ToolUse("Bash", new JsonObject { ["command"] = "dotnet build" }) + "\n");
        _root.Write("stream/2.jsonl", Result(DevJson()) + "\n");
        var cli = _root.Write("fake-claude.sh",
            $"#!/bin/sh\ncat > /dev/null\ncat '{_root.Combine("stream", "1.jsonl")}'\nsleep 2\ncat '{_root.Combine("stream", "2.jsonl")}'\n");
        File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _options.Claude.ExecutablePath = cli;
        var store = new InMemoryAgentProgressStore();
        var runner = new ClaudeAgentRunner(new ProcessRunner(), new JsonSchemaArtifactValidator(), _paths, Options.Create(_options), progress: store);

        var running = runner.RunAsync(Dev(), CancellationToken.None);
        AgentProgressSnapshot? midRun = null;
        for (var i = 0; i < 100 && !running.IsCompleted; i++)
        {
            if (store.ForRun(RunId).FirstOrDefault() is { ToolCalls: 1 } seen)
            {
                midRun = seen;
                break;
            }

            await Task.Delay(50);
        }

        var result = await running;

        Assert.NotNull(midRun);
        Assert.True(midRun.IsActive);
        Assert.Equal("Run: dotnet build", midRun.Recent[^1].Summary);
        Assert.True(result.Succeeded, result.Error);
        Assert.False(store.ForRun(RunId).Single().IsActive);
    }

    [Fact]
    public async Task Git_ReportsCommittedUncommittedNewAndDeletedFilesSinceTheBaseline()
    {
        var git = new ProcessRunner();
        if (!await GitAvailableAsync(git))
        {
            return; // git is not installed on this machine
        }

        using var repo = new TempDirectory();
        await GitAsync(git, repo.Path, "init", "--quiet", "--initial-branch=main");
        repo.Write("keep.txt", "one\ntwo\n");
        repo.Write("edit me.txt", "a\nb\nc\n");
        repo.Write("gone.txt", "bye\n");
        repo.Write("dirty.txt", "x\n");
        await GitAsync(git, repo.Path, "add", ".");
        await GitAsync(git, repo.Path, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "--quiet", "-m", "init");
        await GitAsync(git, repo.Path, "checkout", "--quiet", "-b", "feat/FEAT-001");
        repo.Write("dirty.txt", "x\ny\n"); // uncommitted before the agent starts (an earlier attempt's work)

        var changes = new GitWorkingTreeChanges(git, Options.Create(new FactoryOptions()));
        var (head, dirty) = await changes.CaptureBaselineAsync(repo.Path, default);
        Assert.NotNull(head);
        Assert.Equal(["dirty.txt"], dirty);

        // The agent: commits one change, leaves another uncommitted, adds a new file and deletes one.
        repo.Write("src/Added.cs", "class A {}\n");
        await GitAsync(git, repo.Path, "add", "src/Added.cs");
        await GitAsync(git, repo.Path, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "--quiet", "-m", "add");
        repo.Write("edit me.txt", "a\nB\nc\nd\n");
        File.Delete(repo.Combine("gone.txt"));
        repo.Write("notes/new file.md", "# new\n");

        var report = await changes.ReadAsync(repo.Path, head, dirty, default);

        Assert.True(report.Available, report.Error);
        Assert.Equal("feat/FEAT-001", report.Branch);
        var byPath = report.Files.ToDictionary(f => f.Path);
        Assert.Equal(["edit me.txt", "gone.txt", "notes/new file.md", "src/Added.cs", "dirty.txt"], report.Files.Select(f => f.Path));
        Assert.Equal(new WorkingTreeFile("src/Added.cs", FileChangeKind.Added, 1, 0, false), byPath["src/Added.cs"]);
        Assert.Equal(new WorkingTreeFile("edit me.txt", FileChangeKind.Modified, 2, 1, false), byPath["edit me.txt"]);
        Assert.Equal(FileChangeKind.Deleted, byPath["gone.txt"].Kind);
        Assert.Equal(FileChangeKind.New, byPath["notes/new file.md"].Kind);
        Assert.True(byPath["dirty.txt"].ChangedBeforeAgent);
        Assert.DoesNotContain("keep.txt", byPath.Keys);
    }

    [Fact]
    public async Task Git_OutsideARepository_SaysSoInsteadOfThrowing()
    {
        var git = new ProcessRunner();
        if (!await GitAvailableAsync(git))
        {
            return;
        }

        using var plain = new TempDirectory();
        var changes = new GitWorkingTreeChanges(git, Options.Create(new FactoryOptions()));

        var (head, dirty) = await changes.CaptureBaselineAsync(plain.Path, default);
        var report = await changes.ReadAsync(plain.Path, head, dirty, default);

        Assert.Null(head);
        Assert.Empty(dirty);
        Assert.False(report.Available);
        Assert.False(string.IsNullOrWhiteSpace(report.Error));
    }

    [Fact]
    public async Task Git_WhenGitIsMissing_TheBaselineIsEmptyAndTheReportExplains()
    {
        var options = new FactoryOptions();
        options.PullRequests.GitExecutablePath = Path.Combine(_root.Path, "no-such-git");
        var changes = new GitWorkingTreeChanges(new ProcessRunner(), Options.Create(options));

        var (head, dirty) = await changes.CaptureBaselineAsync(_root.Path, default);
        var report = await changes.ReadAsync(_root.Path, null, [], default);

        Assert.Null(head);
        Assert.Empty(dirty);
        Assert.False(report.Available);
        Assert.StartsWith("Could not run git", report.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Git_ParsesNulSeparatedPorcelainNameStatusAndNumstat()
    {
        var status = GitWorkingTreeChanges.ParseStatus(" M a.cs\0?? new dir/b.md\0R  c.cs\0old c.cs\0 D d.cs\0A  e.cs\0");
        Assert.Equal(
            [("a.cs", FileChangeKind.Modified, false), ("new dir/b.md", FileChangeKind.New, true), ("c.cs", FileChangeKind.Renamed, false),
             ("d.cs", FileChangeKind.Deleted, false), ("e.cs", FileChangeKind.Added, false)],
            status);

        // git diff --raw --numstat -z: the kinds first, then the line counts, in one call.
        var (kinds, counts) = GitWorkingTreeChanges.ParseRawNumstat(
            ":100644 100644 7898192 0000000 M\0a.cs\0:000000 100644 0000000 bca70f3 A\0b c.cs\0:100644 000000 6178079 0000000 D\0d.cs\0" +
            ":100644 100644 bdc955b 0000000 M\0image.png\0" +
            "3\t1\ta.cs\0" + "1\t0\tb c.cs\0" + "0\t1\td.cs\0" + "-\t-\timage.png\0");
        Assert.Equal([(FileChangeKind.Modified, "a.cs"), (FileChangeKind.Added, "b c.cs"), (FileChangeKind.Deleted, "d.cs"), (FileChangeKind.Modified, "image.png")],
            kinds);
        Assert.Equal((3, 1), counts["a.cs"]);
        Assert.Equal((1, 0), counts["b c.cs"]);
        Assert.Equal((null, null), counts["image.png"]);

        // git status -b: the branch line is read for the branch and is not a changed file.
        Assert.Equal("feat/FEAT-001", GitWorkingTreeChanges.ParseBranch("## feat/FEAT-001...origin/feat/FEAT-001 [ahead 2]\0 M a.cs\0"));
        Assert.Equal("main", GitWorkingTreeChanges.ParseBranch("## main\0"));
        Assert.Equal("main", GitWorkingTreeChanges.ParseBranch("## No commits yet on main\0"));
        Assert.Equal("HEAD", GitWorkingTreeChanges.ParseBranch("## HEAD (no branch)\0"));
        Assert.Null(GitWorkingTreeChanges.ParseBranch(" M a.cs\0"));
        Assert.Equal([("a.cs", FileChangeKind.Modified, false)], GitWorkingTreeChanges.ParseStatus("## main\0 M a.cs\0"));
    }

    private static async Task<bool> GitAvailableAsync(ProcessRunner git)
    {
        try
        {
            return (await git.RunAsync(new ProcessSpec("git", ["--version"], Path.GetTempPath(), null, TimeSpan.FromSeconds(20)), default)).ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static async Task GitAsync(ProcessRunner git, string dir, params string[] args)
    {
        var result = await git.RunAsync(new ProcessSpec("git", args, dir, null, TimeSpan.FromSeconds(30)), default);
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', args)}: {result.StandardError}");
    }

    private sealed class FixedTime(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc);
    }

    /// <summary>Plays stream lines through the spec's callback, like <see cref="ProcessRunner"/> does, one script per call.</summary>
    private sealed class StreamingProcessRunner(params string[][] scripts) : IProcessRunner
    {
        private int _call;

        public List<ProcessSpec> Calls { get; } = [];
        public List<string> Kept { get; } = [];
        public Action? AfterEachLine { get; init; }
        public bool TimedOut { get; init; }

        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
        {
            Calls.Add(spec);
            var lines = scripts[_call++];
            var kept = new List<string>();
            foreach (var line in lines)
            {
                if (spec.OnStandardOutputLine is null || spec.OnStandardOutputLine(line))
                {
                    kept.Add(line);
                }

                AfterEachLine?.Invoke();
            }

            Kept.Clear();
            Kept.AddRange(kept);
            var stdout = string.Join("\n", kept);
            return Task.FromResult(TimedOut
                ? new ProcessResult(-1, stdout, "", TimeSpan.FromSeconds(900), true)
                : new ProcessResult(0, stdout, "", TimeSpan.FromSeconds(60), false));
        }
    }

    private sealed class FakeWorkingTree(string head, IReadOnlyCollection<string> dirty) : IWorkingTreeChanges
    {
        public List<string> BaselineCalls { get; } = [];

        public Task<(string? Head, IReadOnlyCollection<string> Dirty)> CaptureBaselineAsync(string workingDirectory, CancellationToken cancellationToken)
        {
            BaselineCalls.Add(workingDirectory);
            return Task.FromResult<(string?, IReadOnlyCollection<string>)>((head, dirty));
        }

        public Task<WorkingTreeReport> ReadAsync(string workingDirectory, string? baselineCommit, IReadOnlyCollection<string> dirtyAtStart,
            CancellationToken cancellationToken) => Task.FromResult(new WorkingTreeReport(true, "feat/x", [], null));
    }
}
