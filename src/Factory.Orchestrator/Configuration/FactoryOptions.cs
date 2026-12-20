namespace Factory.Orchestrator.Configuration;

/// <summary>Bound from the "Factory" configuration section.</summary>
public sealed class FactoryOptions
{
    public const string SectionName = "Factory";

    /// <summary>
    /// Repository root that holds backlog/, workspace/, .sdlc/ and .claude/.
    /// Relative paths resolve against the app's content root. When empty, the root is found by
    /// walking up from the content root until EnterpriseFactory.sln or a .sdlc folder is found.
    /// </summary>
    public string? RepositoryRoot { get; set; }

    public string BacklogPath { get; set; } = "backlog";

    public string WorkspacePath { get; set; } = "workspace";

    public string RunsPath { get; set; } = ".sdlc/runs";

    public string SchemasPath { get; set; } = ".sdlc/schemas";

    public string AgentsPath { get; set; } = ".claude/agents";

    /// <summary>Watch backlog/ with a FileSystemWatcher so the dashboard refreshes on its own.</summary>
    public bool WatchBacklog { get; set; } = true;

    /// <summary>How many runs the background worker executes at the same time.</summary>
    public int MaxConcurrentRuns { get; set; } = 2;

    /// <summary>Apply EF Core migrations when the dashboard starts (handy for local pilots).</summary>
    public bool ApplyMigrationsOnStartup { get; set; }

    public ClaudeOptions Claude { get; set; } = new();
}

public enum AgentRunnerMode
{
    /// <summary>Runs the real Claude Code CLI: claude -p --agent &lt;name&gt; --json-schema &lt;schema&gt;.</summary>
    Cli,

    /// <summary>Returns canned, schema-valid artifacts so the pipeline can be demoed without the CLI.</summary>
    Simulated,
}

public sealed class ClaudeOptions
{
    public AgentRunnerMode Mode { get; set; } = AgentRunnerMode.Cli;

    /// <summary>Path or name of the Claude Code CLI. On Windows this is usually "claude.cmd" or "claude.exe".</summary>
    public string ExecutablePath { get; set; } = "claude";

    public int TimeoutSeconds { get; set; } = 900;

    /// <summary>How many times to re-prompt the agent when its output fails schema validation.</summary>
    public int SchemaRetryCount { get; set; } = 1;

    /// <summary>Optional --model value. Leave empty to use the CLI default.</summary>
    public string? Model { get; set; }

    /// <summary>Optional --permission-mode value, e.g. "acceptEdits" for the developer agent.</summary>
    public string? PermissionMode { get; set; }

    /// <summary>Optional --max-turns value.</summary>
    public int? MaxTurns { get; set; }

    /// <summary>Extra CLI arguments appended verbatim (one item per argument).</summary>
    public List<string> ExtraArguments { get; set; } = [];

    /// <summary>Artificial delay per simulated agent call, so the Kanban board visibly moves.</summary>
    public int SimulatedDelayMilliseconds { get; set; } = 1500;
}
