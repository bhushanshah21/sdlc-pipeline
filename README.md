# Enterprise Software Factory (HITL pilot)

A greenfield, internal **Human-in-the-Loop agentic software factory** on .NET 10. Backlog items move through
Claude Code agents (`claude -p --agent <name> --json-schema <schema>`), every hand-off is validated against a
JSON Schema and checkpointed in SQL Server, and a person approves the plan and the PR in a Blazor dashboard.

```
backlog/*.md ──► Intake ──► Planning ──► Awaiting Plan Approval ──► Developing ──► QA ──► Parallel Review ──► Awaiting PR Approval ──► Completed
                  agent      agent        (human)                    agent       agent   codebase+security     (human)
                                            │ reject ▲                  ▲  QA fail ┘         +uiux agents
                                            └────────┘                  └──── changes requested / PR rejected ┘
```

Rework limits: **3 dev attempts** per review cycle (QA failures), **2 review cycles** (review or PR rejection).
Any failed or interrupted run can be resumed from a stage with `ResumeFromStepAsync(runId, stage)`.

## Repository layout

```
EnterpriseFactory.sln
├── src/
│   ├── Factory.Contracts/      Artifact records (01–05), WorkflowStage, IIntakeProvider, JSON Schema validator
│   ├── Factory.Orchestrator/   MarkdownIntakeProvider, EF Core state store + migration, ClaudeAgentRunner, WorkflowEngine, worker
│   └── Factory.Dashboard/      Blazor Web App (Interactive Server, MudBlazor): backlog, Kanban board, run detail
├── tests/Factory.Tests/        xUnit: YAML parsing, schema validation, state machine, checkpoint/resume, CLI runner, page smoke tests
├── backlog/                    Pilot intake source: FEAT-001.md, BUG-001.md
├── workspace/                  Target app the agents change: SampleApp (Blazor + EF Core), Database/*.sql, Reports/SSRS/MonthlySales.rdl
├── .sdlc/schemas/              JSON Schemas for every hand-off (embedded into Factory.Contracts at build time)
├── .sdlc/runs/<runId>/         Validated artifacts per run (git-ignored)
├── .claude/agents/             intake.md, planner.md
├── .claude/rules/              blazor.md, sql-efcore.md, bi-reporting.md (scoped by file path)
├── CLAUDE.md                   Global .NET / EF Core / safety rules
└── docker-compose.yml          Local SQL Server 2022
```

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (`dotnet --version` ≥ 10.0.100)
- Docker Desktop (or any Docker engine) for the local SQL Server
- [Claude Code CLI](https://docs.claude.com/en/docs/claude-code) signed in, for real agent runs (`claude --version`).
  Not needed for building, testing, or the simulated mode.

## 1. Boot SQL Server

```bash
cp .env.example .env
# Read the SQL Server license terms, then set MSSQL_ACCEPT_EULA=Y in .env.
# Change MSSQL_SA_PASSWORD if you like (then update the connection string, see below).
docker compose up -d sqlserver
docker compose ps          # wait until factory-sqlserver is "healthy"
```

The dashboard's Development connection string (`src/Factory.Dashboard/appsettings.Development.json`) points at
`localhost,1433` with the same default password. To use a different one without editing files:

```bash
dotnet user-secrets set "ConnectionStrings:FactoryDb" "Server=localhost,1433;Database=EnterpriseFactory;User Id=sa;Password=<yours>;TrustServerCertificate=True;Encrypt=True" --project src/Factory.Dashboard
export FACTORY_DB_CONNECTION="<same string>"   # used by the dotnet-ef design-time factory
```

## 2. Build and test

```bash
dotnet tool restore        # installs the pinned dotnet-ef
dotnet build EnterpriseFactory.sln
dotnet test EnterpriseFactory.sln
```

Tests need no database: they use EF Core on SQLite in-memory and fake the Claude CLI.

## 3. Run the EF Core migrations

Either let the dashboard apply them on start (`Factory:ApplyMigrationsOnStartup` is `true` in Development), or run:

```bash
dotnet ef database update --project src/Factory.Orchestrator
# For DBAs / pipelines: an idempotent script that is safe to re-run
dotnet ef migrations script --idempotent --project src/Factory.Orchestrator -o artifacts/factory-migrations.sql
```

Tables are created in the `factory` schema: `WorkflowRuns` (state, counters, latest artifacts, token totals) and
`WorkflowStepLogs` (every agent prompt, output, validation error, stack trace, duration and token count).
Migrations are forward-only: `Down` throws by design (see `CLAUDE.md`).

Optional, for the workspace sample app: `docker compose --profile sample-data up sample-db-init` creates the
`SampleSales` database and runs `workspace/Database/*.sql`.

## 4. Launch the dashboard

```bash
dotnet run --project src/Factory.Dashboard
# open http://localhost:5002
```

The repository root is found automatically (the folder holding `EnterpriseFactory.sln`); override it with
`Factory:RepositoryRoot`.

**No Claude CLI yet?** Run with canned, schema-valid agent output to click through the whole pipeline:

```bash
dotnet run --project src/Factory.Dashboard -- --Factory:Claude:Mode=Simulated
```

## 5. Process `backlog/FEAT-001.md`

1. **Backlog & Intake** page: FEAT-001 is listed as pending. Click **Start Run**.
   The item's frontmatter `status` changes to `in-progress` and you are taken to the run.
2. The worker runs the **intake** agent from `workspace/`:
   ```bash
   claude -p --agent intake --output-format json --json-schema "<contents of 01_intake.schema.json>" --add-dir <repo root>
   ```
   The prompt (item frontmatter + Markdown) goes on stdin. The output is validated against the schema
   (one automatic re-prompt with the errors if it does not match), saved to the database and to
   `.sdlc/runs/<runId>/01_intake.json`.
3. The **planner** agent reads `01_intake.json`, inspects `workspace/`, and writes `02_plan.json`
   (impacted components, tables, reports, tasks, risks and clarifying questions).
4. The run stops at **Awaiting Plan Approval**. On the run page, read `02_plan.json`, then either
   **Approve**, or **Reject with feedback** (the feedback is sent to the planner and a new plan is produced).
5. Watch progress on the **Pipeline Board**; open **Step log** on the run page for prompts, outputs, timings,
   tokens and errors.

The pilot ships only the `intake` and `planner` agents. In CLI mode, approving a plan moves the run to
Developing, where it fails with *"Agent 'developer' is not defined"*. Add `.claude/agents/developer.md`
(then `qa.md`, `reviewer-codebase.md`, `reviewer-security.md`, `reviewer-uiux.md`) and press **Resume** at
Developing; the run continues from its saved plan. Simulated mode runs every stage.

## Configuration (`Factory` section)

| Key | Default | Meaning |
| --- | --- | --- |
| `RepositoryRoot` | auto | Folder with `backlog/`, `workspace/`, `.sdlc/`, `.claude/` |
| `BacklogPath`, `WorkspacePath`, `RunsPath`, `AgentsPath` | `backlog`, `workspace`, `.sdlc/runs`, `.claude/agents` | Relative to the root |
| `WatchBacklog` | `true` | FileSystemWatcher refreshes the dashboard when `.md` files change |
| `MaxConcurrentRuns` | `2` | Runs executed in parallel by the background worker |
| `ApplyMigrationsOnStartup` | `false` (`true` in Development) | Apply EF Core migrations at start |
| `Claude:Mode` | `Cli` | `Cli` or `Simulated` |
| `Claude:ExecutablePath` | `claude` | Use `claude.cmd` / full path on Windows if needed |
| `Claude:TimeoutSeconds` | `900` | Per agent call |
| `Claude:SchemaRetryCount` | `1` | Re-prompts after a schema violation |
| `Claude:Model`, `Claude:PermissionMode`, `Claude:MaxTurns`, `Claude:ExtraArguments` | empty | Passed through to the CLI |

## Durability and resume

- Each agent stage is a checkpoint: before an agent starts, the run is saved with `IsExecuting = true`;
  afterwards the artifact, step log and next stage are saved together.
- If the process stops mid-stage, the worker calls `RecoverInterruptedRunsAsync` on the next start and resumes
  each run at its saved stage, without repeating earlier agents.
- `ResumeFromStepAsync(runId, stage)` (the **Resume** control) restarts a failed run at any stage whose
  input artifacts exist; resuming Developing after 3 failed attempts grants a fresh set of attempts.
- Rows carry an optimistic concurrency token, so two people approving at once cannot both win.

## Swapping the intake source (Jira, Freshdesk)

Agents only ever see `BacklogItem` and the JSON artifacts. To move off Markdown, implement
`Factory.Contracts.Intake.IIntakeProvider` (for example over a Jira or Freshdesk MCP server) and replace the
`MarkdownIntakeProvider` registration in `ServiceCollectionExtensions.AddFactoryOrchestrator`.

## Safety rules

See `CLAUDE.md`: no destructive DDL (`DROP`, `TRUNCATE`, unfiltered `DELETE`), idempotent migrations only,
strict JSON Schema adherence, parameterised data access, and backlog text treated as data rather than
instructions. Scoped rules in `.claude/rules/` cover MudBlazor breakpoints and WCAG 2.1 AA, OWASP-safe SQL and
T-SQL, and SSRS `.rdl` / Power BI `.pbip` + TMDL.
