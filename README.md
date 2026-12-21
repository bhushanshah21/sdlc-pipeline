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

Episodic memory (Step 3): before Intake and Planning the orchestrator recalls the most similar **approved** runs and
the most relevant **lessons learned** from Qdrant (`00_memory_context.json`), and after a person approves or rejects
the PR the **Memory Curator** agent distils the run into `06_curated_memory.json`, which is indexed back into Qdrant.

Rework limits: **3 dev attempts** per review cycle (failed build or tests, schema violation, failed orchestrator
verification, or QA failure, each retried with the error trace), **2 review cycles** (any Critical review finding,
or PR rejection). Any failed or interrupted run can be resumed from a stage with `ResumeFromStepAsync(runId, stage)`.

## Repository layout

```
EnterpriseFactory.sln
├── src/
│   ├── Factory.Contracts/      Artifact records (00–06), WorkflowStage, IIntakeProvider, JSON Schema validator
│   ├── Factory.Orchestrator/   MarkdownIntakeProvider, EF Core state store + migrations, ClaudeAgentRunner, WorkflowEngine, worker,
│   │                           Memory/ (embedders, QdrantMemoryStore, recall, MemoryCurator, curation worker)
│   └── Factory.Dashboard/      Blazor Web App (Interactive Server, MudBlazor): backlog, Kanban board, run detail, memory
├── tests/Factory.Tests/        xUnit: YAML parsing, schemas, state machine, rework caps, review aggregator, CLI runner, pages
├── tools/playwright-audit/     audit.mjs: Desktop/Tablet/Mobile screenshots, overflow and WCAG 2.1 AA (axe-core) checks
├── backlog/                    Pilot intake source: FEAT-001.md, BUG-001.md
├── workspace/                  Target app the agents change: SampleApp (Blazor + EF Core), Database/*.sql, Reports/SSRS/MonthlySales.rdl
├── .sdlc/schemas/              JSON Schemas for every hand-off (embedded into Factory.Contracts at build time)
├── .sdlc/runs/<runId>/         Validated artifacts per run (git-ignored)
├── .claude/agents/             intake, planner, developer, qa, reviewer-codebase, reviewer-security, reviewer-uiux, curator
├── .claude/rules/              blazor.md, sql-efcore.md, bi-reporting.md (scoped by file path)
├── CLAUDE.md                   Global .NET / EF Core / safety rules
└── docker-compose.yml          Local SQL Server 2022 and Qdrant (episodic memory)
```

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (`dotnet --version` ≥ 10.0.100)
- Docker Desktop (or any Docker engine) for the local SQL Server
- [Claude Code CLI](https://docs.claude.com/en/docs/claude-code) signed in, for real agent runs (`claude --version`).
  Not needed for building, testing, or the simulated mode.
- Node.js 20+ and a Playwright Chromium for the QA multi-device audit (real runs only):
  `npm ci --prefix tools/playwright-audit && npx --prefix tools/playwright-audit playwright install chromium`.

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

To check that your installed Claude Code CLI accepts every agent schema (free, no sign-in needed, no model call):

```bash
FACTORY_TEST_CLAUDE_CLI=claude dotnet test --filter "FullyQualifiedName~ClaudeCliSchemaIntegrationTests"
```

On Windows PowerShell: `$env:FACTORY_TEST_CLAUDE_CLI="claude"; dotnet test --filter "FullyQualifiedName~ClaudeCliSchemaIntegrationTests"`.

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
   claude -p --agent intake --output-format json --json-schema "<01_intake.schema.json, minified, without $schema>" --add-dir <repo root>
   ```
   The schemas in `.sdlc/schemas` declare JSON Schema draft 2020-12, which the CLI's own validator does not know
   (it fails with `no schema with key or ref "https://json-schema.org/draft/2020-12/schema"`). The runner therefore
   passes a copy without the `$schema` line (`ClaudeCliSchema`) and still validates the output against the full schema.
   Keep the schemas to keywords draft-07 also understands: `prefixItems`, `unevaluatedProperties`,
   `dependentRequired` and the like are refused with a clear error before the CLI starts.
   The prompt (item frontmatter + Markdown) goes on stdin. The output is validated against the schema
   (one automatic re-prompt with the errors if it does not match), saved to the database and to
   `.sdlc/runs/<runId>/01_intake.json`.
3. The **planner** agent reads `01_intake.json`, inspects `workspace/`, and writes `02_plan.json`
   (impacted components, tables, reports, tasks, risks and clarifying questions).
4. The run stops at **Awaiting Plan Approval**. On the run page, read `02_plan.json`, then either
   **Approve plan**, or **Reject with feedback** (the feedback is sent to the planner and a new plan is produced).
5. Watch progress on the **Pipeline Board**; open **Step log** on the run page for prompts, outputs, timings,
   tokens and errors.
6. After **Approve plan**, the run moves to **Developing** and continues on its own until the PR gate (below).

## 6. Execution, QA, parallel review and rework (Step 2)

```
Developing ──(build/tests fail, bad JSON, verification fails)──► Developing   attempt 2, then 3, then Failed
    │ pass
    ▼
QA Testing ──(tests fail, destructive DDL, app won't start)───► Developing   same 3-attempt budget
    │ pass
    ▼
Parallel Review: reviewer-codebase ┐
                 reviewer-security ├─ Task.WhenAll, same commit SHA + same QA screenshots
                 reviewer-uiux     ┘
    │ merged into 05_combined_review.json
    ├─ any Critical and fewer than 2 rework cycles ──► Developing (rework_instructions.json, cycle + 1, attempts reset)
    ├─ any Critical after 2 rework cycles ───────────► Failed (a person decides)
    ▼ no Critical (Warnings / Suggestions never block)
Awaiting PR Approval ──Approve & Complete PR──► Completed (backlog item marked completed)
```

- **developer** works on `feat/<ticket-id>` inside `workspace/`, implements the approved plan (C#, Blazor with
  MudBlazor breakpoints and ARIA, idempotent EF Core / T-SQL, SSRS `.rdl`, Power BI `.pbip`), runs `dotnet build`
  and `dotnet test`, commits and reports the commit SHA in `03_dev_result.json`. After a failure it gets
  `rework_instructions.json`: the current items to fix plus the cumulative history of every earlier attempt.
- The orchestrator then re-runs `Factory:Verification:Commands` (default `dotnet build`, `dotnet test --no-build`)
  in `workspace/` itself; a failure counts as a failed attempt.
- **qa** runs the tests, scans SQL scripts and migrations for `DROP` / `TRUNCATE` / unfiltered `DELETE`, starts
  the app and runs `tools/playwright-audit/audit.mjs` (Desktop 1440×900, Tablet 768×1024, Mobile 390×844).
  Screenshots and `ui-audit-report.json` land in `.sdlc/runs/<runId>/qa/cycle-<n>-attempt-<n>/`.
- **reviewer-codebase** (.NET idioms, EF Core N+1, SOLID, CLAUDE.md rules), **reviewer-security** (OWASP A01,
  A02, A03, A05, A09) and **reviewer-uiux** (screenshots, responsiveness, touch targets, WCAG 2.1 AA) run in
  parallel. Each finding has a severity (`Critical`, `Warning`, `Suggestion`), file, line and fix instructions.
- The **Run Detail** page shows live counters (Dev attempt X/3, Review cycle Y/2), findings with severity badges
  grouped as Codebase, OWASP Security and UI/UX & ADA, Desktop / Tablet / Mobile screenshot tabs (served only from
  the run's own folder by `/run-files/{runId}/...`, PNG only), the rework history, **Approve & Complete PR** at the
  PR gate and **Resume from &lt;stage&gt;** buttons when a run has failed.

**Simulated mode** (`--Factory:Claude:Mode=Simulated`) clicks through both loops by default
(`Factory:Claude:SimulatedScenario=ReworkLoops`): the first dev attempt fails to build, attempt 2 passes, QA writes
wireframe screenshots for all three devices, review cycle 1 raises one Critical OWASP finding, and cycle 2 reaches
the PR gate. Set `SimulatedScenario=HappyPath` for a straight run.

In CLI mode, `Factory:Claude:Agents:<agent>` sets per-agent `PermissionMode`, `AllowedTools`, `MaxTurns` and
`TimeoutSeconds` (see `appsettings.json`: the developer gets `acceptEdits` and `Bash(dotnet:*)`/`Bash(git:*)`;
reviewers only read-only `git` commands).

> **Branches:** in this pilot `workspace/` lives inside the factory repository, so `feat/<ticket-id>` is a branch
> of this repository and the developer stages only `workspace/` paths. In production, make `workspace/` its own
> repository (or a submodule) so feature branches never touch the factory's code. The agents never push.

## 7. Episodic memory, recall and the Memory Curator (Step 3)

```bash
docker compose up -d qdrant          # REST on 6333, gRPC on 6334, data in the factory-qdrantdata volume
curl http://localhost:6333/collections
```

The orchestrator creates two collections on first use (cosine distance; sized from the embedder):

| Collection | One point per | Vectors | Payload |
| --- | --- | --- | --- |
| `factory_completed_runs` | **approved** run (point id = run id) | `request` (the ticket as asked), `content` (what was built) | title, summary, rationale, plan summary, modified files, architecture patterns, stack tags, approver |
| `factory_lessons_learned` | lesson (deterministic id per curation) | `content` | category (`Owasp`, `Accessibility`, `Sql`, `HumanFeedback`, `Codebase`, `Build`, `Qa`), problem, resolution, recurring, rule ids, PR outcome |

**Pre-flight recall.** Before Intake the orchestrator embeds the backlog item and asks Qdrant for the top 3 similar
completed runs (on their `request` vector) and the top 3 lessons, writes `.sdlc/runs/<runId>/00_memory_context.json`
(schema `00_memory_context.schema.json`) and adds it to the intake prompt. A run scoring **above 0.85** is flagged
`isPotentialDuplicate`; the dashboard shows the warning at the plan gate. Before Planning, recall runs again with the
intake agent's normalised summary (a flagged duplicate stays flagged) and the planner is asked to apply every
relevant lesson. If Qdrant or the embedder is unreachable, the run carries on with `memoryAvailable: false`.

**Post-approval indexing.** *Approve & Complete PR* or *Reject with feedback* at the PR gate queues a curation in
`factory.MemoryCurations` in the same save as the decision (so it survives restarts). The background
`MemoryCurationWorker` runs the `curator` agent (`.claude/agents/curator.md`), validates `06_curated_memory.json`
against `06_curated_memory.schema.json`, embeds it and upserts it:

- **Approved:** one completed-run point plus its lessons.
- **Rejected:** lessons only (the reviewer's feedback is always one); unverified code never becomes a completed-run memory.
- **Rule suggestions** (bullets for `CLAUDE.md` or `.claude/rules/*.md`) go to `factory.RuleSuggestions` as *Pending*.
  Accept or dismiss them on the **Memory & Lessons Learned** page; nothing ever edits those files automatically, so
  add accepted bullets in a normal reviewed change.

A failed curation (e.g. Qdrant was down) shows on the Memory page with a **Retry** button; re-running it overwrites
the same points instead of duplicating them. Plan decisions do not trigger the curator.

**Dashboard.** *Memory & Lessons Learned* (`/memory`) searches both collections, lists curations and the rule
suggestions to review (`?tab=lessons|suggestions|curations`, `?q=...`). Each run's **Memory** tab shows what was
recalled for it and what was curated from it.

**Embeddings.** The default `Local` embedder is a deterministic feature-hashing model (384 dimensions): no network,
no API key, so `dotnet test` and offline pilots work out of the box. For semantic search switch provider; keys come
only from user-secrets or environment variables, never from `appsettings.json`:

```bash
dotnet user-secrets set "Factory:Memory:Embedding:Provider" "Voyage" --project src/Factory.Dashboard   # or OpenAI, Ollama
dotnet user-secrets set "Factory:Memory:Embedding:ApiKey" "<key>" --project src/Factory.Dashboard      # not needed for Ollama
```

Changing the embedding model changes the vector size, so also point `Factory:Memory:Qdrant:*Collection` at new
collection names (the store refuses to mix sizes and says so). Offline without Docker, set `Factory:Memory:Store=InMemory`
(optionally `Factory:Memory:InMemoryFilePath=.sdlc/memory/local-memory.json` to keep it across restarts).

A real round trip test is opt-in: `FACTORY_TEST_QDRANT_URL=http://localhost:6333 dotnet test --filter Category=Integration`.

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
| `Claude:Agents:<name>` | see appsettings | Per-agent `PermissionMode`, `AllowedTools`, `MaxTurns`, `TimeoutSeconds` |
| `Claude:SimulatedScenario` | `ReworkLoops` | `ReworkLoops` or `HappyPath` (Simulated mode only) |
| `Verification:Enabled`, `Verification:Commands` | `true`, build + test | Orchestrator re-checks the developer's build in `workspace/` |
| `QaAudit:AppProject`, `QaAudit:AppUrl`, `QaAudit:DefaultRoutes` | `SampleApp/SampleApp.csproj`, `http://127.0.0.1:5243`, `/` | Passed to the QA agent for the audit |
| `Memory:Enabled` | `true` | Pre-flight recall and post-approval curation |
| `Memory:Store` | `Qdrant` | `Qdrant` or `InMemory` (tests, offline demos; `Memory:InMemoryFilePath` persists it) |
| `Memory:Qdrant:Url`, `Memory:Qdrant:ApiKey` | `http://localhost:6333`, none | REST endpoint; the key only via user-secrets/env |
| `Memory:Qdrant:CompletedRunsCollection`, `Memory:Qdrant:LessonsCollection` | `factory_completed_runs`, `factory_lessons_learned` | Collection names |
| `Memory:Embedding:Provider` | `Local` | `Local`, `OpenAI`, `Voyage` or `Ollama` (`Model`, `BaseUrl`, `ApiKey`, `Dimensions`) |
| `Memory:RecallTopRuns`, `Memory:RecallTopLessons` | `3`, `3` | How much recall puts in `00_memory_context.json` |
| `Memory:DuplicateThreshold` | `0.85` | A similar run scoring strictly above this is a potential duplicate |
| `Memory:CurateOnApproval`, `Memory:CurateOnRejection` | `true`, `true` | Which PR decisions run the curator |

## Durability and resume

- Each agent stage is a checkpoint: before an agent starts, the run is saved with `IsExecuting = true`;
  afterwards the artifact, step log and next stage are saved together.
- If the process stops mid-stage, the worker calls `RecoverInterruptedRunsAsync` on the next start and resumes
  each run at its saved stage, without repeating earlier agents.
- `ResumeFromStepAsync(runId, stage)` (the **Resume from &lt;stage&gt;** buttons) restarts a failed run at any stage
  whose input artifacts exist; resuming Developing after 3 failed attempts grants a fresh set of attempts.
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
