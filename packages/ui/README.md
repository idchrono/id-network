# @idnet/ui

The shared UI kit for both web SPAs — the server admin console (`@idnet/server-ui`) and the client UI
(`@idnet/client-ui`) — and for the local Storybook. Extracted from the two hand-rolled UIs by
[plan #52](https://github.com/idchrono/id-network/issues/52); components migrate in incrementally, so the
inventory below is deliberately short — add to it, don't fork it.

The package owns:

- `src/themes.css` — the design tokens: the one token home for both SPAs (colour palette + the
  spacing/type/card metrics). The apps' `style.css` files start where the tokens end and just use them.
- `src/ui.css` — the shared component rules (button / input / `.field`): what was identical in the two
  legacy `style.css` files, moved verbatim. Anything that diverged stays in the owning app as an override.
  The two `.sparkline` rules ([plan #61](https://github.com/idchrono/id-network/issues/61)) live here too —
  byte-identical to what both apps' `style.css` still declare for their own charts, so nothing changes
  until those migrate.
- `src/components/` — the shared primitives: `Button`, `Input`, `Field` (the first extractions),
  `TabBar` (the nav strips, plan #57) and `Sparkline` (the universal presentational chart, plan #61 —
  props in, inline SVG out; the two apps' hand-rolled rate/history sparklines are not migrated onto it
  yet, a follow-up candidate).

## Source-only package

No build step. `exports` points at `src/index.ts` and the two stylesheets; the apps' Vite builds and `tsc`
read these sources through the npm workspace symlink.

CSS is never imported from `index.ts` (the apps' `tsc` and vitest consume that module). Consumers import
both stylesheets explicitly, always before the app stylesheet:

    @idnet/ui/themes.css  →  @idnet/ui/ui.css  →  @shared css  →  app style.css

— the order both app entries use, so app rules win on equal specificity.

The legacy shared modules stay where they are: `@shared` (`src/IdNet.WebShared`, Vite alias + tsconfig
paths) is unchanged; the kit is where shared UI converges, incrementally.

## Running Storybook

One viewer for the kit and both apps, configured at the repo root (`.storybook/`) — a local dev tool only:
nothing published, no CI. From a clean checkout:

```bash
npm ci              # once per checkout: installs all three workspaces from the single root package-lock.json
npm run storybook   # http://localhost:6006
```

`npm run build-storybook` exists for local verification (`storybook-static/` is gitignored). The `ui/*`
sidebar section renders the primitives; every component has its `*.stories.tsx` next to its source in
`src/components/`, and the apps' `src/**` story globs in `.storybook/main.ts` light up with Client UI /
Server UI stories as they arrive. The toolbar **theme** switch flips every story between
system / dark / light. The apps' own workflows (`npm test`, `npm run dev:demo`, `npm run build`) still run
inside the app directories — dependencies install once at the root, per-app `npm ci` is gone.

## Theme model

`themes.css` resolves the theme in three layers:

- **dark is the default** — the plain `:root` block.
- **the OS light setting flips the whole palette** — a `@media (prefers-color-scheme: light)` block scoped
  to `:root:not([data-theme])`, so it applies only while nothing pins the root explicitly.
- **`data-theme="light"|"dark"` pins any subtree** — set on `<html>` app-wide or on a wrapper div (what the
  Storybook decorator does). Each block carries its own `color-scheme`, so native widgets and scrollbars
  follow the pinned theme, not the OS.

Both apps follow the OS today (they set no `data-theme`); the pin is the hook for the switcher and for a
future in-app theme setting.

## Adding a primitive

The recipe from [plan #52](https://github.com/idchrono/id-network/issues/52) — follow it top to bottom so
an extraction never changes what ships:

1. **Extract the component preserving the class vocabulary.** No invented base class: the primitive renders
   exactly what the inline markup renders today (`<Button variant="primary">` === `className="primary"`);
   variants are the existing modifier classes, `className` merges app-side extras, `forwardRef` where apps
   attach refs (autofocus, `focus()` after actions).
2. **Move the shared rules** out of the apps' `style.css` into `ui.css` — only the blocks identical in both
   apps, moved verbatim. Divergences stay in the owning app's `style.css` as overrides (server
   `button.wide`; client `button.big`/`.active`, the `select` twin, the `.card-block` field twins).
3. **Story every state × both themes** — title `ui/<Name>`, each state checked under both toolbar themes
   (the `Sample` scaffold paints the token backdrop; pass `card` when the rules are `.card`-scoped).
4. **Migrate the call sites** in both apps — the rendered markup stays identical, so the existing tests
   (`responsive-conventions.test.tsx` included) stay green; `npm test` + `tsc` in each app prove it.
5. **Regenerate the bundles and commit them with the source change**: `bash scripts/ui-build.sh` (one root
   `npm ci` + `npm run build --workspace …` per app). Known quirk: the committed
   `src/IdNet.Server/Web/static/{join,downloads}.html` carry stray double-CR bytes — a Linux rebuild shows
   a 1-line-per-file CR-only diff there; that is expected, do not "fix" it.
