using System.Diagnostics;
using System.Globalization;
using System.Text;
using Factory.Contracts.Validation;
using Factory.Orchestrator.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Factory.Orchestrator.Agents;

/// <summary>
/// Runs <c>claude -p --agent &lt;name&gt; --output-format stream-json --verbose --json-schema &lt;schema&gt;</c> in the project
/// repository (the schema is the CLI copy from <see cref="ClaudeCliSchema"/>), sends the prompt on stdin, validates the
/// returned artifact against the JSON Schema and records duration and token metrics. When the output breaks the schema,
/// the agent is re-prompted with the validation errors up to <see cref="ClaudeOptions.SchemaRetryCount"/> times.
/// <para>Each stream line is summarised into <see cref="IAgentProgressStore"/> as it arrives, so the run page can show
/// the agent's steps while it works; only the final result line is kept for parsing. With
/// <see cref="ClaudeOptions.LiveProgress"/> off it uses <c>--output-format json</c> as before.</para>
/// </summary>
public sealed partial class ClaudeAgentRunner : IAgentRunner
{
    private const int MaxRawOutputChars = 20_000;

    private readonly IProcessRunner _processRunner;
    private readonly IArtifactSchemaValidator _validator;
    private readonly FactoryPaths _paths;
    private readonly ClaudeOptions _options;
    private readonly ILogger<ClaudeAgentRunner> _logger;
    private readonly IAgentProgressStore _progress;
    private readonly IWorkingTreeChanges? _workingTree;
    private readonly TimeProvider _time;

    public ClaudeAgentRunner(
        IProcessRunner processRunner,
        IArtifactSchemaValidator validator,
        FactoryPaths paths,
        IOptions<FactoryOptions> options,
        ILogger<ClaudeAgentRunner>? logger = null,
        IAgentProgressStore? progress = null,
        IWorkingTreeChanges? workingTree = null,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _processRunner = processRunner;
        _validator = validator;
        _paths = paths;
        _options = options.Value.Claude;
        _logger = logger ?? NullLogger<ClaudeAgentRunner>.Instance;
        _progress = progress ?? NullAgentProgressStore.Instance;
        _workingTree = workingTree;
        _time = time ?? TimeProvider.System;
    }

