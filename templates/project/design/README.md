# Design tokens: how this project defines its colors and styles

Every color, font, font size, spacing step, corner radius and shadow the UI uses is a **design token** in
`design/tokens.json`. The factory's designer may use only these tokens in mockups, the developer builds the real
pages with them, and the reviewers flag anything hard-coded. Change a value here and it changes everywhere.

| File | What it is | Who edits it |
| --- | --- | --- |
| `design/tokens.json` | The tokens and the contrast pairs to check | Your team |
| `design/tokens.css` | One CSS variable per token, e.g. `--color-brand-primary` | Generated, never by hand |
| `design/styles.html` | The color and style sheet: swatches, type, spacing and the contrast results | Generated, open it in a browser |

The factory put a neutral default here when it was installed. It never overwrites this file, so it is yours.

## How a token is written

Tokens are grouped by what they are. `$type` says what kind of value the group holds; each token has a `$value`
and, optionally, a `$description` that shows on the style sheet.

```json
{
  "color": {
    "$type": "color",
    "brand": {
      "primary": { "$value": "#0b5cad", "$description": "Main brand color: primary buttons, links." },
      "on-primary": { "$value": "#ffffff", "$description": "Text on the primary color." }
    },
    "text": {
      "link": { "$value": "{color.brand.primary}", "$description": "Follows the brand color." }
    }
  },
  "space": { "$type": "dimension", "4": { "$value": "1rem" } }
}
```

- The token's name is its path: `color.brand.primary`. Its CSS variable is the same path with dashes:
  `--color-brand-primary`. Names use lower-case letters, digits and dashes.
- `{color.brand.primary}` is an **alias**: `color.text.link` always has the brand color. Change the brand color and
  every alias follows.
- Types: `color` (hex: `#0b5cad`, `#fff`, or `#0b5cad80` with transparency), `dimension` (`1rem`, `8px`, `0`),
  `fontFamily` (a name or a list), `fontWeight` (100 to 900), `number`, `shadow` (a CSS box-shadow) and `duration`
  (`150ms`). The format follows the W3C Design Tokens Community Group draft, so design tools can export it.

The default groups are `color.brand`, `color.surface` (backgrounds), `color.text`, `color.border`, `color.status`
(success, warning, danger, info, each with an `on-` text color and a light `-surface`), `font` (family, size, weight,
line height), `space`, `radius`, `border-width`, `shadow`, `size` and `motion`. Keep the default names when you can:
the agents and the MudBlazor mapping below expect them.

## Contrast check (WCAG 2.1 AA)

`$contrast` lists the color pairs that appear together. Each pair is checked every time the tokens are used:

```json
"$contrast": [
  { "foreground": "color.text.primary", "background": "color.surface.base", "use": "text" },
  { "foreground": "color.border.strong", "background": "color.surface.base", "use": "ui" }
]
```

`use` is `text` (body text, needs 4.5:1), `large-text` (18pt, or 14pt bold, needs 3:1) or `ui` (borders, focus rings,
icons, needs 3:1). A failing pair shows as **Fail** on the style sheet, on the project page in the dashboard and at
the design approval gate, and the designer is told never to put text on it. When you add a color that text sits on,
add its pair.

## Changing a color

1. Edit the value in `design/tokens.json` (for example the brand color).
2. Regenerate the CSS and the style sheet, either with **Regenerate** on the project's page in the factory dashboard
   or from the factory repository:
   `dotnet run --project tools/Factory.DesignTokens -- build <path to this repository>`
   (`check` instead of `build` only validates and prints the contrast results; it exits with 1 when a pair fails).
3. Open `design/styles.html` to see the new palette and contrast results, then commit all three files.

The next design run uses the new values. Earlier mockups keep the tokens they were made with (each run records the
SHA-256 of the file it used).

## Using the tokens in the app

- Copy or link `design/tokens.css` into the app (for example to `wwwroot/css/tokens.css` as part of the build) and
  style with `var(--color-surface-raised)`, `var(--space-4)` and so on.
- MudBlazor: set the `MudTheme` palette from the same values: Primary = `color.brand.primary`, Secondary =
  `color.brand.secondary`, Background = `color.surface.base`, Surface = `color.surface.raised`, TextPrimary =
  `color.text.primary`, TextSecondary = `color.text.secondary`, Success, Warning, Error and Info = `color.status.*`,
  and the typography font family = `font.family.sans`.
