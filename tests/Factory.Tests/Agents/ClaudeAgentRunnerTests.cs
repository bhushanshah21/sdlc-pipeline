using System.Text.Json.Nodes;
using Factory.Contracts.Artifacts;
using Factory.Contracts.Validation;
using Factory.Contracts.Workflow;
using Factory.Orchestrator.Agents;
using Factory.Orchestrator.Configuration;
using Factory.Tests.Infrastructure;
using Microsoft.Extensions.Options;

namespace Factory.Tests.Agents;

public sealed class ClaudeAgentRunnerTests : IDisposable
{
    private static readonly Guid RunId = Guid.Parse("0b6f1b9e-1111-4c2d-8e3f-123456789abc");
    private readonly TempDirectory _root = new();
    private readonly FakeProcessRunner _process = new();
    private readonly FactoryOptions _options = new();
    private readonly FactoryPaths _paths;

    public ClaudeAgentRunnerTests()
    {
        _paths = new FactoryPaths(_root.Path, _options);
        _root.Write(".claude/agents/intake.md", "---\nname: intake\n---\n");
    }

    public void Dispose() => _root.Dispose();

    private ClaudeAgentRunner Runner() =>
        new(_process, new JsonSchemaArtifactValidator(), _paths, Options.Create(_options));

    private static AgentInvocation Invocation(string agent = "intake") =>
        new(RunId, "FEAT-001", WorkflowStage.Intake, agent, ArtifactKind.Intake, "Classify FEAT-001");

    private static string IntakeJson() => FactoryJson.Serialize(SampleArtifacts.Intake(RunId, "FEAT-001"));

    private static string Envelope(string? structured = null, string? result = null, bool isError = false, long input = 1200, long output = 300) =>
        new JsonObject
        {
            ["type"] = "result",
            ["subtype"] = isError ? "error_during_execution" : "success",
            ["is_error"] = isError,
            ["duration_ms"] = 4321,
            ["session_id"] = "sess-123",
            ["total_cost_usd"] = 0.0123,
            ["result"] = result ?? "",
            ["structured_output"] = structured is null ? null : JsonNode.Parse(structured),
            ["usage"] = new JsonObject
            {
                ["input_tokens"] = input,
                ["output_tokens"] = output,
                ["cache_read_input_tokens"] = 50,
                ["cache_creation_input_tokens"] = 5,
            },
        }.ToJsonString();

    [Fact]
    public void BuildArguments_UsesPrintModeAgentJsonOutputAndInlineSchema()
    {
        _options.Claude.Model = "custom-model";
        _options.Claude.MaxTurns = 12;
        _options.Claude.ExtraArguments = ["--verbose"];

        var args = ClaudeAgentRunner.BuildArguments("planner", "{\"type\":\"object\"}", _paths, _options.Claude);

        Assert.Equal(
            ["-p", "--agent", "planner", "--output-format", "stream-json", "--verbose", "--json-schema", "{\"type\":\"object\"}",
             "--add-dir", _paths.RepositoryRoot, "--model", "custom-model", "--max-turns", "12", "--verbose"],
            args);
    }

    [Fact]
    public void BuildArguments_WithLiveProgressOff_UsesTheSingleJsonResult()
    {
        _options.Claude.LiveProgress = false;

        var args = ClaudeAgentRunner.BuildArguments("planner", "{}", _paths, _options.Claude);

        Assert.Equal(["-p", "--agent", "planner", "--output-format", "json", "--json-schema", "{}"], args.Take(7));
        Assert.DoesNotContain("--verbose", args);
    }

    [Fact]
    public void BuildArguments_AppliesPerAgentPermissionModeAllowedToolsAndTurns()
    {
        _options.Claude.PermissionMode = "default";
        _options.Claude.MaxTurns = 12;
        _options.Claude.Agents["developer"] = new AgentCliOptions
        {
            PermissionMode = "acceptEdits",
            AllowedTools = ["Bash(dotnet:*)", "Bash(git:*)"],
            MaxTurns = 80,
        };

        var dev = ClaudeAgentRunner.BuildArguments("developer", "{}", _paths, _options.Claude);
        var planner = ClaudeAgentRunner.BuildArguments("planner", "{}", _paths, _options.Claude);

        Assert.Equal(["--permission-mode", "acceptEdits", "--allowedTools", "Bash(dotnet:*)", "Bash(git:*)", "--max-turns", "80"], dev.Skip(10));
        Assert.Equal(["--permission-mode", "default", "--max-turns", "12"], planner.Skip(10));
    }