    public async Task<AgentRunResult> RunAsync(AgentInvocation invocation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var paths = invocation.Paths ?? _paths;

        var agentFile = Path.Combine(paths.AgentsDirectory, invocation.AgentName + ".md");
        if (!File.Exists(agentFile))
        {
            return new AgentRunResult
            {
                Succeeded = false,
                FailureKind = AgentFailureKind.AgentNotDefined,
                Error = $"Agent '{invocation.AgentName}' is not defined. Add {paths.Relative(agentFile)} " +
                        (paths.IsProjectRepository ? "(install or upgrade the factory files on the project's page) " : "") +
                        "and resume the run from this stage.",
            };
        }

        Directory.CreateDirectory(paths.WorkspaceDirectory);
        string schemaText;
        try
        {
            // The CLI only accepts draft-07 style schemas; see ClaudeCliSchema for what changes.
            schemaText = ClaudeCliSchema.ToCliSchema(_validator.GetSchemaText(invocation.OutputKind));
        }
        catch (InvalidOperationException ex)
        {
            return Fail(AgentFailureKind.ProcessFailed,
                $"The {invocation.OutputKind} schema cannot be passed to the Claude CLI: {ex.Message}",
                TimeSpan.Zero, AgentUsage.None, 0, null, null);
        }

        var arguments = BuildArguments(invocation.AgentName, schemaText, paths, _options);

        // The commit the agent starts on, so the run page can ask git what changed since (committed or not).
        var (baseline, dirty) = _workingTree is null
            ? (null, [])
            : await _workingTree.CaptureBaselineAsync(paths.WorkspaceDirectory, cancellationToken).ConfigureAwait(false);
        using var session = _progress.Begin(new AgentProgressStart(invocation.RunId, invocation.AgentName, invocation.Stage, invocation.Attempt,
            paths.WorkspaceDirectory, baseline, dirty));

        AgentRunResult outcome;
        try
        {
            outcome = await RunAttemptsAsync(invocation, paths, arguments, session, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped from the dashboard (or the factory is shutting down): ProcessRunner has ended the CLI's process tree.
            session.Complete(false, "Stopped before it finished; the agent and its child processes were ended.");
            throw;
        }

        session.Complete(outcome.Succeeded, outcome.Succeeded
            ? $"Returned a valid {invocation.OutputKind} after {outcome.Duration.TotalSeconds:0}s"
            : FirstLine(outcome.Error));
        return outcome;
    }

    private async Task<AgentRunResult> RunAttemptsAsync(AgentInvocation invocation, FactoryPaths paths, IReadOnlyList<string> arguments,
        IAgentProgressSession session, CancellationToken cancellationToken)
    {
        var maxAttempts = 1 + Math.Max(0, _options.SchemaRetryCount);

        var total = Stopwatch.StartNew();
        var usage = AgentUsage.None;
        var prompt = invocation.Prompt;
        AgentRunResult? last = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            LogStarting(_logger, invocation.AgentName, invocation.RunId, attempt);
            if (attempt > 1 && last is not null)
            {
                session.Report(new AgentActivity(Now, AgentActivityKind.Retry,
                    $"The output did not match the {invocation.OutputKind} schema ({last.ValidationErrors.Count} error(s)); asking again"));
            }

            var stream = new StreamState();
            var spec = new ProcessSpec(
                _options.ExecutablePath,
                arguments,
                paths.WorkspaceDirectory,
                prompt,
                TimeSpan.FromSeconds(Math.Max(1, TimeoutFor(invocation.AgentName))))
            {
                OnStandardOutputLine = _options.LiveProgress ? line => OnStreamLine(line, paths.WorkspaceDirectory, session, stream) : null,
            };

            ProcessResult process;
            try
            {
                process = await _processRunner.RunAsync(spec, cancellationToken).ConfigureAwait(false);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return Fail(AgentFailureKind.ProcessFailed,
                    $"Could not start '{_options.ExecutablePath}'. Is the Claude Code CLI installed and on PATH? {ex.Message}",
                    total.Elapsed, usage, attempt, null, null);
            }

            var raw = Truncate(process.StandardOutput + (process.StandardError.Length > 0 ? "\n--- stderr ---\n" + process.StandardError : ""));

            if (process.TimedOut)
            {
                var lastStep = stream.LastStep is null ? "" : $" Last step: {stream.LastStep}";
                return Fail(AgentFailureKind.TimedOut, $"Agent '{invocation.AgentName}' timed out after {TimeoutFor(invocation.AgentName)}s.{lastStep}",
                    total.Elapsed, usage, attempt, process.ExitCode, raw);
            }

            if (!ClaudeCliEnvelope.TryParse(process.StandardOutput, out var envelope, out var parseError) || envelope is null)
            {
                var message = process.ExitCode != 0
                    ? $"Claude CLI exited with code {process.ExitCode}: {FirstLine(process.StandardError)}"
                    : parseError ?? "Unreadable CLI output.";
                return Fail(process.ExitCode != 0 ? AgentFailureKind.ProcessFailed : AgentFailureKind.UnreadableOutput,
                    message, total.Elapsed, usage, attempt, process.ExitCode, raw);
            }

            usage = usage.Add(envelope.Usage);

            if (envelope.IsError || process.ExitCode != 0)
            {
                return Fail(AgentFailureKind.ProcessFailed,
                    $"Agent '{invocation.AgentName}' reported an error ({envelope.Subtype ?? "error"}): {FirstLine(envelope.ResultText ?? process.StandardError)}",
                    total.Elapsed, usage, attempt, process.ExitCode, raw, envelope.SessionId);
            }

            // Structured output from the result line first, then the StructuredOutput tool call seen in the stream, then the text.
            var json = envelope.StructuredJson ?? stream.StructuredOutputJson ?? envelope.ExtractArtifactJson();
            var validation = json is null
                ? SchemaValidationResult.Invalid("The agent did not return a JSON object.")
                : _validator.Validate(invocation.OutputKind, json);

            if (validation.IsValid)
            {
                LogSucceeded(_logger, invocation.AgentName, invocation.RunId, total.ElapsedMilliseconds, usage.InputTokens, usage.OutputTokens);
                return new AgentRunResult
                {
                    Succeeded = true,
                    OutputJson = json,
                    Duration = total.Elapsed,
                    Usage = usage,
                    Attempts = attempt,
                    ExitCode = process.ExitCode,
                    SessionId = envelope.SessionId,
                };
            }

            LogSchemaViolation(_logger, invocation.AgentName, invocation.RunId, attempt, validation.Errors.Count);
            last = new AgentRunResult
            {
                Succeeded = false,
                FailureKind = AgentFailureKind.SchemaViolation,
                Error = $"Output of '{invocation.AgentName}' does not match {invocation.OutputKind} schema.",
                ValidationErrors = validation.Errors,
                OutputJson = json,
                Duration = total.Elapsed,
                Usage = usage,
                Attempts = attempt,
                ExitCode = process.ExitCode,
                RawOutput = raw,
                SessionId = envelope.SessionId,
            };

            prompt = BuildRetryPrompt(invocation.Prompt, validation.Errors);
        }

        return last! with { Duration = total.Elapsed, Usage = usage };
    }

