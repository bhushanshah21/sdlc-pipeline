# Enterprise Software Factory (HITL pilot)

A greenfield, internal **Human-in-the-Loop agentic software factory** on .NET 10. Backlog items move through
Claude Code agents (`claude -p --agent <name> --json-schema <schema>`), every hand-off is validated against a
JSON Schema and checkpointed in SQL Server, and a person approves the plan and the PR in a Blazor dashboard.

Since Step 4 this repository is **the factory engine only**. The code the agents build lives in **separate project
repositories** that you register in the dashboard. The factory copies its agents, rules, `CLAUDE.md` template and schemas
into each project with their versions and content hashes (`.factory/manifest.json`), runs the agents with the project
repository as working directory, and opens the pull request in the project's own GitHub repository. Every run records
which factory version and which agent versions built it.

```
<project>/backlog/*.md ──► Intake ──► Planning ──► Awaiting Plan Approval ──► Developing ──► QA ──► Parallel Review ──► Awaiting PR Approval ──► Completed
                  agent      agent        (human)                    agent       agent   codebase+security     (human)
                                            │ reject ▲                  ▲  QA fail ┘         +uiux agents
                                            └────────┘                  └──── changes requested / PR rejected ┘
UI work only (ui: true):  Awaiting Plan Approval ──► Designing ──► Awaiting Design Approval ──► Developing
                                                      agent            (human, reject ▲ redesigns)
```

UI items get a **Design stage** between the plan and the code: the Designer Agent makes clickable HTML mockups built
only from the project's **design tokens** (`design/tokens.json`), and a person approves them before any code is
written. See section 9.

Episodic memory (Step 3): before Intake and Planning the orchestrator recalls the most similar **approved** runs and
the most relevant **lessons learned** from Qdrant (`00_memory_context.json`), and after a person approves or rejects
the PR the **Memory Curator** agent distils the run into `06_curated_memory.json`, which is indexed back into Qdrant.

Rework limits: **3 dev attempts** per review cycle (failed build or tests, schema violation, failed orchestrator
verification, or QA failure, each retried with the error trace), **2 review cycles** (any Critical review finding,
or PR rejection). Any failed or interrupted run can be resumed from a stage with `ResumeFromStepAsync(runId, stage)`.
A run in an agent stage can be **stopped** from its page (or all at once from the pipeline board); it waits, paused,
until someone presses **Resume**. After a restart, runs that were in an agent stage wait for Resume too.

## Repository layout

```
EnterpriseFactory.sln
├── src/
│   ├── Factory.Contracts/      Artifact records (00–06), WorkflowStage, IIntakeProvider, JSON Schema validator
│   ├── Factory.Orchestrator/   Workflow engine, Claude agent runner, EF Core state store + migrations,
│   │                           Memory/ (embedders, Qdrant, recall, curator), Projects/ (registry, per-project paths,
│   │                           manifest, install/upgrade, pull requests), Design/ (tokens, contrast, mockup check)
│   └── Factory.Dashboard/      Blazor Web App (Interactive Server, MudBlazor): projects, backlog, Kanban board, run detail, memory
├── tests/Factory.Tests/        xUnit: no database, Claude CLI, git remote or GitHub needed (SQLite + fakes)
├── templates/project/          MASTER copies installed into projects: CLAUDE.md, .claude/agents/*.md (9 agents),
│                               .claude/rules/*.md, backlog/README.md. Each has a `version:` line.
├── .sdlc/schemas/              JSON Schemas for every hand-off (embedded into Factory.Contracts, copied into projects)
├── examples/SampleSales/       Example project (Blazor + EF Core, T-SQL, SSRS) with FEAT-001 and BUG-001 in its backlog/
├── templates/design/tokens.json  Default design tokens, copied once into a project that has none (the project owns its copy)
├── tools/playwright-audit/     audit.mjs: Desktop/Tablet/Mobile screenshots, overflow and WCAG 2.1 AA (axe-core) checks
│                               (also of static mockups with --serve)
├── tools/Factory.DesignTokens/ check / build / init a project's design tokens (CSS variables, style sheet, contrast)
├── CLAUDE.md                   Rules for working on the factory itself
└── docker-compose.yml          Local SQL Server 2022 and Qdrant (episodic memory)
```

