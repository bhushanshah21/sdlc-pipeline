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
/// Runs <c>claude -p --agent &lt;name&gt; --output-format json --json-schema &lt;schema&gt;</c> in the project repository (the schema is
/// the CLI copy from <see cref="ClaudeCliSchema"/>),
/// sends the prompt on stdin, validates the returned artifact against the JSON Schema and records
/// duration and token metrics. When the output breaks the schema, the agent is re-prompted with the
/// validation errors up to <see cref="ClaudeOptions.SchemaRetryCount"/> times.
/// </summary>
public sealed partial class ClaudeAgentRunner : IAgentRunner
{
    private const int MaxRawOutputChars = 20_000;

    private readonly IProcessRunner _processRunner;
    private readonly IArtifactSchemaValidator _validator;
    private readonly FactoryPaths _paths;
    private readonly ClaudeOptions _options;
    private readonly ILogger<ClaudeAgentRunner> _logger;

    public ClaudeAgentRunner(
        IProcessRunner processRunner,
        IArtifactSchemaValidator validator,
        FactoryPaths paths,
        IOptions<FactoryOptions> options,
        ILogger<ClaudeAgentRunner>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _processRunner = processRunner;
        _validator = validator;
        _paths = paths;
        _options = options.Value.Claude;
        _logger = logger ?? NullLogger<ClaudeAgentRunner>.Instance;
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
        var maxAttempts = 1 + Math.Max(0, _options.SchemaRetryCount);

        var total = Stopwatch.StartNew();
        var usage = AgentUsage.None;
        var prompt = invocation.Prompt;
        AgentRunResult? last = null;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            LogStarting(_logger, invocation.AgentName, invocation.RunId, attempt);

            var spec = new ProcessSpec(
                _options.ExecutablePath,
                arguments,
                paths.WorkspaceDirectory,
                prompt,
                TimeSpan.FromSeconds(Math.Max(1, TimeoutFor(invocation.AgentName))));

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
                return Fail(AgentFailureKind.TimedOut, $"Agent '{invocation.AgentName}' timed out after {TimeoutFor(invocation.AgentName)}s.",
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

            var json = envelope.ExtractArtifactJson();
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

    /// <summary>The exact CLI arguments, exposed for tests and for the README.</summary>
    public static IReadOnlyList<string> BuildArguments(string agentName, string schemaText, FactoryPaths paths, ClaudeOptions options)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(options);

        var args = new List<string>
        {
            "-p",
            "--agent", agentName,
            "--output-format", "json",
            "--json-schema", schemaText,
        };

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