    /// <summary>Summarises one stream line into the progress session. Returns whether to keep the line for parsing the result.</summary>
    private bool OnStreamLine(string line, string workingDirectory, IAgentProgressSession session, StreamState stream)
    {
        var parsed = ClaudeStreamParser.Parse(line, workingDirectory, Now);
        if (parsed.Model is not null || parsed.SessionId is not null)
        {
            session.SetSession(parsed.Model, parsed.SessionId);
        }

        if (parsed.Todos is not null)
        {
            session.SetTodos(parsed.Todos);
        }

        if (parsed.StructuredOutputJson is not null)
        {
            stream.StructuredOutputJson = parsed.StructuredOutputJson;
        }

        foreach (var activity in parsed.Activities)
        {
            session.Report(activity);
            stream.LastStep = activity.Summary;
        }

        // Keep the result line (what --output-format json would print) and anything that is not JSON, such as a crash message.
        return !parsed.IsJson || parsed.IsResult;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>Written by the process's output thread, read after it exits.</summary>
    private sealed class StreamState
    {
        public volatile string? StructuredOutputJson;
        public volatile string? LastStep;
    }

    /// <summary>The exact CLI arguments, exposed for tests and for the README.</summary>
    public static IReadOnlyList<string> BuildArguments(string agentName, string schemaText, FactoryPaths paths, ClaudeOptions options)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(options);

        var args = new List<string>
        {
            "-p",
            "--agent", agentName,
        };
        if (options.LiveProgress)
        {
            // stream-json prints every message as it happens; in print mode the CLI refuses it without --verbose.
            args.AddRange(["--output-format", "stream-json", "--verbose"]);
        }
        else
        {
            args.AddRange(["--output-format", "json"]);
        }

        args.AddRange(["--json-schema", schemaText]);

        if (!paths.IsProjectRepository)
        {
            // Legacy layout: the agents run in workspace/ but must read backlog/, .sdlc/ and .claude/ at the repo root.
            args.Add("--add-dir");
            args.Add(paths.RepositoryRoot);
        }
        else if (string.Equals(agentName, AgentCatalog.Qa, StringComparison.Ordinal))
        {
            // A project runs from its own root (it loads its own CLAUDE.md and agents); only QA needs the factory's audit tool.
            args.Add("--add-dir");
            args.Add(Path.GetDirectoryName(paths.AuditToolScript)!);
        }

        if (!string.IsNullOrWhiteSpace(options.Model))
        {
            args.Add("--model");
            args.Add(options.Model);
        }

        options.Agents.TryGetValue(agentName, out var agent);
        var permissionMode = string.IsNullOrWhiteSpace(agent?.PermissionMode) ? options.PermissionMode : agent.PermissionMode;
        if (!string.IsNullOrWhiteSpace(permissionMode))
        {
            args.Add("--permission-mode");
            args.Add(permissionMode);
        }

        if (agent is { AllowedTools.Count: > 0 })
        {
            args.Add("--allowedTools");
            args.AddRange(agent.AllowedTools);
        }

        var maxTurns = agent?.MaxTurns ?? options.MaxTurns;
        if (maxTurns is > 0)
        {
            args.Add("--max-turns");
            args.Add(maxTurns.Value.ToString(CultureInfo.InvariantCulture));
        }

        args.AddRange(options.ExtraArguments);
        return args;
    }

    private int TimeoutFor(string agentName) =>
        _options.Agents.TryGetValue(agentName, out var agent) && agent.TimeoutSeconds is > 0
            ? agent.TimeoutSeconds.Value
            : _options.TimeoutSeconds;

    internal static string BuildRetryPrompt(string originalPrompt, IReadOnlyList<string> errors)
    {
        var sb = new StringBuilder(originalPrompt);
        sb.AppendLine().AppendLine();
        sb.AppendLine("Your previous response did not match the required JSON Schema. Fix these problems and return only the corrected JSON object:");
        foreach (var error in errors.Take(25))
        {
            sb.Append("- ").AppendLine(error);
        }

        return sb.ToString();
    }

    private static AgentRunResult Fail(AgentFailureKind kind, string error, TimeSpan duration, AgentUsage usage, int attempts,
        int? exitCode, string? raw, string? sessionId = null) => new()
    {
        Succeeded = false,
        FailureKind = kind,
        Error = error,
        Duration = duration,
        Usage = usage,
        Attempts = attempts,
        ExitCode = exitCode,
        RawOutput = raw,
        SessionId = sessionId,
    };

    private static string Truncate(string text) =>
        text.Length <= MaxRawOutputChars ? text : text[..MaxRawOutputChars] + "\n...[truncated]";

    private static string FirstLine(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "(no details)" : text.Trim().Split('\n')[0].Trim();

    [LoggerMessage(Level = LogLevel.Information, Message = "Running agent {Agent} for run {RunId} (attempt {Attempt})")]
    private static partial void LogStarting(ILogger logger, string agent, Guid runId, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent {Agent} for run {RunId} succeeded in {ElapsedMs} ms ({InputTokens} in / {OutputTokens} out tokens)")]
    private static partial void LogSucceeded(ILogger logger, string agent, Guid runId, long elapsedMs, long inputTokens, long outputTokens);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent {Agent} for run {RunId} broke the schema on attempt {Attempt} ({ErrorCount} errors)")]
    private static partial void LogSchemaViolation(ILogger logger, string agent, Guid runId, int attempt, int errorCount);
}