A registered project repository looks like this after **Install factory files**:

```
<project>/
├── CLAUDE.md                   from the factory (imports PROJECT.md)
├── PROJECT.md                  yours: stack, solution file, build notes (never touched by the factory)
├── .claude/agents/*.md         from the factory, versioned; you may edit them (shown as "changed locally")
├── .claude/rules/*.md          from the factory, versioned
├── .sdlc/schemas/*.json        from the factory
├── .sdlc/runs/<runId>/         run artifacts, git-ignored (install adds .sdlc/runs/ to .gitignore)
├── .factory/manifest.json      factory version + every installed file's version and SHA-256 (commit it)
├── backlog/*.md                the project's work items
├── design/tokens.json          yours: colors, fonts, sizes, spacing, radii, shadows, contrast pairs (seeded once)
├── design/tokens.css           generated CSS variables; design/styles.html the color and style sheet
└── … your code …
```

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (`dotnet --version` ≥ 10.0.100)
- Docker Desktop (or any Docker engine) for the local SQL Server
- [Claude Code CLI](https://docs.claude.com/en/docs/claude-code) signed in, for real agent runs (`claude --version`).
  Not needed for building, testing, or the simulated mode.
- Git, and the [GitHub CLI](https://cli.github.com/) signed in with `gh auth login`, for the factory to push feature
  branches and open pull requests in your project repositories. It uses the credentials already on your machine.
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

Optional, for the example project: `docker compose --profile sample-data up sample-db-init` creates the
`SampleSales` database and runs `examples/SampleSales/Database/*.sql`.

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

## 5. Register a project and process FEAT-001

First register a project and install the factory files in it ([section 8](#8-projects-separate-repositories-versioned-agents-and-pull-requests-step-4)).
The example project `examples/SampleSales` has FEAT-001 and BUG-001 in its `backlog/`.


1. **Backlog & Intake** page: pick the project; FEAT-001 is listed as pending. Click **Start Run**.
   The item's frontmatter `status` changes to `in-progress` and you are taken to the run.
2. The worker runs the **intake** agent with the project repository as working directory, so the CLI loads the
   project's own `CLAUDE.md` and `.claude/agents/intake.md`:
   ```bash
   claude -p --agent intake --output-format stream-json --verbose --json-schema "<01_intake.schema.json, minified, without $schema>"
   ```
   The schemas in `.sdlc/schemas` declare JSON Schema draft 2020-12, which the CLI's own validator does not know
   (it fails with `no schema with key or ref "https://json-schema.org/draft/2020-12/schema"`). The runner therefore
   passes a copy without the `$schema` line (`ClaudeCliSchema`) and still validates the output against the full schema.
   Keep the schemas to keywords draft-07 also understands: `prefixItems`, `unevaluatedProperties`,
   `dependentRequired` and the like are refused with a clear error before the CLI starts.
   The prompt (item frontmatter + Markdown) goes on stdin. The output is validated against the schema
   (one automatic re-prompt with the errors if it does not match), saved to the database and to
   `<project>/.sdlc/runs/<runId>/01_intake.json`.
3. The **planner** agent reads `01_intake.json`, inspects the project repository, and writes `02_plan.json`
   (impacted components, tables, reports, tasks, risks and clarifying questions).
4. The run stops at **Awaiting Plan Approval**. On the run page, read `02_plan.json`, then either
   **Approve plan**, or **Reject with feedback** (the feedback is sent to the planner and a new plan is produced).
5. Watch progress on the **Pipeline Board**; open **Step log** on the run page for prompts, outputs, timings,
   tokens and errors. While an agent works, **Live progress** on the run page shows what it is doing (below).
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

- **developer** works on `feat/<ticket-id>` in the project repository, implements the approved plan (C#, Blazor with
  MudBlazor breakpoints and ARIA, idempotent EF Core / T-SQL, SSRS `.rdl`, Power BI `.pbip`), runs `dotnet build`
  and `dotnet test`, commits and reports the commit SHA in `03_dev_result.json`. After a failure it gets
  `rework_instructions.json`: the current items to fix plus the cumulative history of every earlier attempt.
- The orchestrator then re-runs `Factory:Verification:Commands` (default `dotnet build`, `dotnet test --no-build`)
  in the project repository itself (or the project's own build commands); a failure counts as a failed attempt.
- **qa** runs the tests, scans SQL scripts and migrations for `DROP` / `TRUNCATE` / unfiltered `DELETE`, starts
  the app and runs `tools/playwright-audit/audit.mjs` (Desktop 1440×900, Tablet 768×1024, Mobile 390×844).
  Screenshots and `ui-audit-report.json` land in `<project>/.sdlc/runs/<runId>/qa/cycle-<n>-attempt-<n>/`. The audit tool
  stays in the factory; the QA agent gets its folder with `--add-dir`.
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

> **Branches:** `feat/<ticket-id>` is created in the **project's** repository from its default branch. The agents
> never push. When review passes, the orchestrator pushes the branch and opens (or updates) the pull request in the
> project's GitHub repository (see section 8). Nothing is ever merged by the factory.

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

## 8. Projects: separate repositories, versioned agents and pull requests (Step 4)

**Why.** Each project keeps its own code, backlog, run history, branches and pull requests. The factory keeps only the
engine and the master copies of the agents. A project carries its own copy of each agent, pinned to a version, so you
can always tell which agent version built which change, and upgrade a project only when you choose to.

### Set up a new project on Windows (PowerShell)

```powershell
# 1. Create the project repository outside the factory folder (here from the example project).
Copy-Item -Recurse C:\src\sdlc-pipeline\examples\SampleSales C:\src\sample-sales
Set-Location C:\src\sample-sales
git init -b main
git add .
git commit -m "Initial commit"

# 2. Create the GitHub repository and push main (or add an existing remote with: git remote add origin <url>).
gh auth login                      # once per machine; the factory uses these credentials for pushes and PRs
gh repo create <you>/sample-sales --private --source . --push

# 3. Start the factory dashboard (SQL Server must be running, see section 1).
Set-Location C:\src\sdlc-pipeline
dotnet run --project src\Factory.Dashboard
# open http://localhost:5002
```

4. **Projects** page → **Register a project**: enter `C:\src\sample-sales`, click **Read GitHub remote, default branch
   and database from the clone**, check the **Database** (see [Database rules per project](#database-rules-per-project)),
   give it a name, and save. The folder must be the root of a git repository and must not be inside (or
   contain) the factory folder or another registered project.
5. On the project's page, **Install factory files**. This copies `CLAUDE.md`, `.claude/agents/*.md`, `.claude/rules/*.md`,
   `.sdlc/schemas/*.json` and `backlog/README.md`, adds `.sdlc/runs/` to `.gitignore`, creates a `PROJECT.md` stub for your
   own notes, and writes `.factory/manifest.json`. Files the repository already has are kept unless you tick **Replace**.
6. Commit the result in the project:
   ```powershell
   Set-Location C:\src\sample-sales
   git add .
   git commit -m "Install Enterprise Software Factory agents"
   git push
   ```
7. **Backlog & Intake** → pick the project → **Start Run**. Add work items as `backlog/*.md` in the project (or with
   **Quick create**) and commit them there.

`Factory:Claude:ExecutablePath` may need to be `claude.cmd` on Windows, and `Factory:PullRequests:GhExecutablePath`
`gh.exe` if `gh` is not on the PATH of the account that runs the dashboard.

### Versions, the manifest and upgrades

- Every master agent, rule and the `CLAUDE.md` template carries a semantic version (`version: 1.0.0` in the frontmatter,
  or in the leading comment of `CLAUDE.md`). **Bump it when you change the file in `templates/project/`.**
- `.factory/manifest.json` records the factory version and, for every installed file, its version and the SHA-256 of its
  content (line endings normalised, so a Windows `core.autocrlf` checkout matches).
- A project may edit its copies. The project page compares each file with the manifest and with the factory's master copy:
  **Up to date**, **Update available**, **Changed locally**, **Changed locally, update available**, **Deleted from the
  project**, **New in the factory**, **Project has its own file** or **No longer in the factory**.
- **Upgrade selected** updates only the files you tick. Files changed locally are skipped unless you switch on
  **Overwrite local changes**. Upgrades write to the working tree only: review the diff and commit it in the project.
- A ticked file marked **No longer in the factory** or **Not for this database** is deleted if it is exactly what the
  factory installed, and only untracked (left in place) if the project edited it.

### Database rules per project

Projects can use SQL Server, PostgreSQL, both or no database. The database rules are split so each project gets only
the ones that apply:

| File | Installed for | Covers |
| --- | --- | --- |
| `.claude/rules/data-access.md` | any database | parameterised queries, least privilege, no destructive DDL, idempotent numbered scripts, UTC and money columns, EF Core migrations |
| `.claude/rules/sqlserver.md` | SQL Server | `UseSqlServer`, `sp_executesql` + `QUOTENAME`, `IF OBJECT_ID`/`COL_LENGTH` guards, `CREATE OR ALTER`, `DATETIME2`, `DECIMAL(18,2)`, `PK_`/`FK_`/`DF_` names |
| `.claude/rules/postgres.md` | PostgreSQL | `UseNpgsql`, `EXECUTE format('%I') USING`, `IF NOT EXISTS` / `CREATE OR REPLACE` / `DO` blocks, `CREATE INDEX CONCURRENTLY` outside transactions, `NOT VALID` constraints, `timestamptz` with UTC `DateTime`, `numeric(18,2)`, identity columns, `jsonb`, snake_case names |

- A rule file says which engines it is for with a `database:` line in its frontmatter (`sqlserver`, `postgres` or `any`).
  Files without one (agents, `blazor.md`, `bi-reporting.md`, `CLAUDE.md`) go to every project.
- **Registering** reads the package references of every `*.csproj`, `Directory.Packages.props` and `Directory.Build.props`
  in the clone: `Microsoft.EntityFrameworkCore.SqlServer`, `Microsoft.Data.SqlClient` or `System.Data.SqlClient` mean SQL
  Server; `Npgsql.EntityFrameworkCore.PostgreSQL` or `Npgsql` mean PostgreSQL. You can override the suggestion in the
  form. With no choice and nothing detected, the project gets the SQL Server rules (the factory's default stack).
- The choice is stored on the project (`factory.Projects.Databases`) and in `.factory/manifest.json` (`"databases"`,
  manifest version 2). Install and upgrade follow the project's setting.
- **Changing the database** in the project's **Settings** changes nothing on disk. The **Agents and files** tab then shows
  the new engine's rules as not installed and the old engine's rules as **Not for this database**; **Select available
  updates** and **Upgrade selected** swaps them.
- Projects installed before this change have the combined `sql-efcore.md`. They are treated as SQL Server projects: the
  page shows `sql-efcore.md` as **No longer in the factory** and `data-access.md` and `sqlserver.md` as not installed.
  Upgrade all three to switch to the split rules.
- The agents and the `CLAUDE.md` template are database-neutral (version 1.1.0) and follow whichever engine rules are
  installed. The factory's own run store stays on SQL Server; this only concerns the projects the factory builds.

### What every run records

- `WorkflowRuns.FactoryVersion` (e.g. `0.4.0+3f2c1ab…`) and `WorkflowRuns.AgentVersionsJson`: each agent's name, version,
  SHA-256, the version in the manifest, and whether it was changed locally, captured when the run starts. The same JSON
  is written to `<project>/.sdlc/runs/<runId>/run_versions.json` and shown on the run's **Versions** tab.
- Every agent call in `WorkflowStepLogs` has `AgentVersion` and `AgentSha256` of the agent file as it was at that moment.
- The pull request description lists the factory version and a table of every agent's version and hash.

### Pull requests in the project's repository

When review passes and the run reaches **Awaiting PR Approval**, the orchestrator (never an agent):

1. checks that `feat/<ticket-id>` exists locally, then `git push --set-upstream <remote> feat/<ticket-id>` (never forced);
2. `gh pr list --head feat/<ticket-id>`: if a pull request is open it is updated with `gh pr edit`, otherwise
   `gh pr create --base <default branch> --draft` opens one (draft is a project setting). The description goes on stdin.

The URL shows on the run page and the board. If the push or `gh` fails (no credentials, no remote, branch protection),
the error is shown on the run page with **Push branch and open pull request**, and the run still waits at the gate.
**Approve & Complete PR** in the dashboard completes the run and curates memory; it does not merge. Merging stays a
person's decision on GitHub. Turn pull requests off per project (**Settings**) or for the whole factory
(`Factory:PullRequests:Enabled=false`). Projects without a GitHub repository never push.

### Memory per project

Completed runs and lessons are stored with the project's key (`projectKey` in the Qdrant payload) and recalled only for
the same project. Lessons in `Factory:Memory:SharedLessonCategories` (default `Owasp`, `Accessibility`, `Sql`) are general
and are also recalled by other projects whose **Also recall general lessons from other projects** setting is on. Memory
written before Step 4 has no project: its lessons count as shared, its completed runs are not recalled by projects.

### Upgrading an existing factory database

The `AddProjectsAndAgentVersions` migration adds `factory.Projects` and nullable columns to the run and step-log tables;
nothing is dropped. Runs from before Step 4 have no project and keep reading their artifacts from the factory's own
`.sdlc/runs/`. New runs always need a registered project. `AddProjectDatabases` adds `factory.Projects.Databases`
(default 1, SQL Server, for existing projects).

### Live progress while an agent works

The run page's **Live progress** panel shows, for each agent that is running (each of the three reviewers gets its own block):

- **Now:** the command the agent is waiting on and how long it has been running ("Run: dotnet test (running for
  4m 12s)"), or "Thinking about the next step" with how long since the last result came back. It counts up every
  second, so a long build or test run no longer looks like a stuck page.
- **Recent steps:** each file read or edited, each command run, short messages and failed tool calls, newest first,
  with how long the agent has been running, how many tool calls it made and how long ago the last step was. A step
  that is still running is marked. Tool output and file contents are never shown or kept. A note appears when no
  command is running and no new step has come for 2 minutes.
- **The agent's to-do list,** when it keeps one (its TodoWrite tool), with how many items are done.
- **Files changed:** what git reports in the project folder since the commit the agent started on, committed or not,
  with added and removed lines, and new files git does not track yet. Files that already had uncommitted changes
  when the agent started (for example from an earlier dev attempt) are marked "changed before". Without git, the
  panel lists the files the agent edited with its own tools.

How it works: the runner starts the CLI with `--output-format stream-json --verbose` (print mode refuses
stream-json without `--verbose`) and reads its output line by line. Each line becomes a short step in an in-memory
store; only the final `result` line is kept, and it is parsed and schema-validated exactly as before. If the result
line has no `structured_output`, the artifact from the agent's `StructuredOutput` tool call is used. A tool call
shows as running from its `tool_use` until its `tool_result` arrives.

The runner also follows the CLI's own session log (`<config>/projects/<folder>/<session id>.jsonl`, found by the
session id from the first output line), read only, every half second. The CLI writes each step there the moment it
happens, with its time, so steps reach the page even when the CLI's output reaches the factory in late chunks. A step
read from both places is kept once, with the session log's time. Turn this off with `Factory:Claude:ReadSessionLog`
`false`; set `Factory:Claude:ConfigDirectory` if the CLI does not use `CLAUDE_CONFIG_DIR` or `~/.claude`.

The page shows a new step within about a fifth of a second: the store tells the page, which renders once for a burst
of steps. Git never holds that up. Before each agent starts, the runner records `git rev-parse HEAD` and the files
that are already dirty; the page then asks git about the agents it shows, separately from the steps: `git status -b`
and one `git diff --raw --numstat` against that commit (read only, with `GIT_OPTIONAL_LOCKS=0` so it never holds the
index lock the agent needs). It waits at least 5 seconds between reads, and three times as long as the last read took
when git is slow (at most a minute), and says when the file list is older than 10 seconds. Open tabs share one read.
A finished agent is read once.

The panel keeps the last 12 agents of a run (the finished ones behind **Show earlier agents**) until the dashboard
restarts. A timed-out agent's error names its last step. To go back to the single JSON result (nothing shows until
the agent finishes), set `Factory:Claude:LiveProgress` to `false`. The full transcript of every session is still in
`%USERPROFILE%\.claude\projects\` (Windows) or `~/.claude/projects/`.

## 9. Design stage: HTML mockups from design tokens

Mark an item as UI work with `ui: true` in its backlog frontmatter (see `examples/SampleSales/backlog/FEAT-002.md`).
When its plan is approved the run goes to **Designing** instead of Developing:

1. The orchestrator reads the project's `design/tokens.json` (or the factory default when the project has none),
   writes `tokens.css` and the color and style sheet `styles.html` into `.sdlc/runs/<runId>/design/rev-<n>/`, and runs
   the **designer** agent with every token's name, CSS variable, value and contrast result.
2. The designer writes one clickable page per screen (`screens/<id>.html`, every state switchable: default, empty,
   loading, error, validation) and returns `02_design.json`: screens, states, fields, layout, phone layout,
   accessibility notes and the tokens used.
3. The orchestrator checks the mockups use **only tokens**: no hex, `rgb()`, `hsl()` or named colors, no written-out
   font families, no unknown `var(--…)`, nothing loaded from outside the folder. Problems go back to the designer
   once; a second failed attempt stops the run at Designing (resume it after a look).
4. `tools/playwright-audit/audit.mjs --serve` serves the folder on a random loopback port and takes **Desktop
   (1440x900) and Mobile (390x844)** screenshots with an axe-core WCAG 2.1 AA scan (`02_design_check.json`). If it
   cannot run (no Node.js or browser), the gate still opens and says why.
5. **Awaiting Design Approval**: the run page's **Design** tab shows each mockup live (sandboxed iframe, desktop and
   phone width), the screenshots, fields and states, the color and style sheet and the contrast table. Approve to
   develop, or reject with feedback for a new revision (`design/rev-2/`, earlier revisions are kept).
6. The developer gets the approved `02_design.json` and the mockup folder and builds against it with the tokens; QA
   and the UI/UX reviewer compare the finished screens with the mockups.

`Factory:Design:Enabled` turns the stage off, `Factory:Design:AutoDetectUiWork` also designs unmarked items whose plan
changes the Blazor layer, and `ui: false` skips it for one item.

### How a team defines and changes its colors

Every color, font, size, spacing step, radius and shadow is a token in `design/tokens.json` (W3C Design Tokens
format: groups with `$type`, tokens with `$value` and `$description`, aliases such as `"{color.brand.primary}"`).
Each token becomes a CSS variable: `color.brand.primary` → `--color-brand-primary`. The `$contrast` list names the
color pairs that appear together (`use`: `text` 4.5:1, `large-text` 3:1, `ui` 3:1) and each is checked against
WCAG 2.1 AA wherever the tokens are shown.

- **Install** copies `templates/design/tokens.json` into a project without one, with `tokens.css` and `styles.html`.
  The project owns the file: install and upgrade never overwrite it, and it is not in the manifest.
- **Change a color**: edit its value, then press **Regenerate** on the project's **Design tokens** tab (it also shows
  the palette and the contrast results), or run
  `dotnet run --project tools/Factory.DesignTokens -- build <project folder>`. `check` only validates and exits 1 when
  a pair fails, for CI. Commit the three files. The next design run uses the new values; each run records the SHA-256
  of the tokens it used.
- `design/README.md` in each project explains the format, the default groups (`color.brand`, `color.surface`,
  `color.text`, `color.border`, `color.status`, `font`, `space`, `radius`, `border-width`, `shadow`, `size`, `motion`)
  and how to map them onto the app's CSS and MudBlazor theme.

The `AddDesignStage` migration adds four columns to `factory.WorkflowRuns` (`DesignJson`, `DesignCheckJson`,
`DesignRevisions`, `DesignAttempts`); nothing is dropped.

## Configuration (`Factory` section)

| Key | Default | Meaning |
| --- | --- | --- |
| `RepositoryRoot` | auto | The factory folder (with `templates/`, `tools/`, `.sdlc/schemas`) |
| `TemplatesPath` | `templates/project` | Master copies installed into projects |
| `BacklogPath`, `WorkspacePath`, `RunsPath`, `AgentsPath` | `backlog`, `workspace`, `.sdlc/runs`, `.claude/agents` | Only for runs from before projects existed |
| `PullRequests:Enabled` | `true` | Push `feat/<ticket-id>` and open pull requests for projects that have a GitHub repository |
| `PullRequests:GitExecutablePath`, `PullRequests:GhExecutablePath`, `PullRequests:TimeoutSeconds` | `git`, `gh`, `120` | Tools and timeout for pushing and `gh pr` |
| `WatchBacklog` | `true` | FileSystemWatcher refreshes the dashboard when a project's `backlog/*.md` files change |
| `MaxConcurrentRuns` | `2` | Runs executed in parallel by the background worker |
| `AutoResumeInterruptedRuns` | `false` | `false`: runs that were in an agent stage (running or queued) when the factory stopped are paused and wait for **Resume**. `true`: they start again from their last checkpoint on start (the old behaviour). Runs someone stopped stay paused either way |
| `ApplyMigrationsOnStartup` | `false` (`true` in Development) | Apply EF Core migrations at start |
| `Claude:Mode` | `Cli` | `Cli` or `Simulated` |
| `Claude:ExecutablePath` | `claude` | Use `claude.cmd` / full path on Windows if needed |
| `Claude:TimeoutSeconds` | `900` | Per agent call |
| `Claude:LiveProgress` | `true` | Stream each agent's steps to the run page (`stream-json`); `false` waits for the single JSON result |
| `Claude:ReadSessionLog` | `true` | With live progress, also read steps from the CLI's session log, so they show even when its output is late |
| `Claude:ConfigDirectory` | empty | The CLI's config folder, only to find session logs; empty uses `CLAUDE_CONFIG_DIR`, then `~/.claude` |
| `Claude:SchemaRetryCount` | `1` | Re-prompts after a schema violation |
| `Claude:Model`, `Claude:PermissionMode`, `Claude:MaxTurns`, `Claude:ExtraArguments` | empty | Passed through to the CLI |
| `Claude:Agents:<name>` | see appsettings | Per-agent `PermissionMode`, `AllowedTools`, `MaxTurns`, `TimeoutSeconds` |
| `Claude:SimulatedScenario` | `ReworkLoops` | `ReworkLoops` or `HappyPath` (Simulated mode only) |
| `Verification:Enabled`, `Verification:Commands` | `true`, build + test | Orchestrator re-checks the developer's build in the project (a project can set its own commands) |
| `QaAudit:AppProject`, `QaAudit:AppUrl`, `QaAudit:DefaultRoutes` | `SampleApp/SampleApp.csproj`, `http://127.0.0.1:5243`, `/` | Passed to the QA agent for the audit (a project can set its own app project) |
| `Memory:Enabled` | `true` | Pre-flight recall and post-approval curation |
| `Memory:Store` | `Qdrant` | `Qdrant` or `InMemory` (tests, offline demos; `Memory:InMemoryFilePath` persists it) |
| `Memory:Qdrant:Url`, `Memory:Qdrant:ApiKey` | `http://localhost:6333`, none | REST endpoint; the key only via user-secrets/env |
| `Memory:Qdrant:CompletedRunsCollection`, `Memory:Qdrant:LessonsCollection` | `factory_completed_runs`, `factory_lessons_learned` | Collection names |
| `Memory:Embedding:Provider` | `Local` | `Local`, `OpenAI`, `Voyage` or `Ollama` (`Model`, `BaseUrl`, `ApiKey`, `Dimensions`) |
| `Memory:RecallTopRuns`, `Memory:RecallTopLessons` | `3`, `3` | How much recall puts in `00_memory_context.json` |
| `Memory:DuplicateThreshold` | `0.85` | A similar run scoring strictly above this is a potential duplicate |
| `Memory:SharedLessonCategories` | `Owasp`, `Accessibility`, `Sql` | Lesson categories other projects may also recall |
| `Memory:CurateOnApproval`, `Memory:CurateOnRejection` | `true`, `true` | Which PR decisions run the curator |
| `Design:Enabled` | `true` | Run the Design stage for UI items (`ui: true`) |
| `Design:AutoDetectUiWork` | `false` | Also design unmarked items whose approved plan changes the Blazor layer |
| `Design:CaptureScreenshots`, `Design:NodeExecutable`, `Design:CaptureTimeoutSeconds` | `true`, `node`, `300` | Desktop and Mobile mockup screenshots with the audit tool (skipped in Simulated mode) |

## Durability and resume

- Each agent stage is a checkpoint: before an agent starts, the run is saved with `IsExecuting = true`;
  afterwards the artifact, step log and next stage are saved together.
- If the process stops mid-stage (Ctrl+C, a crash, a reboot), the worker calls `RecoverInterruptedRunsAsync` on the
  next start. By default it **pauses** every run that was in an agent stage, running or still queued, and logs why;
  nothing starts until someone presses **Resume** on the run page or **Resume N paused** on the pipeline board. Set
  `Factory:AutoResumeInterruptedRuns=true` to queue them again on start instead. Either way a run resumes at its saved
  stage, without repeating earlier agents.
- **Stop** (run page) ends the running agent and every process it started (`Process.Kill(entireProcessTree)`: the
  Claude CLI, a build, a test run, a dev server). The stopped attempt is not counted as a failure and uses no retry:
  nothing from it is saved, so Resume runs the same stage again with the same attempt number. Files the agent already
  changed in the project's working tree stay as they are. A queued run that is stopped is paused before it starts.
  Runs waiting at an approval gate cannot be stopped (approve or reject them).
- **Stop all runs** on the pipeline board is the kill switch: it stops every run in an agent stage in every project,
  after you confirm. The step log records who stopped a run and why (`Paused`), and who resumed it (`Resumed`).
- `ResumeFromStepAsync(runId, stage)` (the **Resume from &lt;stage&gt;** buttons) restarts a failed run at any stage
  whose input artifacts exist; resuming Developing after 3 failed attempts grants a fresh set of attempts.
- Rows carry an optimistic concurrency token, so two people approving at once cannot both win.

## Swapping the intake source (Jira, Freshdesk)

Agents only ever see `BacklogItem` and the JSON artifacts. To move off Markdown, implement
`Factory.Contracts.Intake.IIntakeProvider` (for example over a Jira or Freshdesk MCP server) and replace the
`MarkdownIntakeProvider` that `RegistryProjectContextProvider` creates for each project.

## Safety rules

See `CLAUDE.md`: no destructive DDL (`DROP`, `TRUNCATE`, unfiltered `DELETE`), idempotent migrations only,
strict JSON Schema adherence, parameterised data access, and backlog text treated as data rather than
instructions. Scoped rules in `.claude/rules/` cover MudBlazor breakpoints and WCAG 2.1 AA, OWASP-safe data access for
SQL Server (T-SQL) and PostgreSQL, and SSRS `.rdl` / Power BI `.pbip` + TMDL.
