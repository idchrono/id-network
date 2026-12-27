# @idnet/ui

The shared UI kit for both web SPAs — the server admin console (`@idnet/server-ui`) and the client UI
(`@idnet/client-ui`) — and for the local Storybook. It is the ONLY home of reusable web-UI
primitives (the apps keep page-level components and page-layout CSS only) — add to it, don't fork it.

The package owns:

- `src/themes.css` — the design tokens: the one token home for both SPAs (colour palette + the
  spacing/type/card metrics). The apps' `style.css` files start where the tokens end and just use them.
  The public `join.html` page imports it through its `.tsx` entry
  and keeps only layout in its inline sheet — no palette lives outside this file (hex only
  here; the page is light-aware).
- `src/ui.css` — the shared component rules (button / input / `.field`). Anything that diverged
  stays in the owning app as an override.
  The two `.sparkline` rules live here too;
  the apps' charts are the kit `Sparkline` and their `style.css` keep only the host margins.
- `src/components/` — the shared primitives: `Button`, `Input`, `Field`,
  `TabBar` (the nav strips) and `Sparkline` (the universal presentational chart —
  props in, inline SVG out), plus `TableWrap`, `Text`, `ModalFooter`, `Spinner`,
  `EmptyState`, `Hint`, `Icon`/`IconButton`, `CopyButton` + `useCopyText`, `MonoBlock`, `ChipGroup`
  (the chips TOGGLE — a `.badge.chip` is a label, not this).
  The form primitives: `Select`, `Textarea`, `Checkbox` (the `div.check > label.inline`
  idiom), `FieldRow`, `SettingLine` (the client `.toggle-line` line), `ReadOnlyLine`, and `Field`
  widened additively (`htmlFor`, ReactNode label). The select/textarea boxes and the moved
  `.toggle-line`/`.field-row`/`.field-label` rules live in `ui.css`'s forms zone — the kit owns select
  styling (element-level, mirroring `input`), so no app stylesheet needs an id or bare-element select
  rule; both apps consume them.
  The status primitives: `Badge` (flat label chip with the colour
  tones `neutral|accent|warn|err` absorbing the drifted twins `key`/`gw`/`latest`, `err-badge`/`rev`,
  `diag-*`, `transport-*`; the dynamic compositions stay expressible through `className`), `ApplyBadge`
  (the client's apply-semantics icon; `data-apply`/`apply-{kind}` stay as CSS/test hooks), `Dot` +
  `ConnState` (the CSS-disc look — the client `.hero-dot` way, which the server's `●`/`○`-glyph `.dot`
  converges to; `ConnState` is the kind-coloured disc plus optional label — the hero dot and `#conn`),
  and `StatTile` (the one metric tile: the client row tile by default, `stacked` for the
  server dashboard card). `EmptyState`/`Text`/`MonoBlock`/`Field` carry the `id` pass-through the
  apps' id-anchored sites use. The tone/disc/tile rules live in `ui.css`'s P3 zone;
  both apps consume them.
  The containers: `Card` (`page` variant — the `.card.page` strip) composing the
  existing `.card` rules, `Section` (the page panel — the client `.card-block` geometry on tokens;
  `inset` is the `.panel-box` sub-panel; the only new rules, in `ui.css`'s P4 zone) and
  `SectionHead` (the one `.net-head` + `.spacer` card head); and the table family
  `Table`/`Th`/`Tr`/`Td`/`TrSection`, which **emit the compact-card contract themselves** —
  `class="rt"`, the ARIA roles `table`/`rowgroup`/`row`/`columnheader`/`cell`, and `td[data-label]`
  (`Td`'s `label`, default `""` for header-less action columns) — the markup both apps'
  `responsive-conventions.test.tsx` sweeps pin, so call sites never write those attributes by hand
  (the `ui/Table › Emitted Contract` story shows the emitted HTML). `TrSection` adds the
  `.rt-section` group band. `Sparkline` carries the `id` pass-through. Both apps consume them.
  The overlays: `Modal` (the canonical one — labelled `role=dialog`/aria-modal,
  `[data-autofocus]`/first-control focus, Tab/Shift+Tab wrap, Escape and backdrop close, focus
  restore to the opener; the `#modal`/`#modal-card` ids both hosts already carry), `ConfirmProvider`
  + `useConfirm` (promise-based `window.confirm()` replacement — true on confirm, false on
  cancel/Escape/backdrop, destructive asks focus cancel), `Toasts` + `useToasts` (the client
  behaviour for both apps: 4.2 s info auto-hide, identical repeats folded to `×N` with the timer
  restarted, errors sticky with `×`, `aria-live` stack; the hook is store-agnostic — the server
  store delegates to it), `Overlay` (the client restart-overlay shape: full-viewport
  backdrop, centred card, `role=alert`) and `Banner` (the client reconnect-banner strip:
  `role=status` message + action). `Table` carries `foot` (renders `<tfoot role="rowgroup">` — the
  traffic totals row), `SectionHead` carries `level={3}` and an optional `title` (mid-card heads,
  info-line heads), `Card` carries `element="form"` (the gate card stays a real form). The toast
  parts, `.restart-overlay` and `.reconnect-banner` rules live in `ui.css`'s P5 zone
  (the client keeps no copies). Both apps consume the kit overlays.
  The app shell: `AppHeader` (the `idnet <dim>product</dim>`
  header with the `#conn` / `#ver` / `#logout` right cluster — the differences between the two apps are
  props: no `version` on the server, no `onLogout` in client native mode; the `ref` passes through to
  `<header>` because both apps portal their NavBar ☰ into it) and `TokenGate` (the one token gate — the
  client's plain card and the server's admin variant with the `requireCode` TOTP slot; the client
  unmounts it while authed, the server keeps it mounted and passes `hidden`, like vanilla's classList
  toggle). The shared log console is `src/logconsole/`:
  `LogConsole` (the virtualized log viewer with its fetcher/contextFetcher/follow
  contracts), `LogManagement` (level bar, downloads, clean-7-days behind a self-contained kit
  `ConfirmProvider`), plus `queryState` / `highlight` / `types`, all re-exported from the barrel. Its
  `LogConsole.css` is component-local (imported by the components, never through `index.ts`) and
  carries only the console's own compact facet looks — its chips, dialog, actions and level control
  ride the kit `ChipGroup` / `Modal`+`Confirm` / `Button` / `Badge` / `Select`. `@shared` is gone.
- `src/format.ts` — the `fmtBytes` / `fmtRate` / `relTime` helpers both apps use.

## Source-only package

No build step. `exports` points at `src/index.ts` and the two stylesheets; the apps' Vite builds and `tsc`
read these sources through the npm workspace symlink.

CSS is never imported from `index.ts` (the apps' `tsc` and vitest consume that module). Consumers import
both stylesheets explicitly, always before the app stylesheet:

    @idnet/ui/themes.css  →  @idnet/ui/ui.css  →  app style.css

— the order both app entries use, so app rules win on equal specificity. The only component-local sheet
is the LogConsole family's `src/logconsole/LogConsole.css`, imported by the components themselves,
so it rides into every bundle that renders the console.

There is no `@shared`: the folder (`src/IdNet.WebShared`) and its Vite alias / tsconfig paths
are gone. Anything shared between the two SPAs lives here — nowhere else.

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

**The anti-divergence rule.** One primitive renders one look. When two call sites need to
look different, the difference is a `variant` (or another prop) in `ui.css` — or it does not exist. An
app-side override of a kit component's geometry (its padding/radius/width/border, e.g. re-padding
`.section .field` or sizing `button.chip` in an app `style.css`) is forbidden: it forks the look the kit
unified. Stories must cover both toolbar themes — every
`ui/<Name>` story gets checked dark and light, that is the visual contract. Class hooks the kit and the
responsive zones or the sweep tests share (`btns`, `rt`, `btn-label`, `data-label`, the ARIA roles,
`.chips`/`.chip`, `#modal`/`#modal-card`, `#confirm-*`) rename only together with `responsive.css`, both
`responsive-conventions.test.tsx` sweeps and this README — never in one file alone.

**The documented exclusions for the raw-element sweep** (`grep -rn "<button\|<input \|<select\|<table" src/*/Web/ui/src --include=*.tsx`):
the sweep must stay empty except for —

- **kit internals** — raw elements live inside kit primitives in `packages/ui/src/**` (that is what a
  primitive is; the grep root never reaches them, listed so nobody "fixes" them), plus the LogConsole
  family's own compact facets (level/ci/re/follow checkboxes, search/prev/next/load-older) under their
  `.log-console-*` classes in `logconsole/LogConsole.css` — the console's dense control look, not a
  forked app twin;
- **`__tests__`** — test fixtures that hand-build raw DOM on purpose (labels, focus order);
- **the public `downloads.tsx`** — the public downloads index imports only `themes.css`, never `ui.css`,
  so its `<table>` keeps its own roomy public-page shape: the kit `Table`/`table.rt` compact contract
  deliberately does NOT apply there.

The documented heads are folded or retired: the 4 `SectionHead` heads
carry `level={3}` + an optional title, the Gate renders kit `TokenGate`, and the remaining raw
`<input>`/`<select>` call sites are kit primitives — the only in-code exclusion comment left is the
label-less-`Field` one in `ImportModal.tsx` (a form-row grep matter, invisible to the sweep).

App `style.css` files stay rule-disjoint from each other and from the kit sheets
(a scan counts zero byte-identical rules across the five sheets). The surviving
same-selector app rules are the documented host margins/adjacencies, not geometry forks: `.sparkline`
(the charts' host margins around the kit rule) and `.row-actions button` (per-app gap/spacing between
kit buttons, a container concern).

The recipe — follow it top to bottom so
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
