# .sdlc

- `schemas/` – JSON Schemas (draft 2020-12) for every agent hand-off. They are embedded into
  `Factory.Contracts` at build time and passed to `claude --json-schema`, so the agents, the
  validator and the C# DTOs share one definition. Tests fail if the DTOs drift from the schemas.
- `schemas/` is also copied into every registered project (`<project>/.sdlc/schemas/`) when the factory files are installed.
- `runs/<runId>/` – since Step 4 this lives in each **project** repository (`<project>/.sdlc/runs/`, git-ignored there);
  the factory's own `runs/` only holds runs from before projects existed. Validated artifacts written by the orchestrator (`01_intake.json` …
  `05_combined_review.json`, `rework_instructions.json`, `run_versions.json`) and the QA audit folders
  (`qa/cycle-<n>-attempt-<n>/screenshots/<device>/*.png` + `ui-audit-report.json`). The Intake Agent reads
  earlier runs here to detect duplicate work. Run folders are git-ignored.

| File | Producer | Schema |
| --- | --- | --- |
| `00_memory_context.json` | orchestrator, pre-flight recall from Qdrant before Intake (refreshed before Planning) | `schemas/00_memory_context.schema.json` |
| `01_intake.json` | intake agent | `schemas/01_intake.schema.json` |
| `02_plan.json` | planner agent | `schemas/02_plan.schema.json` |
| `03_dev_result.json` | developer agent | `schemas/03_dev_result.schema.json` |
| `04_qa_report.json` | qa agent | `schemas/04_qa_report.schema.json` |
| `05_review_codebase.json`, `05_review_security.json`, `05_review_uiux.json` | one reviewer each, in parallel | `schemas/05_review.schema.json` |
| `05_combined_review.json` | orchestrator (fan-in of the three reviews) | `schemas/05_review.schema.json` |
| `rework_instructions.json` | orchestrator, whenever work goes back to the developer (cumulative history) | `schemas/06_rework_instructions.schema.json` |
| `06_curated_memory.json` (+ `06_curated_memory_<approved\|rejected>_<n>.json`) | curator agent, after a human approves or rejects the PR | `schemas/06_curated_memory.schema.json` |