    [Fact]
    public async Task RunAsync_RunsInWorkspace_SendsPromptOnStdin_AndReturnsValidatedStructuredOutput()
    {
        _process.Responses.Enqueue(new ProcessResult(0, Envelope(structured: IntakeJson()), "", TimeSpan.FromSeconds(4), false));

        var result = await Runner().RunAsync(Invocation(), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(AgentFailureKind.None, result.FailureKind);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(IntakeJson()), JsonNode.Parse(result.OutputJson!)));
        Assert.Equal(1200, result.Usage.InputTokens);
        Assert.Equal(300, result.Usage.OutputTokens);
        Assert.Equal(50, result.Usage.CacheReadTokens);
        Assert.Equal(0.0123m, result.Usage.CostUsd);
        Assert.Equal("sess-123", result.SessionId);

        var spec = Assert.Single(_process.Calls);
        Assert.Equal("claude", spec.FileName);
        Assert.Equal(_paths.WorkspaceDirectory, spec.WorkingDirectory);
        Assert.Equal("Classify FEAT-001", spec.StandardInput);
        Assert.Equal(ClaudeCliSchema.ToCliSchema(SchemaCatalog.GetSchemaText(ArtifactKind.Intake)), spec.Arguments[spec.Arguments.ToList().IndexOf("--json-schema") + 1]);
    }

    [Fact]
    public async Task RunAsync_PassesTheSchemaWithoutTheDraft202012Declaration()
    {
        // The Claude CLI rejects "$schema": ".../draft/2020-12/schema" with
        // "no schema with key or ref", so the runner must never pass it on.
        _process.Responses.Enqueue(new ProcessResult(0, Envelope(structured: IntakeJson()), "", TimeSpan.FromSeconds(1), false));

        await Runner().RunAsync(Invocation(), CancellationToken.None);

        var spec = Assert.Single(_process.Calls);
        var schemaArg = spec.Arguments[spec.Arguments.ToList().IndexOf("--json-schema") + 1];
        Assert.DoesNotContain("$schema", schemaArg, StringComparison.Ordinal);
        Assert.Equal("object", (string?)JsonNode.Parse(schemaArg)!["type"]);
    }

    [Fact]
    public async Task RunAsync_FailsWithoutStartingTheCli_WhenTheSchemaUsesAKeywordTheCliCannotApply()
    {
        var validator = new JsonSchemaArtifactValidator(_ => """{ "type": "array", "prefixItems": [ { "type": "string" } ] }""");
        var runner = new ClaudeAgentRunner(_process, validator, _paths, Options.Create(_options));

        var result = await runner.RunAsync(Invocation(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(AgentFailureKind.ProcessFailed, result.FailureKind);
        Assert.Contains("prefixItems", result.Error, StringComparison.Ordinal);
        Assert.Empty(_process.Calls);
    }

    [Fact]
    public async Task RunAsync_FallsBackToJsonInsideTheResultText()
    {
        var text = "Here is the artifact:\n```json\n" + IntakeJson() + "\n```";
        _process.Responses.Enqueue(new ProcessResult(0, Envelope(result: text), "", TimeSpan.FromSeconds(1), false));

        var result = await Runner().RunAsync(Invocation(), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
    }

    [Fact]
    public async Task RunAsync_RetriesOnceWithValidationErrors_WhenOutputBreaksTheSchema()
    {
        var bad = JsonNode.Parse(IntakeJson())!.AsObject();
        bad.Remove("summary");
        _process.Responses.Enqueue(new ProcessResult(0, Envelope(structured: bad.ToJsonString(), input: 1000, output: 100), "", TimeSpan.FromSeconds(1), false));
        _process.Responses.Enqueue(new ProcessResult(0, Envelope(structured: IntakeJson(), input: 500, output: 50), "", TimeSpan.FromSeconds(1), false));

        var result = await Runner().RunAsync(Invocation(), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(1500, result.Usage.InputTokens);
        Assert.Equal(150, result.Usage.OutputTokens);
        Assert.Contains("did not match the required JSON Schema", _process.Calls[1].StandardInput, StringComparison.Ordinal);
        Assert.Contains("summary", _process.Calls[1].StandardInput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ReportsSchemaViolation_WhenRetriesAreExhausted()
    {
        var bad = JsonNode.Parse(IntakeJson())!.AsObject();
        bad["itemType"] = "Epic";
        for (var i = 0; i < 2; i++)
        {
            _process.Responses.Enqueue(new ProcessResult(0, Envelope(structured: bad.ToJsonString()), "", TimeSpan.FromSeconds(1), false));
        }

        var result = await Runner().RunAsync(Invocation(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(AgentFailureKind.SchemaViolation, result.FailureKind);
        Assert.NotEmpty(result.ValidationErrors);
        Assert.Equal(2, _process.Calls.Count);
    }

    [Fact]
    public async Task RunAsync_ReportsCliErrors()
    {
        _process.Responses.Enqueue(new ProcessResult(1, Envelope(result: "Credit balance too low", isError: true), "", TimeSpan.FromSeconds(1), false));

        var result = await Runner().RunAsync(Invocation(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(AgentFailureKind.ProcessFailed, result.FailureKind);
        Assert.Contains("Credit balance too low", result.Error, StringComparison.Ordinal);
        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public async Task RunAsync_ReportsNonJsonOutput()
    {
        _process.Responses.Enqueue(new ProcessResult(2, "segfault", "error: unknown option --agent", TimeSpan.FromSeconds(1), false));

        var result = await Runner().RunAsync(Invocation(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("unknown option --agent", result.Error, StringComparison.Ordinal);
        Assert.Contains("segfault", result.RawOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ReportsTimeouts()
    {
        _process.Responses.Enqueue(new ProcessResult(-1, "", "", TimeSpan.FromSeconds(900), TimedOut: true));

        var result = await Runner().RunAsync(Invocation(), CancellationToken.None);

        Assert.Equal(AgentFailureKind.TimedOut, result.FailureKind);
    }

    [Fact]
    public async Task RunAsync_WithoutAnAgentDefinition_FailsWithoutStartingTheCli()
    {
        var result = await Runner().RunAsync(Invocation("developer"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(AgentFailureKind.AgentNotDefined, result.FailureKind);
        Assert.Contains(".claude/agents/developer.md", result.Error, StringComparison.Ordinal);
        Assert.Empty(_process.Calls);
    }

    [Fact]
    public void Envelope_ParsesStreamJsonArrays()
    {
        var stream = $"[{{\"type\":\"system\"}},{Envelope(structured: IntakeJson())}]";

        Assert.True(ClaudeCliEnvelope.TryParse(stream, out var envelope, out _));
        Assert.NotNull(envelope!.ExtractArtifactJson());
        Assert.Equal(4321, envelope.DurationMs);
    }

    [Fact]
    public async Task ProcessRunner_RunsARealProcess_WithStdinAndArgumentList()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Uses /bin/sh; the CLI path is covered by the fake above.
        }

        var result = await new ProcessRunner().RunAsync(
            new ProcessSpec("/bin/sh", ["-c", "cat; echo \"$0\"", "arg with spaces"], _root.Path, "from-stdin\n", TimeSpan.FromSeconds(10)),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("from-stdin", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("arg with spaces", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProcessRunner_KillsProcessesThatTimeOut()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var result = await new ProcessRunner().RunAsync(
            new ProcessSpec("/bin/sh", ["-c", "sleep 30"], _root.Path, null, TimeSpan.FromMilliseconds(300)),
            CancellationToken.None);

        Assert.True(result.TimedOut);
    }

    private sealed class FakeProcessRunner : IProcessRunner
    {
        public Queue<ProcessResult> Responses { get; } = new();
        public List<ProcessSpec> Calls { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken cancellationToken)
        {
            Calls.Add(spec);
            return Task.FromResult(Responses.Dequeue());
        }
    }
}
