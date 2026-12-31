namespace Factory.Orchestrator.Configuration;

/// <summary>Bound from the "Factory" configuration section.</summary>
public sealed class FactoryOptions
{
    public const string SectionName = "Factory";

    /// <summary>
    /// The factory repository root (templates/, tools/, .sdlc/schemas). Projects live in their own repositories, registered
    /// in the dashboard. BacklogPath, WorkspacePath, RunsPath and AgentsPath only apply to runs from before projects existed.
    /// Relative paths resolve against the app's content root. When empty, the root is found by
    /// walking up from the content root until EnterpriseFactory.sln or a .sdlc folder is found.
    /// </summary>
    public string? RepositoryRoot { get; set; }

    public string BacklogPath { get; set; } = "backlog";

    public string WorkspacePath { get; set; } = "workspace";

    public string RunsPath { get; set; } = ".sdlc/runs";

    public string SchemasPath { get; set; } = ".sdlc/schemas";

    public string AgentsPath { get; set; } = ".claude/agents";

    /// <summary>Master copies installed into projects (CLAUDE.md, .claude/agents, .claude/rules), relative to the factory root.</summary>
    public string TemplatesPath { get; set; } = "templates/project";

    /// <summary>Watch backlog/ with a FileSystemWatcher so the dashboard refreshes on its own.</summary>
    public bool WatchBacklog { get; set; } = true;

    /// <summary>How many runs the background worker executes at the same time.</summary>
    public int MaxConcurrentRuns { get; set; } = 2;

    /// <summary>
    /// What happens to runs that were in an agent stage (running or queued) when the factory stopped. False (the default):
    /// they are paused and wait for someone to press Resume. True: they are queued again from their last checkpoint on start.
    /// Runs that a person stopped stay paused either way.
    /// </summary>
    public bool AutoResumeInterruptedRuns { get; set; }

    /// <summary>Apply EF Core migrations when the dashboard starts (handy for local pilots).</summary>
    public bool ApplyMigrationsOnStartup { get; set; }

    public ClaudeOptions Claude { get; set; } = new();

    /// <summary>Orchestrator-side build/test check after the developer reports success.</summary>
    public VerificationOptions Verification { get; set; } = new();

    /// <summary>Settings handed to the QA agent for the Playwright multi-device audit.</summary>
    public QaAuditOptions QaAudit { get; set; } = new();

    /// <summary>Episodic memory: pre-flight recall, the post-approval curator, Qdrant and embeddings.</summary>
    public Memory.MemoryOptions Memory { get; set; } = new();

    /// <summary>Pushing feature branches and opening pull requests in project repositories.</summary>
    public Projects.PullRequestOptions PullRequests { get; set; } = new();

    /// <summary>The Design stage: HTML mockups for UI work, built from each project's design tokens, approved before development.</summary>
    public DesignOptions Design { get; set; } = new();
}

public sealed class DesignOptions
{
    /// <summary>Run the Design stage for UI items. False skips it for every project.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Also design items that are not marked <c>ui: true</c> when their approved plan changes the Blazor layer.
    /// Off by default: only items marked as UI work are designed.
    /// </summary>
    public bool AutoDetectUiWork { get; set; }

    /// <summary>Take Desktop and Mobile screenshots of the mockups with tools/playwright-audit (ignored in Simulated mode).</summary>
    public bool CaptureScreenshots { get; set; } = true;

    /// <summary>Node.js executable that runs the audit tool.</summary>
    public string NodeExecutable { get; set; } = "node";

    public int CaptureTimeoutSeconds { get; set; } = 300;
}

public sealed class VerificationOptions
{
    /// <summary>Re-run the commands below in workspace/ before QA (ignored in Simulated mode).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Each entry is one command line; arguments are split on spaces (no shell).</summary>
    public List<string> Commands { get; set; } = ["dotnet build --nologo", "dotnet test --nologo --no-build"];

    public int TimeoutSeconds { get; set; } = 900;
}

public sealed class QaAuditOptions
{
    /// <summary>Project (relative to the project repository root) the QA agent starts before the audit. A project can override it.</summary>
    public string AppProject { get; set; } = "SampleApp/SampleApp.csproj";

    /// <summary>Loopback URL the app is started on for the audit.</summary>
    public string AppUrl { get; set; } = "http://127.0.0.1:5243";

    /// <summary>Routes audited on every device in addition to the pages the plan touches.</summary>
    public List<string> DefaultRoutes { get; set; } = ["/"];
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

    /// <summary>
    /// Show each agent's steps on the run page while it works: runs the CLI with <c>--output-format stream-json --verbose</c>
    /// and reads it line by line. False goes back to <c>--output-format json</c>, where nothing shows until the agent finishes.
    /// </summary>
    public bool LiveProgress { get; set; } = true;

    /// <summary>
    /// With <see cref="LiveProgress"/>, also follow the CLI's own session log (<c>&lt;config&gt;/projects/*/&lt;session&gt;.jsonl</c>), which
    /// gets each step the moment it happens, with its real time. Steps then show even when the CLI's output reaches the
    /// factory late. Read only.
    /// </summary>
    public bool ReadSessionLog { get; set; } = true;

    /// <summary>The CLI's config folder, when it is not <c>CLAUDE_CONFIG_DIR</c> or <c>~/.claude</c>. Only used to find session logs.</summary>
    public string? ConfigDirectory { get; set; }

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

    /// <summary>What the simulated agents do. ReworkLoops shows a failed build and a Critical review finding.</summary>
    public SimulatedScenario SimulatedScenario { get; set; } = SimulatedScenario.ReworkLoops;

    /// <summary>Per-agent CLI overrides keyed by agent name (developer, qa, reviewer-security...).</summary>
    public Dictionary<string, AgentCliOptions> Agents { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public enum SimulatedScenario
{
    /// <summary>Every stage passes first time.</summary>
    HappyPath,

    /// <summary>Dev attempt 1 fails to build, then review cycle 1 raises one Critical security finding.</summary>
    ReworkLoops,
}

/// <summary>Overrides for one agent. Empty values fall back to the shared Claude settings.</summary>
public sealed class AgentCliOptions
{
    /// <summary>--permission-mode for this agent, e.g. "acceptEdits" for the developer.</summary>
    public string? PermissionMode { get; set; }

    /// <summary>--allowedTools entries, e.g. "Bash(dotnet build:*)".</summary>
    public List<string> AllowedTools { get; set; } = [];

    public int? MaxTurns { get; set; }

    public int? TimeoutSeconds { get; set; }
}
