---
version: 1.1.0
paths:
  - "**/*.razor"
  - "**/*.razor.cs"
  - "**/*.razor.css"
  - "**/wwwroot/**/*.css"
  - "design/**"
---

# Blazor + MudBlazor rules

## Components

- Blazor Web App with Interactive Server render mode. Pages declare `@page` routes in kebab-case.
- Use MudBlazor components (`MudTable`/`MudDataGrid`, `MudTextField`, `MudSelect`, `MudButton`, `MudDialog`)
  instead of raw HTML controls. Do not add another UI library.
- MudBlazor 9: use `HtmlTag` (not `Component`) on `MudText`; generic components need `T` (`MudChip T="string"`).
- Inject `IDbContextFactory<T>` and create a context per operation; dispose it with `await using`.
- Unsubscribe from events and dispose timers in `Dispose`/`DisposeAsync`.
- Show loading (`Loading=`/`MudProgressCircular`) and error states (`MudAlert`) for every async load.

## Responsive breakpoints

- Lay out pages with `MudGrid`/`MudItem` and MudBlazor breakpoints: `xs` (<600px), `sm` (600–959px),
  `md` (960–1279px), `lg` (1280–1919px), `xl` (1920px+).
- Single column at `xs`; forms take `xs="12" md="6"` or narrower. Tables set `Breakpoint="Breakpoint.Sm"`
  so rows stack on phones, and every `MudTd` has a `DataLabel`.
- No fixed pixel widths on containers; use `MaxWidth` on `MudContainer`.

## Accessibility (WCAG 2.1 AA)

- One `h1` per page (`MudText Typo="Typo.h4" HtmlTag="h1"`); headings in order, no skipped levels.
- Every input has a visible `Label`; required fields set `Required` and a clear `RequiredError`.
- Icon-only buttons have `aria-label`. Links and buttons describe their target ("Start run for FEAT-001").
- Text contrast at least 4.5:1 (3:1 for large text and UI borders). Never use colour as the only signal:
  pair chips and colours with text.
- All functionality works with the keyboard; focus is visible (`:focus-visible` outline) and never trapped.
- Status changes that appear without navigation use `role="alert"` or `aria-live="polite"`.
- Respect `prefers-reduced-motion`; no auto-playing animation longer than 5 seconds.
- Tables have an `aria-label` or caption; data cells are not used for layout.

## Design tokens (colors and styles)

- `design/tokens.json` is the only source of colors, fonts, font sizes, spacing, radii and shadows. The factory
  generates `design/tokens.css` from it: one CSS variable per token (`color.brand.primary` -> `--color-brand-primary`).
  Never edit `tokens.css` or `styles.html` by hand; change `tokens.json` and regenerate.
- Bring `design/tokens.css` into the app once (copy it to `wwwroot/css/tokens.css` in the build, or link it) and
  style with `var(--…)`: `background: var(--color-surface-raised); padding: var(--space-4);`.
- For MudBlazor, build the `MudTheme` palette from the same token values (Primary = `color.brand.primary`,
  Secondary = `color.brand.secondary`, Background = `color.surface.base`, Surface = `color.surface.raised`,
  TextPrimary = `color.text.primary`, TextSecondary = `color.text.secondary`, Success/Warning/Error/Info =
  `color.status.*`, Typography font family = `font.family.sans`) so components and custom CSS agree.
- No hex, `rgb()`, `hsl()` or named colors in `.razor`, `.razor.css` or `wwwroot` CSS when a token covers it.
  If the design needs a new color, add a token to `tokens.json` (with a `$contrast` pair when text sits on it).
- For UI work the run has approved HTML mockups: match their layout, states and fields.
