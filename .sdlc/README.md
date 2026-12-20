# .sdlc

- `schemas/` – JSON Schemas (draft 2020-12) for every agent hand-off. They are embedded into
  `Factory.Contracts` at build time and passed to `claude --json-schema`, so the agents, the
  validator and the C# DTOs share one definition. Tests fail if the DTOs drift from the schemas.
- `runs/<runId>/` – validated artifacts written by the orchestrator (`01_intake.json` …
  `05_review.json`). The Intake Agent reads earlier runs here to detect duplicate work.
  Run folders are git-ignored.

| File | Producer | Schema |
| --- | --- | --- |
| `01_intake.json` | intake agent | `schemas/01_intake.schema.json` |
| `02_plan.json` | planner agent | `schemas/02_plan.schema.json` |
| `03_dev_result.json` | developer agent | `schemas/03_dev_result.schema.json` |
| `04_qa_report.json` | qa agent | `schemas/04_qa_report.schema.json` |
| `05_review.json` | codebase, security and UI/UX reviewers (merged) | `schemas/05_review.schema.json` |
