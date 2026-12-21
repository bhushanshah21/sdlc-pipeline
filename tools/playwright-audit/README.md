# playwright-audit

Multi-device and ADA (WCAG 2.1 AA) audit used by the **qa** agent. For every route it opens the app at three
viewports, captures a full-page PNG, checks horizontal overflow, measures touch targets and runs axe-core.

| Device | Viewport | Touch |
| --- | --- | --- |
| Desktop | 1440 × 900 | no |
| Tablet | 768 × 1024 | yes |
| Mobile | 390 × 844 | yes |

## Install

```bash
npm ci --prefix tools/playwright-audit
npx --prefix tools/playwright-audit playwright install chromium   # add --with-deps on a fresh Linux box
```

## Run

```bash
node tools/playwright-audit/audit.mjs \
  --url http://127.0.0.1:5243 \
  --routes /,/sales \
  --output-dir .sdlc/runs/<runId>/qa/cycle-1-attempt-1
```

Options: `--timeout 30000`, `--wait-until networkidle|load|domcontentloaded`, `--devices Desktop,Mobile`,
`--fail-on critical|serious|moderate|minor` (exit 1 when a violation at or above that impact is found).

Exit codes: `0` the audit ran (findings are in the report), `1` `--fail-on` threshold reached, `2` the audit
could not run (bad arguments, no browser installed).

## Output

```
<output-dir>/
├── screenshots/desktop/<route>.png
├── screenshots/tablet/<route>.png
├── screenshots/mobile/<route>.png
└── ui-audit-report.json
```

`ui-audit-report.json` holds, per route and device: the screenshot path (relative to the output dir), HTTP status,
`horizontalOverflow` (`detected`, `scrollWidth`, `innerWidth` and up to 10 offending elements), undersized touch
targets (< 44×44 CSS px, Tablet and Mobile only) and axe-core violations tagged `wcag2a`, `wcag2aa`, `wcag21a`,
`wcag21aa`, each with its impact, WCAG success criteria (e.g. `1.4.3`), POUR principle and level. A `summary`
counts violations by impact, principle and device.

## Tests

```bash
node --test tools/playwright-audit/audit.test.mjs
```
