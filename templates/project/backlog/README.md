# Backlog (pilot intake source)

Every `*.md` file here, except this README, is a work item read by `MarkdownIntakeProvider`.

```markdown
---
id: FEAT-002          # required, unique, letters/digits/._- only
type: feature         # required: feature | bug | chore | spike
priority: medium      # critical | high | medium | low (default: medium)
status: pending       # pending | in-progress | completed (the factory updates this)
title: Short title    # optional; falls back to the first "# " heading
ui: true              # optional: UI work. After plan approval the designer makes HTML mockups for you to approve first
---

# Short title

Markdown description and acceptance criteria.
```

Any extra frontmatter keys are kept as metadata and passed to the Intake Agent.
Later, a Jira or Freshdesk MCP provider replaces this folder by implementing `IIntakeProvider`.
